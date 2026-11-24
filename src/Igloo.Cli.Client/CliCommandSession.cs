using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Igloo.Command.Contracts;

namespace Igloo.Cli.Client;

/// <summary>Many typed requests over one CLI process, which ends when this session closes its input.</summary>
public sealed class CliCommandSession : IAsyncDisposable
{
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(5);
    private readonly Process _process;
    private readonly CliSessionChannel _channel;
    private readonly CancellationTokenSource _lifetime;
    private readonly Task _stderrDrain;
    private int _disposed;

    private CliCommandSession(Process process, CliSessionChannel channel,
        CancellationTokenSource lifetime, Task stderrDrain)
    {
        _process = process;
        _channel = channel;
        _lifetime = lifetime;
        _stderrDrain = stderrDrain;
        // A process whose output nobody reads any more must not go on working unobserved.
        _ = channel.Ended.ContinueWith(static (_, state) => Terminate((Process)state!), process,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>False once the process ended or its stream broke; a caller starts a new session then.</summary>
    public bool IsOpen => _channel.IsOpen;

    /// <summary>The content hash of the CLI package beside an application, to pin a later session to it.</summary>
    public static byte[] ReadApplicationPackageIdentity(string applicationDirectory) =>
        CliCommandClient.HashPackage(CliExecutableLocator.Validate(PackagedExecutable(applicationDirectory)));

    public static Task<CliCommandSession> StartForApplicationAsync(string applicationDirectory,
        string? profile = null, ReadOnlyMemory<byte> pinnedPackage = default,
        CancellationToken cancellationToken = default) =>
        StartAsync(PackagedExecutable(applicationDirectory), profile, pinnedPackage, cancellationToken);

    // First-party frontends never resolve a repository build or a root-level executable.
    private static string PackagedExecutable(string applicationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        return Path.Join(Path.GetFullPath(applicationDirectory), "cli", CliExecutableLocator.ExecutableName);
    }

    /// <param name="pinnedPackage">When given, the package must still have this content hash, or the start is refused.</param>
    public static async Task<CliCommandSession> StartAsync(string executablePath,
        string? profile = null, ReadOnlyMemory<byte> pinnedPackage = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (profile is not null && (profile.Length is 0 or > 32 || !profile.All(char.IsAsciiLetterLower)))
            throw new ArgumentException("The session profile is one lowercase word.", nameof(profile));
        // Off the caller's thread: both checks walk every packaged file, the pinned one reads them too.
        var executable = await Task.Run(() =>
        {
            var validated = CliExecutableLocator.Validate(executablePath);
            var identity = CliCommandClient.HashPackage(validated, readContents: !pinnedPackage.IsEmpty);
            if (!pinnedPackage.IsEmpty && !CryptographicOperations.FixedTimeEquals(identity, pinnedPackage.Span))
                throw new CliTransportException(CliTransportError.IdentityMismatch,
                    "The packaged CLI files changed after the first session.");
            return validated;
        }, cancellationToken).ConfigureAwait(false);

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false, true),
            WorkingDirectory = Path.GetDirectoryName(executable)!,
        };
        start.ArgumentList.Add("invoke");
        start.ArgumentList.Add("--machine");
        start.ArgumentList.Add("--session");
        if (profile is not null) start.ArgumentList.Add(profile);
        CliCommandClient.RestrictChildEnvironment(start.Environment);

        var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
                throw new CliTransportException(CliTransportError.ProcessStartFailed,
                    "The iGloo CLI process could not start.");
        }
        catch (Exception ex) when (ex is Win32Exception or CliTransportException)
        {
            process.Dispose();
            throw new CliTransportException(CliTransportError.ProcessStartFailed,
                "The iGloo CLI process could not start.");
        }

