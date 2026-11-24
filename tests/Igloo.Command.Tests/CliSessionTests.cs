using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Igloo.Cli;
using Igloo.Cli.Client;
using Igloo.Command.Contracts;
using Igloo.Core.Host;
using Xunit;

namespace Igloo.Command.Tests;

public sealed class CliSessionTests
{
    private static readonly string[] Session = ["invoke", "--machine", "--session"];

    [Fact]
    public async Task One_process_serves_requests_in_turn_and_at_the_same_time()
    {
        await using var link = new Link(new ScriptedDispatcher(async (request, progress, ct) =>
        {
            progress?.Report(new(request.RequestId, null, "working", 1, 2));
            await Task.Delay(20, ct);
            return Succeeded(request, new { echo = request.CapabilityId });
        }));
        await link.Channel.OpenAsync(CancellationToken.None);

        var first = await link.Channel.ExecuteAsync(Request("one"), null, CancellationToken.None);
        var second = await link.Channel.ExecuteAsync(Request("two"), null, CancellationToken.None);
        var phases = new List<string>();
        var together = await Task.WhenAll(
            link.Channel.ExecuteAsync(Request("three"), new Capture(phases), CancellationToken.None),
            link.Channel.ExecuteAsync(Request("four"), null, CancellationToken.None));

        Assert.Equal("one", first.Data!.Value.GetProperty("echo").GetString());
        Assert.Equal("two", second.Data!.Value.GetProperty("echo").GetString());
        Assert.Equal(["three", "four"], together.Select(r => r.Data!.Value.GetProperty("echo").GetString()));
        Assert.Contains("working", phases);
        Assert.Equal(0, await link.CloseAsync());
        Assert.False(link.Abandoned);
    }

