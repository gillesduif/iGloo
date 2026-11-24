using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text;
using System.Threading.Channels;
using Igloo.Command.Contracts;
using Igloo.Core.Host;
using Igloo.Core.Safety;

namespace Igloo.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var session = CliApplication.IsSessionCommand(args);
        if (args is ["invoke", "--machine"] || session)
            Console.InputEncoding = new UTF8Encoding(false, true);
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        var streams = (Input: Console.In, Output: Console.Out, Error: Console.Error);
        try
        {
            // A session starts system tools for hours; none of them may read or write its machine stream.
            if (session) streams = ProtocolHandles.Detach();
            if (CliApplication.IsHelpCommand(args))
                return await CliApplication.WriteHelpAsync(Console.Out).ConfigureAwait(false);
            // The Community wizard's session gets the backend the wizard used to host itself.
            var backend = CliApplication.IsCommunitySession(args)
                ? await IglooHost.CreateCommunityAsync(FindDistrosDirectory(),
                    cancellation.Token).ConfigureAwait(false)
                : await IglooHost.CreateAsync(FindDistrosDirectory(),
                    cancellation.Token).ConfigureAwait(false);
            await using var backendDisposal = backend.ConfigureAwait(false);
            return await CliApplication.RunAsync(args, backend.Commands, streams.Input, streams.Output,
                streams.Error, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
#pragma warning disable CA1031 // A CLI process must not print unexpected private exception text.
        catch (Exception)
        {
            // Startup failures have no trusted command result. Never write raw exception text.
            await streams.Error.WriteLineAsync("LocalBackendInitializationFailed").ConfigureAwait(false);
            return 4;
        }
#pragma warning restore CA1031
    }

    private static string FindDistrosDirectory() =>
        FindDistrosDirectory(AppContext.BaseDirectory);

    internal static string FindDistrosDirectory(string cliBaseDirectory)
    {
        var executableDirectory = new DirectoryInfo(Path.GetFullPath(cliBaseDirectory));
        if (string.Equals(executableDirectory.Name, "cli", StringComparison.OrdinalIgnoreCase))
        {
            var packageRoot = executableDirectory.Parent ?? throw new InvalidDataException();
            RejectRedirectedAncestors(executableDirectory);
            var packaged = Path.Join(packageRoot.FullName, "distros");
            VerifyPackagedProviders(packaged);
            return packaged;
        }

        // Source execution is deliberately limited to the exact repository
        // build output; a packaged CLI cannot fall back to ancestor providers.
        var current = executableDirectory;
        while (current is not null)
        {
            if (File.Exists(Path.Join(current.FullName, "Igloo.sln")))
            {
                foreach (var configuration in new[] { "Debug", "Release" })
                {
                    var build = Path.Join(current.FullName, "src", "Igloo.Cli", "Igloo.Cli",
                        "bin", configuration, "portable", "net10.0-windows10.0.19041.0");
                    if (string.Equals(Path.TrimEndingDirectorySeparator(build),
                            Path.TrimEndingDirectorySeparator(executableDirectory.FullName),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        var builtProviders = Path.Join(build, "distros");
                        VerifyPackagedProviders(builtProviders);
                        return builtProviders;
                    }
                }
                break;
            }
            current = current.Parent;
        }
        throw new InvalidDataException("The CLI provider package is unavailable.");
    }

    private static void VerifyPackagedProviders(string directory)
    {
        if (!Directory.Exists(directory)) throw new InvalidDataException();
        RejectRedirectedAncestors(new DirectoryInfo(directory));
        foreach (var (id, assembly) in new[]
                 {
                     ("fedora-kde", "Igloo.Distro.FedoraKde.dll"),
                     ("debian", "Igloo.Distro.Debian.dll"),
                     ("ubuntu", "Igloo.Distro.Ubuntu.dll"),
                     ("linuxmint-cinnamon", "Igloo.Distro.LinuxmintCinnamon.dll"),
                 })
        {
            var provider = new DirectoryInfo(Path.Join(directory, id));
            if (!provider.Exists || (provider.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException();
            var manifest = new FileInfo(Path.Join(provider.FullName, "distro.json"));
            var plugin = new FileInfo(Path.Join(provider.FullName, assembly));
            if (!manifest.Exists || !plugin.Exists ||
                (manifest.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (plugin.Attributes & FileAttributes.ReparsePoint) != 0 ||
                manifest.Length is <= 0 or > 1024 * 1024 || plugin.Length <= 0)
                throw new InvalidDataException();
            using var stream = manifest.OpenRead();
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException();
            var identities = document.RootElement.EnumerateObject().Where(property =>
                property.NameEquals("id")).ToArray();
            if (identities.Length != 1 || identities[0].Value.ValueKind != JsonValueKind.String ||
                identities[0].Value.GetString() != id)
                throw new InvalidDataException();
        }
    }

    private static void RejectRedirectedAncestors(DirectoryInfo directory)
    {
        for (var current = directory; current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException();
    }
}

internal static class CliApplication
{
    private static readonly JsonSerializerOptions HumanJson = new(CommandProtocol.JsonOptions) { WriteIndented = true };

    internal static bool IsHelpCommand(string[] args) =>
        args is ["help"] or ["--help"] or ["--", "help"];

    internal static bool IsCommunitySession(string[] args) =>
        args is ["invoke", "--machine", "--session", CommunityCapabilities.SessionProfile];

    internal static bool IsSessionCommand(string[] args) =>
        args is ["invoke", "--machine", "--session"] || IsCommunitySession(args);

    internal static async Task<int> WriteHelpAsync(TextWriter output)
    {
        await output.WriteLineAsync("iGloo CLI commands:").ConfigureAwait(false);
        await output.WriteLineAsync("  capabilities list").ConfigureAwait(false);
        await output.WriteLineAsync("  inspect [detail]").ConfigureAwait(false);
        await output.WriteLineAsync("  distros list | inspect <distro> | compatibility <distro>").ConfigureAwait(false);
        await output.WriteLineAsync("  artifacts acquire <distro> | status <artifact-id>").ConfigureAwait(false);
        await output.WriteLineAsync("  iso acquire <distro> | operations <distro>").ConfigureAwait(false);
        await output.WriteLineAsync("  operations status <operation-id>").ConfigureAwait(false);
        await output.WriteLineAsync("  migration plan <distro> [linux-bytes]").ConfigureAwait(false);
        await output.WriteLineAsync("  migration plans read <plan-id>").ConfigureAwait(false);
        await output.WriteLineAsync("  migration target bind <plan-id>").ConfigureAwait(false);
        await output.WriteLineAsync("  migration target allocate <plan-id> <target-id> <shrink-bytes>").ConfigureAwait(false);
        await output.WriteLineAsync("  migration layout plan <distro> <plan-id> <target-id> <allocation-id> <artifact-id> <linux-bytes> <staging-directory>").ConfigureAwait(false);
        await output.WriteLineAsync("  migration status <operation-id> | recovery inspect").ConfigureAwait(false);
        await output.WriteLineAsync("Add --json to return the typed command result. Layout planning is advisory; it does not prepare a disk.").ConfigureAwait(false);
        await WriteHostProtectionNoticeAsync(output).ConfigureAwait(false);
        return 0;
    }

    // Human output only; --json and the machine stream stay exactly the typed protocol.
    private static async Task WriteHostProtectionNoticeAsync(TextWriter writer)
    {
        if (HostProtection.Describe(HostProtection.ReadState()) is { } notice)
            await writer.WriteLineAsync(notice).ConfigureAwait(false);
    }

    public static Task<int> RunAsync(string[] args, ICommandDispatcher dispatcher,
        TextReader input, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default) =>
        RunAsync(args, dispatcher, input, output, error, null, cancellationToken);

    internal static Task<int> RunAsync(string[] args, ICommandDispatcher dispatcher,
        TextReader input, TextWriter output, TextWriter error,
        TimeSpan? machineOutputTimeout, CancellationToken cancellationToken = default) =>
        RunAsync(args, dispatcher, input, output, error, machineOutputTimeout, EndProcess, cancellationToken);

    // Ended the way the caller's own process ends when it is killed: at once, with nothing run on the way out.
    private static void EndProcess()
    {
        using var self = Process.GetCurrentProcess();
        self.Kill();
    }

    internal static async Task<int> RunAsync(string[] args, ICommandDispatcher dispatcher,
        TextReader input, TextWriter output, TextWriter error,
        TimeSpan? machineOutputTimeout, Action abandonSession,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(abandonSession);
        if (IsHelpCommand(args)) return await WriteHelpAsync(output).ConfigureAwait(false);
        if (args is ["invoke", "--machine"])
            return await RunMachineAsync(dispatcher, input, output, machineOutputTimeout,
                cancellationToken).ConfigureAwait(false);
        if (IsSessionCommand(args))
            return await RunMachineSessionAsync(dispatcher, input, output, machineOutputTimeout,
                abandonSession, cancellationToken).ConfigureAwait(false);
        var json = args.Contains("--json", StringComparer.Ordinal);
        var positional = args.Where(a => a != "--json").ToArray();
        CommandRequest request;
        try
        {
            if (positional is ["invoke"])
            {
                json = true;
                request = JsonSerializer.Deserialize<CommandRequest>(
                    await MachineInputLines.ReadBoundedAllAsync(input, cancellationToken)
                        .ConfigureAwait(false),
                    CommandProtocol.JsonOptions) ?? throw new JsonException();
            }
            else
            {
                var capability = ResolveCapability(positional);
                object value = positional is ["distros", "inspect" or "compatibility", _]
                    or ["iso", "acquire", _]
                    or ["iso", "operations", _]
                    or ["artifacts", "acquire", _]
                    ? new DistroSelection(positional[2])
                    : positional is ["migration", "plan", _, ..]
                        ? new MigrationPlanInput(positional[2], positional.Length == 4
                            ? long.Parse(positional[3], System.Globalization.CultureInfo.InvariantCulture) : 0)
                    : positional is ["migration", "plans", "read", _]
                        or ["migration", "target", "bind", _]
                        ? new PlanSelection(Guid.Parse(positional[3]))
                    : positional is ["migration", "target", "allocate", _, _, _]
                        ? new MigrationAllocationInput(Guid.Parse(positional[3]),
                            Guid.Parse(positional[4]), long.Parse(positional[5],
                                System.Globalization.CultureInfo.InvariantCulture))
                    : positional is ["migration", "layout", "plan", _, _, _, _, _, _, _]
                        ? new MigrationLayoutPlanInput(positional[3], Guid.Parse(positional[4]),
                            Guid.Parse(positional[5]), Guid.Parse(positional[6]),
                            positional[7], long.Parse(positional[8],
                                System.Globalization.CultureInfo.InvariantCulture), positional[9])
                    : positional is ["operations", "status", _] or ["migration", "status", _]
                        ? new OperationSelection(Guid.Parse(positional[2]))
                    : positional is ["artifacts", "status", _]
                        ? new ArtifactSelection(positional[2])
                    : positional is ["capabilities", "describe", _]
                        ? new CapabilitySelection(positional[2]) : new { };
                request = new(CommandProtocol.Version, capability,
                    capability is "migration.plan" or "iso.acquire" ? 2 : 1,
                    Guid.NewGuid(), Guid.NewGuid(),
                    JsonSerializer.SerializeToElement(value, CommandProtocol.JsonOptions));
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException
            or OverflowException or InvalidDataException or EncoderFallbackException)
        {
            var bad = new CommandResult(CommandProtocol.Version, "", 0, Guid.NewGuid(), Guid.NewGuid(),
                null, false, null, new(CommandErrorCode.InvalidRequest, "Invalid command or JSON request."), [], []);
            await RenderAsync(bad, json, output, error).ConfigureAwait(false);
            return 2;
        }
        if (!json)
            await WriteHostProtectionNoticeAsync(error).ConfigureAwait(false);
        IProgress<CommandProgress>? progress = !json && dispatcher.Capabilities.Any(c =>
            c.Id == request.CapabilityId && c.Kind == CommandKind.Mutation)
            ? new HumanCommandProgress(error)
            : null;
        var result = await dispatcher.ExecuteAsync(request, progress, cancellationToken).ConfigureAwait(false);
        await RenderAsync(result, json, output, error).ConfigureAwait(false);
        return ExitCode(result);
    }

    private static async Task<int> RunMachineAsync(ICommandDispatcher dispatcher, TextReader input,
        TextWriter output, TimeSpan? machineOutputTimeout, CancellationToken cancellationToken)
    {
        var lines = new MachineInputLines(input);
        var frames = new MachineFrameWriter(output, machineOutputTimeout);
        await using var frameDisposal = frames.ConfigureAwait(false);
        var version = typeof(CliApplication).Assembly.GetName().Version?.ToString() ?? "unknown";
        await frames.WriteRequiredAsync(JsonSerializer.Serialize(new CommandStreamEvent("hello",
            CommandProtocol.Version, Guid.Empty, Guid.Empty,
            Product: "Igloo.Cli", ProductVersion: version), CommandProtocol.JsonOptions),
            cancellationToken).ConfigureAwait(false);

        CommandRequest request;
        try
        {
            var line = await lines.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            request = JsonSerializer.Deserialize<CommandRequest>(line ?? string.Empty,
                CommandProtocol.JsonOptions) ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException
            or DecoderFallbackException)
        {
            var invalid = new CommandResult(CommandProtocol.Version, string.Empty, 0,
                Guid.NewGuid(), Guid.NewGuid(), null, false, null,
                new(CommandErrorCode.InvalidRequest, "Invalid machine request."), [], []);
            await frames.WriteRequiredAsync(JsonSerializer.Serialize(new CommandStreamEvent("result",
                CommandProtocol.Version, invalid.RequestId, invalid.CorrelationId,
                Result: invalid), CommandProtocol.JsonOptions), cancellationToken)
                .ConfigureAwait(false);
            await frames.CompleteAsync().ConfigureAwait(false);
            return ExitCode(invalid);
        }

        await frames.WriteRequiredAsync(JsonSerializer.Serialize(new CommandStreamEvent("accepted",
            CommandProtocol.Version, request.RequestId, request.CorrelationId),
            CommandProtocol.JsonOptions), cancellationToken).ConfigureAwait(false);

        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = Task.Run(async () =>
        {
            try
            {
                while (!requestCancellation.IsCancellationRequested)
                {
                    var control = await lines.ReadLineAsync(requestCancellation.Token).ConfigureAwait(false);
                    if (control is null) return;
                    if (IsMatchingCancellation(control, request.RequestId))
                    {
                        await requestCancellation.CancelAsync().ConfigureAwait(false);
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or JsonException
                or InvalidOperationException or FormatException or DecoderFallbackException) { }
        }, CancellationToken.None);

        var stream = new MachineProgress(frames, request);
        var result = await ExecuteGuardedAsync(dispatcher, request, stream,
            requestCancellation.Token).ConfigureAwait(false);
        await stream.CompleteAsync(result).ConfigureAwait(false);
        await frames.CompleteAsync().ConfigureAwait(false);
        return ExitCode(result);
    }

    private static async Task<CommandResult> ExecuteGuardedAsync(ICommandDispatcher dispatcher,
        CommandRequest request, IProgress<CommandProgress> progress, CancellationToken cancellationToken)
    {
        try
        {
            return await dispatcher.ExecuteAsync(request, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new(CommandProtocol.Version, request.CapabilityId, request.CapabilityVersion,
                request.RequestId, request.CorrelationId, request.OperationId, false, null,
                new(CommandErrorCode.Cancelled, "Operation cancelled."), [], []);
        }
#pragma warning disable CA1031 // Keep exactly one sanitized terminal outcome on machine stdout.
        catch (Exception)
        {
            return new(CommandProtocol.Version, request.CapabilityId, request.CapabilityVersion,
                request.RequestId, request.CorrelationId, request.OperationId, false, null,
                new(CommandErrorCode.InternalFailure, "The local operation failed. Consult protected local diagnostics."),
                [], []);
        }
#pragma warning restore CA1031
    }

    // Many requests over one process: each line is a request or the cancellation of one in flight.
    private static async Task<int> RunMachineSessionAsync(ICommandDispatcher dispatcher, TextReader input,
        TextWriter output, TimeSpan? machineOutputTimeout, Action abandon, CancellationToken cancellationToken)
    {
        var lines = new MachineInputLines(input);
        // A session ends with its input; a caller that is slow to read is not gone, so a result waits for it.
        var frames = new MachineFrameWriter(output, machineOutputTimeout ?? TimeSpan.FromDays(1));
        await using var frameDisposal = frames.ConfigureAwait(false);
        var version = typeof(CliApplication).Assembly.GetName().Version?.ToString() ?? "unknown";
        await frames.WriteRequiredAsync(JsonSerializer.Serialize(new CommandStreamEvent("hello",
            CommandProtocol.Version, Guid.Empty, Guid.Empty,
            Product: "Igloo.Cli", ProductVersion: version), CommandProtocol.JsonOptions),
            cancellationToken).ConfigureAwait(false);

        var active = new ConcurrentDictionary<Guid, SessionRequest>();
        try
        {
            while (await lines.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0) continue;
                if (TryReadCancellation(line, out var cancelled))
                {
                    if (active.TryGetValue(cancelled, out var running)) running.Cancel();
                    continue;
                }
                var request = JsonSerializer.Deserialize<CommandRequest>(line, CommandProtocol.JsonOptions)
                    ?? throw new JsonException();
                var entry = new SessionRequest(cancellationToken);
                // A second request under an ID still in flight could not be told apart on the stream.
                if (!active.TryAdd(request.RequestId, entry))
                {
                    entry.Dispose();
                    break;
                }
                await frames.WriteRequiredAsync(JsonSerializer.Serialize(new CommandStreamEvent("accepted",
                    CommandProtocol.Version, request.RequestId, request.CorrelationId),
                    CommandProtocol.JsonOptions), cancellationToken).ConfigureAwait(false);
                entry.Completion = Task.Run(async () =>
                {
                    var stream = new MachineProgress(frames, request);
                    try
                    {
                        var result = await ExecuteGuardedAsync(dispatcher, request, stream,
                            entry.Token).ConfigureAwait(false);
                        try
                        {
                            await stream.CompleteAsync(result).ConfigureAwait(false);
                        }
                        catch (InvalidDataException)
                        {
                            // A result too large for one frame still has to end its request.
                            await stream.CompleteAsync(new(CommandProtocol.Version, request.CapabilityId,
                                request.CapabilityVersion, request.RequestId, request.CorrelationId,
                                result.OperationId, false, null, new(CommandErrorCode.InternalFailure,
                                    "The result exceeds the machine frame size."), [], [])).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or
                        ChannelClosedException or InvalidOperationException or InvalidDataException)
                    {
                        // The output is gone; the input closes with it and ends the session.
                    }
                    finally
                    {
                        active.TryRemove(request.RequestId, out _);
                        entry.Dispose();
                    }
                }, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or DecoderFallbackException
            or IOException or ChannelClosedException)
        {
            // A line that is neither a request nor a cancellation, or a broken stream, ends the session like closed input.
        }

        // The caller is gone. Work in flight ends here, as it did when the caller ran it in its own process.
        if (!active.IsEmpty) abandon();
        var remaining = active.Values.ToArray();
        foreach (var running in remaining) running.Cancel();
        await Task.WhenAll(remaining.Select(running => running.Completion)).ConfigureAwait(false);
        try
        {
            await frames.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException
            or ChannelClosedException) { } // Nobody reads the output any more.
        return 0;
    }

    internal static bool TryReadCancellation(string control, out Guid requestId)
    {
        requestId = Guid.Empty;
        // A cancellation is one short object; a request is not.
        if (control.Length > 256) return false;
        try
        {
            using var document = JsonDocument.Parse(control, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var count = 0;
            var isCancel = false;
            Guid? named = null;
            foreach (var property in root.EnumerateObject())
            {
                if (++count > 2) return false;
                if (property.NameEquals("type") && property.Value.ValueKind == JsonValueKind.String)
                    isCancel = property.Value.GetString() == "cancel";
                else if (property.NameEquals("requestId") &&
                         property.Value.ValueKind == JsonValueKind.String &&
                         property.Value.TryGetGuid(out var actual))
                    named = actual;
                else return false;
            }
            if (count != 2 || !isCancel || named is null) return false;
            requestId = named.Value;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed class SessionRequest(CancellationToken sessionToken) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation =
            CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        private readonly object _gate = new();
        private bool _disposed;

        internal CancellationToken Token => _cancellation.Token;
        internal Task Completion { get; set; } = Task.CompletedTask;

        internal void Cancel()
        {
            lock (_gate)
            {
                if (!_disposed) _cancellation.Cancel();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _cancellation.Dispose();
            }
        }
    }

    internal static bool IsMatchingCancellation(string control, Guid requestId)
    {
        using var document = JsonDocument.Parse(control, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;
        var count = 0;
        var isCancel = false;
        var matchesRequest = false;
        foreach (var property in root.EnumerateObject())
        {
            if (++count > 2) return false;
            if (property.NameEquals("type") && property.Value.ValueKind == JsonValueKind.String)
                isCancel = property.Value.GetString() == "cancel";
            else if (property.NameEquals("requestId") &&
                     property.Value.ValueKind == JsonValueKind.String &&
                     property.Value.TryGetGuid(out var actual))
                matchesRequest = actual == requestId;
            else return false;
        }
        return count == 2 && isCancel && matchesRequest;
    }

    private sealed class MachineProgress(MachineFrameWriter writer, CommandRequest request) : IProgress<CommandProgress>
    {
        private readonly object _gate = new();
        private bool _complete;

        public void Report(CommandProgress value)
        {
            lock (_gate)
            {
                if (_complete) return;
                // Progress is advisory. A burst may fill the bounded queue while the
                // reader catches up; the required terminal result still has to arrive.
                writer.TryWriteProgress(JsonSerializer.Serialize(new CommandStreamEvent("progress",
                    CommandProtocol.Version, request.RequestId, request.CorrelationId,
                    Progress: value), CommandProtocol.JsonOptions));
            }
        }

        public async Task CompleteAsync(CommandResult result)
        {
            lock (_gate)
            {
                _complete = true;
            }
            await writer.WriteRequiredAsync(JsonSerializer.Serialize(new CommandStreamEvent("result",
                CommandProtocol.Version, request.RequestId, request.CorrelationId,
                Result: result), CommandProtocol.JsonOptions)).ConfigureAwait(false);
        }
    }

    private static int ExitCode(CommandResult result) => result.Error?.Code switch
        {
            null => 0,
            CommandErrorCode.InvalidRequest or CommandErrorCode.UnsupportedCapability
                or CommandErrorCode.UnsupportedVersion => 2,
            CommandErrorCode.Cancelled => 130,
            CommandErrorCode.InternalFailure => 4,
            _ => 3,
        };

    private static string ResolveCapability(string[] args)
    {
        return args switch
        {
            ["version"] => "system.version",
            ["inspect"] => "system.inspect",
            ["inspect", "detail"] => "system.inspect.detail",
            ["capabilities", "list"] => "system.capabilities",
            ["capabilities", "describe", _] => "system.capability.describe",
            ["distros", "list"] => "distro.list",
            ["distros", "inspect", _] => "distro.inspect",
            ["distros", "compatibility", _] => "distro.compatibility",
            ["iso", "acquire", _] => "iso.acquire",
            ["iso", "operations", _] => "iso.operations",
            ["artifacts", "acquire", _] => "artifact.acquire",
            ["artifacts", "status", _] => "artifact.status",
            ["migration", "inspect"] => "migration.inspect",
            ["migration", "plan", _] or ["migration", "plan", _, _] => "migration.plan",
            ["migration", "plans", "read", _] => "migration.plan.read",
            ["migration", "target", "bind", _] => "migration.target.bind",
            ["migration", "target", "allocate", _, _, _] => "migration.target.allocate",
            ["migration", "layout", "plan", _, _, _, _, _, _, _] => "migration.layout.plan",
            ["migration", "status", _] => "migration.status",
            ["operations", "status", _] => "operation.status",
            ["recovery", "inspect"] => "recovery.inspect",
            _ => throw new ArgumentException("Unknown command."),
        };
    }

    private static async Task RenderAsync(CommandResult result, bool json,
        TextWriter output, TextWriter error)
    {
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(result, CommandProtocol.JsonOptions))
                .ConfigureAwait(false);
            return;
        }
        if (result.Error is not null)
        {
            await error.WriteLineAsync($"{result.Error.Code}: {result.Error.Message}").ConfigureAwait(false);
            return;
        }
        switch (result.CapabilityId)
        {
            case "system.inspect":
                var machine = result.Data!.Value.Deserialize<SystemInspection>(CommandProtocol.JsonOptions)!;
                await output.WriteLineAsync($"UEFI: {machine.IsUefi}; Secure Boot: {machine.SecureBootEnabled}; TPM: {machine.TpmPresent}")
                    .ConfigureAwait(false);
                await output.WriteLineAsync($"BitLocker: {machine.BitLockerState}; RAM: {machine.TotalRamBytes} bytes; disks: {machine.DiskCount}")
                    .ConfigureAwait(false);
                foreach (var finding in machine.Findings)
                    await output.WriteLineAsync($"{finding.Severity}: {finding.Code}").ConfigureAwait(false);
                break;
            case "system.inspect.detail":
                var detail = result.Data!.Value.Deserialize<DetailedSystemInspection>(CommandProtocol.JsonOptions)!;
                await output.WriteLineAsync($"UEFI: {detail.Summary.IsUefi}; Secure Boot: {detail.Summary.SecureBootEnabled}; " +
                    $"BitLocker: {detail.Summary.BitLockerState}").ConfigureAwait(false);
                foreach (var disk in detail.Disks)
                {
                    await output.WriteLineAsync($"Disk {disk.Ordinal}: {disk.TotalBytes} bytes, " +
                        $"{disk.FreeBytes} observed free, {disk.PartitionStyle}; " +
                        $"boot: {disk.HasBootPartition}; system: {disk.HasSystemPartition}")
                        .ConfigureAwait(false);
                    foreach (var partition in disk.Partitions)
                        await output.WriteLineAsync($"  Partition {partition.Index}: " +
                            $"{partition.SizeBytes} bytes, {partition.FileSystemCategory}; " +
                            $"shrinkable: {partition.ShrinkableBytes} bytes")
                            .ConfigureAwait(false);
                }
                await output.WriteLineAsync($"Linux installations: {detail.LinuxInstallationCount}; " +
                    $"installer leftovers: {detail.InstallerLeftoverCount}").ConfigureAwait(false);
                foreach (var finding in detail.Summary.Findings)
                    await output.WriteLineAsync($"{finding.Severity}: {finding.Code}").ConfigureAwait(false);
                break;
            case "distro.list":
                var distros = result.Data!.Value.Deserialize<DistroList>(CommandProtocol.JsonOptions)!;
                foreach (var distro in distros.Distros)
                    await output.WriteLineAsync($"{distro.Id} - {distro.DisplayName} ({distro.Status ?? "available"})")
                        .ConfigureAwait(false);
                break;
            case "distro.inspect":
                var inspected = result.Data!.Value.Deserialize<DistroSummary>(CommandProtocol.JsonOptions)!;
                await output.WriteLineAsync($"{inspected.DisplayName} [{inspected.Id}] ({inspected.Status ?? "available"})")
                    .ConfigureAwait(false);
                break;
            case "distro.compatibility":
                var compatibility = result.Data!.Value.Deserialize<DistroCompatibility>(CommandProtocol.JsonOptions)!;
                await output.WriteLineAsync($"{compatibility.DistroId}: {(compatibility.HasBlockers ? "blocked" : "no blocker found")}")
                    .ConfigureAwait(false);
                foreach (var finding in compatibility.Findings)
                    await output.WriteLineAsync($"{finding.Severity}: {finding.Code}").ConfigureAwait(false);
                break;
            case "iso.acquire":
                if (result.CapabilityVersion == 2)
                {
                    var iso = result.Data!.Value.Deserialize<IsoAcquiredV2>(CommandProtocol.JsonOptions)!;
                    await output.WriteLineAsync($"{iso.DistroId}: acquired {iso.SizeBytes} bytes; " +
                        $"SHA-256 {iso.VerifiedSha256}; GPG verified: {iso.GpgVerified}")
                        .ConfigureAwait(false);
                    await output.WriteLineAsync(iso.LocalPath).ConfigureAwait(false);
                }
                else
                {
                    var iso = result.Data!.Value.Deserialize<IsoAcquired>(CommandProtocol.JsonOptions)!;
                    await output.WriteLineAsync($"{iso.DistroId}: acquired {iso.SizeBytes} bytes; " +
                        $"SHA-256 verified: {iso.Sha256Verified}; GPG verified: {iso.GpgVerified}")
                        .ConfigureAwait(false);
                }
                break;
            case "iso.operations":
                var operations = result.Data!.Value.Deserialize<IsoOperations>(CommandProtocol.JsonOptions)!;
                if (operations.Operations.Count == 0)
                    await output.WriteLineAsync("No installation image operation needs review.")
                        .ConfigureAwait(false);
                foreach (var operation in operations.Operations)
                    await output.WriteLineAsync($"{operation.OperationId:D}: {operation.State} " +
                        $"({operation.CurrentStage})").ConfigureAwait(false);
                break;
            case "artifact.acquire":
                var acquired = result.Data!.Value.Deserialize<ArtifactAcquired>(CommandProtocol.JsonOptions)!;
                await output.WriteLineAsync($"{acquired.DistroId}: verified artifact {acquired.ArtifactId}; " +
                    $"SHA-256 {acquired.Sha256}; GPG verified: {acquired.GpgVerified}")
                    .ConfigureAwait(false);
                break;
            case "artifact.status":
                var artifact = result.Data!.Value.Deserialize<ArtifactStatus>(CommandProtocol.JsonOptions)!;
                await output.WriteLineAsync($"{artifact.ArtifactId}: " +
                    $"{(artifact.VerifiedNow ? "verified now" : artifact.Present ? "verification failed" : "missing")}")
                    .ConfigureAwait(false);
                break;
            case "migration.inspect":
                var migration = result.Data!.Value.Deserialize<MigrationInspection>(CommandProtocol.JsonOptions)!;
                await output.WriteLineAsync($"Windows boot disks: {migration.WindowsBootDiskCount}; observed capacity: {migration.ObservedAvailableBytes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"} bytes")
                    .ConfigureAwait(false);
                foreach (var blocker in migration.BlockerCodes)
                    await output.WriteLineAsync($"Review: {blocker}").ConfigureAwait(false);
                break;
            case "migration.plan":
                if (result.CapabilityVersion == 2)
                {
                    var saved = result.Data!.Value.Deserialize<MigrationPlanResultV2>(CommandProtocol.JsonOptions)!;
                    await output.WriteLineAsync($"Plan {saved.PlanId}: {saved.DistroId}; " +
                        $"{saved.Disposition}; capacity {saved.CapacityState}; " +
                        $"required {saved.RequiredBytes} bytes; observed " +
                        $"{saved.ObservedAvailableBytes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"} bytes")
                        .ConfigureAwait(false);
                    foreach (var blocker in saved.BlockerCodes)
                        await output.WriteLineAsync($"Blocker: {blocker}").ConfigureAwait(false);
                }
                else
                {
                    var plan = result.Data!.Value.Deserialize<MigrationPlanResult>(CommandProtocol.JsonOptions)!;
                    await output.WriteLineAsync($"{plan.DistroId}: {plan.Disposition}; required {plan.RequiredBytes} bytes; observed {plan.ObservedAvailableBytes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"} bytes")
                        .ConfigureAwait(false);
                    foreach (var blocker in plan.BlockerCodes)
                        await output.WriteLineAsync($"Blocker: {blocker}").ConfigureAwait(false);
                }
                break;
            case "migration.plan.read":
                var previous = result.Data!.Value.Deserialize<MigrationPlanResultV2>(CommandProtocol.JsonOptions)!;
                await output.WriteLineAsync($"Plan {previous.PlanId}: {previous.DistroId}; " +
                    $"{previous.Disposition}; capacity {previous.CapacityState}; " +
                    $"required {previous.RequiredBytes} bytes")
                    .ConfigureAwait(false);
                break;
            case "migration.target.bind":
                var binding = result.Data!.Value.Deserialize<MigrationTargetBinding>(
                    CommandProtocol.JsonOptions)!;
                await output.WriteLineAsync($"Target {binding.TargetId} bound to advisory plan " +
                    $"{binding.PlanId}; executable: {binding.Executable}").ConfigureAwait(false);
                break;
            case "migration.target.allocate":
                var allocation = result.Data!.Value.Deserialize<MigrationAllocationResult>(
                    CommandProtocol.JsonOptions)!;
                await output.WriteLineAsync($"Allocation {allocation.AllocationId}: " +
                    $"{allocation.Scope}, shrink {allocation.PlannedShrinkBytes} bytes; " +
                    $"installer layout unbound; executable: {allocation.Executable}")
                    .ConfigureAwait(false);
                break;
            case "migration.layout.plan":
                var layout = result.Data!.Value.Deserialize<MigrationLayoutPlanResult>(
                    CommandProtocol.JsonOptions)!;
                await output.WriteLineAsync($"Reviewed layout {layout.GenerationId}: " +
                    $"{layout.State}, {layout.Disposition}; requires {layout.RequiredBytes} bytes within " +
                    $"{layout.PlannedShrinkBytes} bytes selected; executable: {layout.Executable}")
                    .ConfigureAwait(false);
                foreach (var extent in layout.Extents)
                    await output.WriteLineAsync($"  {extent.Role}: {extent.SizeBytes} bytes at " +
                        $"{extent.OffsetBytes}; filesystem {extent.FileSystem}")
                        .ConfigureAwait(false);
                break;
            case "system.capabilities":
                var catalogue = result.Data!.Value.Deserialize<CapabilityDescriptor[]>(CommandProtocol.JsonOptions)!;
                foreach (var capability in catalogue)
                    await output.WriteLineAsync($"{capability.Id} v{capability.Version} ({capability.Kind}, {capability.Risk})")
                        .ConfigureAwait(false);
                break;
            default:
                await output.WriteLineAsync(JsonSerializer.Serialize(result.Data, HumanJson)).ConfigureAwait(false);
                break;
        }
    }
}

/// <summary>Bounded human display; machine progress retains structured values.</summary>
internal sealed class HumanCommandProgress(TextWriter error) : IProgress<CommandProgress>
{
    private readonly object _gate = new();
    private string? _phase;
    private int _lastPercentBucket = -1;

    public void Report(CommandProgress value)
    {
        if (string.IsNullOrWhiteSpace(value.Phase)) return;
        lock (_gate)
        {
            var changedPhase = !string.Equals(_phase, value.Phase, StringComparison.Ordinal);
            if (changedPhase)
            {
                _phase = value.Phase;
                _lastPercentBucket = -1;
            }

            int? percentBucket = value is { Completed: >= 0, Total: > 0 }
                ? (int)Math.Min(100, (double)value.Completed.Value /
                    value.Total.Value * 100) / 10 * 10
                : null;
            if (changedPhase)
            {
                _lastPercentBucket = percentBucket ?? -1;
                error.WriteLine(percentBucket is > 0
                    ? $"{value.Phase} {percentBucket}%" : value.Phase);
            }
            else if (percentBucket is { } bucket && bucket > _lastPercentBucket)
            {
                _lastPercentBucket = bucket;
                if (bucket > 0) error.WriteLine($"{value.Phase} {bucket}%");
            }
        }
    }
}