        var lifetime = new CancellationTokenSource();
        var stderrDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, lifetime.Token);
        var channel = new CliSessionChannel(process.StandardInput, process.StandardOutput);
        try
        {
            await channel.OpenAsync(cancellationToken).ConfigureAwait(false);
            return new CliCommandSession(process, channel, lifetime, stderrDrain);
        }
        catch
        {
            // Ended first: the reader below only returns once the output has closed.
            Terminate(process);
            await lifetime.CancelAsync().ConfigureAwait(false);
            await channel.DisposeAsync().ConfigureAwait(false);
            process.Dispose();
            lifetime.Dispose();
            throw;
        }
    }

    /// <summary>Sends one request. A cancelled token asks the CLI to cancel and still waits for its terminal result.</summary>
    public Task<CommandResult> ExecuteAsync(CommandRequest request,
        IProgress<CommandProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _channel.ExecuteAsync(request, progress, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Closing the input is the request to end; the CLI exits on it.
        await _channel.CloseInputAsync().ConfigureAwait(false);
        using (var grace = new CancellationTokenSource(ExitGrace))
        {
            try
            {
                await _process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { } // Ended below.
        }
        // Before the reader is awaited: a read on the process's pipe only returns when the pipe closes.
        Terminate(_process);
        await _channel.DisposeAsync().ConfigureAwait(false);
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await _stderrDrain.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        _process.Dispose();
        _lifetime.Dispose();
    }

    private static void Terminate(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { } // Never started, disposed, or exit raced.
    }
}

/// <summary>The framing of a session over any pair of text streams; frames are routed by request ID.</summary>
internal sealed class CliSessionChannel : IAsyncDisposable
{
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(5);
    private readonly TextWriter _toCli;
    private readonly BoundedMachineLineReader _frames;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, Pending> _pending = new();
    private readonly CancellationTokenSource _closing = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _pump = Task.CompletedTask;
    private CliTransportException? _fault;
    private int _inputClosed;
    private int _disposed;

    internal CliSessionChannel(TextWriter toCli, TextReader fromCli)
    {
        _toCli = toCli;
        _frames = new BoundedMachineLineReader(fromCli);
    }

    internal bool IsOpen => Volatile.Read(ref _fault) is null;

    /// <summary>Completes when no frame will be read any more, for whatever reason.</summary>
    internal Task Ended => _ended.Task;

    internal async Task OpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            var line = await _frames.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            CliCommandClient.ValidateHello(CliCommandClient.ParseFrame(line));
        }
        catch
        {
            _ended.TrySetResult();
            throw;
        }
        _pump = Task.Run(PumpAsync, CancellationToken.None);
    }

    internal async Task<CommandResult> ExecuteAsync(CommandRequest request,
        IProgress<CommandProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var line = JsonSerializer.Serialize(request, CommandProtocol.JsonOptions);
        if (Encoding.UTF8.GetByteCount(line) > BoundedMachineLineReader.MaxLineBytes)
            throw new CliTransportException(CliTransportError.MalformedStream,
                "The CLI machine request exceeds its size limit.");
        var pending = new Pending(request, progress);
        if (!_pending.TryAdd(request.RequestId, pending))
            throw new ArgumentException("The request ID is already in use in this session.", nameof(request));
        // Checked after the add: a session that broke in between gets no request written to it.
        if (Volatile.Read(ref _fault) is { } broken)
            throw Abandon(pending, broken);
        try
        {
            await WriteLineAsync(line).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Fail(new CliTransportException(CliTransportError.ProcessFailed, "The CLI session input is closed."));
            throw Abandon(pending, Volatile.Read(ref _fault)!);
        }
        using var registration = cancellationToken.Register(
            () => _ = SendCancellationAsync(request.RequestId));
        return await pending.Completion.Task.ConfigureAwait(false);
    }

    // Takes a request that was never sent out of the session; its own caller gets the failure directly.
    private CliTransportException Abandon(Pending pending, CliTransportException failure)
    {
        _pending.TryRemove(pending.Request.RequestId, out _);
        pending.Completion.TrySetCanceled();
        // Read so a failure the session already put there does not surface later as unobserved.
        _ = pending.Completion.Task.Exception;
        return Bind(failure, pending.Request);
    }

    private async Task SendCancellationAsync(Guid requestId)
    {
        try
        {
            await WriteLineAsync(JsonSerializer.Serialize(new { type = "cancel", requestId },
                CommandProtocol.JsonOptions)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    private async Task WriteLineAsync(string line)
    {
        await _writeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _fault) is not null || Volatile.Read(ref _inputClosed) != 0)
                throw new IOException("The CLI session is closed.");
            await _toCli.WriteLineAsync(line.AsMemory(), CancellationToken.None).ConfigureAwait(false);
            await _toCli.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            while (true)
            {
                var line = await _frames.ReadLineAsync(_closing.Token).ConfigureAwait(false);
                if (line is null) return;
                Route(CliCommandClient.ParseFrame(line));
            }
        }
        catch (CliTransportException ex)
        {
            Fail(ex);
        }
        catch (DecoderFallbackException)
        {
            Fail(new CliTransportException(CliTransportError.MalformedStream,
                "The CLI machine stream has invalid UTF-8."));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
        finally
        {
            // Every way out of the pump ends the session, so no request waits on a stream nobody reads.
            Fail(new CliTransportException(CliTransportError.ProcessFailed,
                "The CLI session ended without a confirmed operation outcome."));
            _ended.TrySetResult();
        }
    }

    private void Route(CommandStreamEvent frame)
    {
        if (frame.ProtocolVersion != CommandProtocol.Version)
            throw new CliTransportException(CliTransportError.IncompatibleProtocol,
                "The CLI machine protocol version is incompatible.");
        if (!_pending.TryGetValue(frame.RequestId, out var pending) ||
            frame.CorrelationId != pending.Request.CorrelationId ||
            frame.Product is not null || frame.ProductVersion is not null)
            throw CliCommandClient.BadStream();
        var request = pending.Request;
        if (frame.Type == "accepted" && !pending.Accepted && frame.Progress is null && frame.Result is null)
        {
            pending.Accepted = true;
            return;
        }
        if (frame.Type == "progress" && pending.Accepted && frame.Result is null &&
            frame.Progress is { } update && update.RequestId == request.RequestId)
        {
            pending.Progress?.Report(update);
            return;
        }
        if (frame.Type == "result" && pending.Accepted && frame.Progress is null &&
            frame.Result is { } result && result.ProtocolVersion == CommandProtocol.Version &&
            result.CapabilityId == request.CapabilityId &&
            result.CapabilityVersion == request.CapabilityVersion &&
            result.RequestId == request.RequestId && result.CorrelationId == request.CorrelationId &&
            result.Succeeded == (result.Error is null))
        {
            _pending.TryRemove(request.RequestId, out _);
            pending.Completion.TrySetResult(result);
            return;
        }
        throw CliCommandClient.BadStream();
    }

    private void Fail(CliTransportException failure)
    {
        var first = Interlocked.CompareExchange(ref _fault, failure, null) ?? failure;
        foreach (var requestId in _pending.Keys)
            if (_pending.TryRemove(requestId, out var pending))
                pending.Completion.TrySetException(Bind(first, pending.Request));
    }

    private static CliTransportException Bind(CliTransportException failure, CommandRequest request) =>
        new(failure.Code, failure.Message, request.RequestId, request.CorrelationId, request.OperationId);

    /// <summary>Closes the input, which asks the CLI to end; requests still in flight end with the session.</summary>
    internal async Task CloseInputAsync()
    {
        if (Interlocked.Exchange(ref _inputClosed, 1) != 0) return;
        await _writeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await _toCli.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // The CLI already left.
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await CloseInputAsync().ConfigureAwait(false);
        // The other side closes its output once its input closed; an in-memory reader is released after the grace.
        if (await Task.WhenAny(_pump, Task.Delay(CloseGrace, CancellationToken.None)).ConfigureAwait(false) != _pump)
            await _closing.CancelAsync().ConfigureAwait(false);
        await _pump.ConfigureAwait(false);
        _ended.TrySetResult();
        _closing.Dispose();
        _writeGate.Dispose();
    }

    private sealed class Pending(CommandRequest request, IProgress<CommandProgress>? progress)
    {
        internal CommandRequest Request { get; } = request;
        internal IProgress<CommandProgress>? Progress { get; } = progress;
        internal TaskCompletionSource<CommandResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Only the pump reads and writes it.
        internal bool Accepted { get; set; }
    }
}