    [Fact]
    public async Task A_cancelled_request_ends_with_its_own_terminal_result_and_leaves_the_session_open()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var link = new Link(new ScriptedDispatcher(async (request, _, ct) =>
        {
            if (request.CapabilityId != "slow") return Succeeded(request, new { });
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                return Failed(request, CommandErrorCode.Cancelled);
            }
            return Succeeded(request, new { });
        }));
        await link.Channel.OpenAsync(CancellationToken.None);

        using var cancellation = new CancellationTokenSource();
        var slow = link.Channel.ExecuteAsync(Request("slow"), null, cancellation.Token);
        await started.Task;
        await cancellation.CancelAsync();
        var cancelled = await slow;
        var next = await link.Channel.ExecuteAsync(Request("quick"), null, CancellationToken.None);

        Assert.Equal(CommandErrorCode.Cancelled, cancelled.Error?.Code);
        Assert.True(next.Succeeded);
        Assert.True(link.Channel.IsOpen);
    }

    [Fact]
    public async Task A_session_that_loses_its_caller_with_work_in_flight_is_abandoned()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var link = new Link(new ScriptedDispatcher(async (request, _, ct) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) { }
            return Failed(request, CommandErrorCode.Cancelled);
        }));
        await link.Channel.OpenAsync(CancellationToken.None);

        var pending = link.Channel.ExecuteAsync(Request("slow"), null, CancellationToken.None);
        await started.Task;
        await link.CloseAsync();

        // The product's abandon ends the process; this one returns, and the loop then cancels what is left.
        Assert.True(link.Abandoned);
        Assert.Equal(CommandErrorCode.Cancelled, (await pending).Error?.Code);
    }

    [Fact]
    public async Task A_process_that_ends_fails_every_waiting_request_and_closes_the_session()
    {
        var toCli = new Pipe();
        var fromCli = new Pipe();
        await using var cliOutput = new StreamWriter(fromCli.Writer.AsStream(), new UTF8Encoding(false));
        await using var channel = new CliSessionChannel(
            new StreamWriter(toCli.Writer.AsStream(), new UTF8Encoding(false)),
            new StreamReader(fromCli.Reader.AsStream(), new UTF8Encoding(false, true)));
        await cliOutput.WriteLineAsync(JsonSerializer.Serialize(new CommandStreamEvent("hello",
            CommandProtocol.Version, Guid.Empty, Guid.Empty, "Igloo.Cli", "1.0.0.0"), CommandProtocol.JsonOptions));
        await cliOutput.FlushAsync();
        await channel.OpenAsync(CancellationToken.None);

        var waiting = channel.ExecuteAsync(Request("never"), null, CancellationToken.None);
        await cliOutput.DisposeAsync();

        var failure = await Assert.ThrowsAsync<CliTransportException>(() => waiting);
        Assert.Equal(CliTransportError.ProcessFailed, failure.Code);
        Assert.False(channel.IsOpen);
        await Assert.ThrowsAsync<CliTransportException>(() =>
            channel.ExecuteAsync(Request("after"), null, CancellationToken.None));
    }

    [Fact]
    public async Task A_frame_for_a_request_nobody_sent_breaks_the_session()
    {
        var toCli = new Pipe();
        var fromCli = new Pipe();
        await using var cliOutput = new StreamWriter(fromCli.Writer.AsStream(), new UTF8Encoding(false));
        await using var channel = new CliSessionChannel(
            new StreamWriter(toCli.Writer.AsStream(), new UTF8Encoding(false)),
            new StreamReader(fromCli.Reader.AsStream(), new UTF8Encoding(false, true)));
        await cliOutput.WriteLineAsync(JsonSerializer.Serialize(new CommandStreamEvent("hello",
            CommandProtocol.Version, Guid.Empty, Guid.Empty, "Igloo.Cli", "1.0.0.0"), CommandProtocol.JsonOptions));
        await cliOutput.FlushAsync();
        await channel.OpenAsync(CancellationToken.None);

        var waiting = channel.ExecuteAsync(Request("mine"), null, CancellationToken.None);
        await cliOutput.WriteLineAsync(JsonSerializer.Serialize(new CommandStreamEvent("accepted",
            CommandProtocol.Version, Guid.NewGuid(), Guid.NewGuid()), CommandProtocol.JsonOptions));
        await cliOutput.FlushAsync();

        var failure = await Assert.ThrowsAsync<CliTransportException>(() => waiting);
        Assert.Equal(CliTransportError.MalformedStream, failure.Code);
        Assert.False(channel.IsOpen);

        // A broken session gets no further request: the other side could run it with nobody reading its answer.
        await Assert.ThrowsAsync<CliTransportException>(() =>
            channel.ExecuteAsync(Request("late"), null, CancellationToken.None));
        Assert.True(toCli.Reader.TryRead(out var written));
        var sent = Encoding.UTF8.GetString(written.Buffer.ToArray());
        Assert.Contains("\"mine\"", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("\"late\"", sent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"type\":\"cancel\",\"requestId\":\"7b0b1a3e-52d5-4a59-9c0a-2f1d6a8e4b11\"}", true)]
    [InlineData("{\"requestId\":\"7b0b1a3e-52d5-4a59-9c0a-2f1d6a8e4b11\",\"type\":\"cancel\"}", true)]
    [InlineData("{\"type\":\"cancel\"}", false)]
    [InlineData("{\"type\":\"cancel\",\"requestId\":\"7b0b1a3e-52d5-4a59-9c0a-2f1d6a8e4b11\",\"more\":1}", false)]
    [InlineData("{\"type\":\"other\",\"requestId\":\"7b0b1a3e-52d5-4a59-9c0a-2f1d6a8e4b11\"}", false)]
    [InlineData("not json", false)]
    public void Only_an_exact_cancellation_object_is_read_as_one(string line, bool expected)
    {
        Assert.Equal(expected, CliApplication.TryReadCancellation(line, out var requestId));
        Assert.Equal(expected, requestId != Guid.Empty);
    }

    [Fact]
    public void The_community_profile_is_a_session_and_nothing_else_is()
    {
        Assert.True(CliApplication.IsSessionCommand(Session));
        Assert.True(CliApplication.IsSessionCommand([.. Session, CommunityCapabilities.SessionProfile]));
        Assert.True(CliApplication.IsCommunitySession([.. Session, CommunityCapabilities.SessionProfile]));
        Assert.False(CliApplication.IsCommunitySession(Session));
        Assert.False(CliApplication.IsSessionCommand([.. Session, "fleet"]));
        Assert.False(CliApplication.IsSessionCommand(["invoke", "--machine"]));
    }

    [Fact]
    public async Task The_built_cli_serves_the_community_family_only_in_the_community_session()
    {
        await using (var plain = await CliCommandSession.StartAsync(Executable()))
        {
            Assert.True((await plain.ExecuteAsync(Request("system.version"))).Succeeded);
            var listed = (await plain.ExecuteAsync(Request("system.capabilities"))).Data!.Value
                .Deserialize<CapabilityDescriptor[]>(CommandProtocol.JsonOptions)!;
            Assert.DoesNotContain(listed, d => d.Id.StartsWith("community.", StringComparison.Ordinal));
            Assert.Equal(CommandErrorCode.UnsupportedCapability,
                (await plain.ExecuteAsync(Request(CommunityCapabilities.Catalog))).Error?.Code);
        }

        await using var community = await CliCommandSession.StartAsync(Executable(),
            CommunityCapabilities.SessionProfile);
        var offered = (await community.ExecuteAsync(Request("system.capabilities"))).Data!.Value
            .Deserialize<CapabilityDescriptor[]>(CommandProtocol.JsonOptions)!;
        Assert.Equal(22, offered.Count(d => d.Id.StartsWith("community.", StringComparison.Ordinal)));
        // Reading the catalogue touches no disk; no other member of the family is ever sent to a real process here.
        var answer = await community.ExecuteAsync(Request(CommunityCapabilities.Catalog));
        var catalog = answer.Data!.Value.Deserialize<CommunityOutcome>(CommunityPayload.Json)!.Value!.Value
            .Deserialize<CommunityCatalog>(CommunityPayload.Json)!;
        Assert.Contains(catalog.Distros, d => d.Manifest.Id == "debian" && d.Loaded &&
            Directory.Exists(d.SourceDirectory));
        Assert.True(community.IsOpen);
    }

    private static string Executable()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "Igloo.sln"))) root = root.Parent;
        // The CLI built in the same configuration as this assembly.
        var framework = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        return Path.Join(root!.FullName, "src", "Igloo.Cli", "Igloo.Cli", "bin", configuration, "portable",
            framework, CliExecutableLocator.ExecutableName);
    }

    private static CommandRequest Request(string capability) => CliCommandClient.Request(capability, new { });

    private static CommandResult Succeeded(CommandRequest request, object data) => new(CommandProtocol.Version,
        request.CapabilityId, request.CapabilityVersion, request.RequestId, request.CorrelationId, null, true,
        JsonSerializer.SerializeToElement(data, CommandProtocol.JsonOptions), null, [], []);

    private static CommandResult Failed(CommandRequest request, CommandErrorCode code) => new(CommandProtocol.Version,
        request.CapabilityId, request.CapabilityVersion, request.RequestId, request.CorrelationId, null, false,
        null, new(code, "Stopped."), [], []);

    private sealed class Capture(List<string> phases) : IProgress<CommandProgress>
    {
        public void Report(CommandProgress value)
        {
            lock (phases) phases.Add(value.Phase);
        }
    }

    private sealed class ScriptedDispatcher(
        Func<CommandRequest, IProgress<CommandProgress>?, CancellationToken, Task<CommandResult>> run)
        : ICommandDispatcher
    {
        public IReadOnlyList<CapabilityDescriptor> Capabilities => [];

        public Task<CommandResult> ExecuteAsync(CommandRequest request,
            IProgress<CommandProgress>? progress = null, CancellationToken cancellationToken = default) =>
            run(request, progress, cancellationToken);
    }

    // The CLI's session loop and the client's channel, joined by two in-memory pipes.
    private sealed class Link : IAsyncDisposable
    {
        private readonly Task<int> _cli;
        private readonly StreamWriter _toCli;
        private readonly StreamReader _fromCli;
        private readonly StreamReader _cliInput;
        private readonly StreamWriter _cliOutput;
        private int _abandoned;

        internal Link(ICommandDispatcher dispatcher)
        {
            var toCli = new Pipe();
            var fromCli = new Pipe();
            _toCli = new StreamWriter(toCli.Writer.AsStream(), new UTF8Encoding(false));
            _fromCli = new StreamReader(fromCli.Reader.AsStream(), new UTF8Encoding(false, true));
            _cliInput = new StreamReader(toCli.Reader.AsStream(), new UTF8Encoding(false, true));
            _cliOutput = new StreamWriter(fromCli.Writer.AsStream(), new UTF8Encoding(false));
            Channel = new CliSessionChannel(_toCli, _fromCli);
            _cli = Task.Run(async () =>
            {
                try
                {
                    return await CliApplication.RunAsync(Session, dispatcher, _cliInput, _cliOutput,
                        TextWriter.Null, null, () => Interlocked.Exchange(ref _abandoned, 1));
                }
                finally
                {
                    await _cliOutput.DisposeAsync();
                }
            });
        }

        internal CliSessionChannel Channel { get; }
        internal bool Abandoned => Volatile.Read(ref _abandoned) != 0;

        internal async Task<int> CloseAsync()
        {
            await Channel.DisposeAsync();
            return await _cli;
        }

        public async ValueTask DisposeAsync()
        {
            await Channel.DisposeAsync();
            await _cli;
            await _toCli.DisposeAsync();
            await _cliOutput.DisposeAsync();
            _fromCli.Dispose();
            _cliInput.Dispose();
        }
    }
}
