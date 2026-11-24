using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Igloo.Command.Contracts;
using Igloo.Core.Abstractions;
using Igloo.Core.Runtime;
using Igloo.Core.Services;
using Microsoft.Extensions.Logging;

namespace Igloo.Core.Host;

/// <summary>Builds the handlers of the Community capability family over the backend's own interfaces.</summary>
public static class CommunityGateway
{
    public static IReadOnlyList<ICommandHandler> CreateHandlers(IProviderCatalog catalog,
        IProviderCompatibility providers, IPreflightWorkflow preflight, IUserProfileInspection profile,
        IMigrationStagingWorkflow staging, IInstallationPreparation installation,
        IWindowsMaintenance maintenance, IUsbPreparation usb)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(preflight);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(staging);
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(maintenance);
        ArgumentNullException.ThrowIfNull(usb);
        var observed = new ObservedLinux();
        return
        [
            Query<CommunityNoInput, CommunityCatalog>(CommunityCapabilities.Catalog, (_, _, _) =>
                Task.FromResult(new CommunityCatalog(catalog.LoadedDistros.Select(distro =>
                    new CommunityCatalogEntry(distro, distro.SourceDirectory, providers.IsLoaded(distro.Id))).ToArray()))),
            Query<CommunityReportInput, CommunityEvaluation>(CommunityCapabilities.ProvidersEvaluate, (input, _, _) =>
                Task.FromResult(new CommunityEvaluation(catalog.LoadedDistros.Select(distro =>
                    Evaluate(providers, distro.Id, input.Report)).ToArray()))),
            Query<CommunityDistroInput, CommunityProviderInspection>(CommunityCapabilities.ProviderInspect,
                async (input, _, ct) => new(await providers.InspectAsync(Required(input.DistroId), ct).ConfigureAwait(false))),
            Query<CommunityNoInput, PreflightReport>(CommunityCapabilities.SystemInspect, async (_, _, ct) =>
            {
                var report = await preflight.InspectAsync(ct).ConfigureAwait(false);
                observed.Remember(report);
                return report;
            }),
            Mutation<CommunityDiskNumberInput, CommunityBytes>(CommunityCapabilities.SystemReclaim, RiskClass.Elevated,
                async (input, _, ct) => new(await preflight.ReclaimAdjacentFreeSpaceAsync(input.DiskNumber, ct)
                    .ConfigureAwait(false))),
            Mutation<CommunityLinuxRemoveInput, CommunityDone>(CommunityCapabilities.LinuxRemove, RiskClass.Destructive,
                async (input, call, ct) =>
                {
                    // Only what this process itself reported is removed; a caller cannot describe a partition of its own.
                    observed.Require(input.Installations, input.Leftovers);
                    await preflight.RemoveLinuxAsync(input.Installations, input.Leftovers, input.RemovingAllLinux,
                        call.Progress<string>(), ct).ConfigureAwait(false);
                    return new();
                }),
            Query<CommunityNoInput, CommunityPackages>(CommunityCapabilities.ProfilePackages, (_, _, _) =>
                Task.FromResult(new CommunityPackages(profile.GetSuggestedPackages()))),
            Query<CommunityNoInput, CommunityText>(CommunityCapabilities.ProfilePicture, (_, _, _) =>
                Task.FromResult(new CommunityText(profile.FindAccountPicture()))),
            Query<CommunityNameInput, CommunityText>(CommunityCapabilities.ProfileFlatpak, (input, _, _) =>
                Task.FromResult(new CommunityText(profile.FlatpakForBrowser(input.Name)))),
            Mutation<LocalMigrationStagingInput, FileStagingResult>(CommunityCapabilities.StagingRun, RiskClass.Elevated,
                (input, call, ct) => staging.StageAsync(input, Throttle(call.Progress<FileStagingProgress>(),
                    (current, previous) => previous is null || current.Phase != previous.Phase ||
                        (current.BytesTotal > 0 && current.BytesCopied >= current.BytesTotal)), ct)),
            Query<CommunityDistroInput, CommunityAvailability>(CommunityCapabilities.InstallAvailability, (input, _, _) =>
                Task.FromResult(CommunityPayload.From(input.DistroId is { Length: > 0 } distroId
                    ? installation.GetDistroPreparationAvailability(distroId)
                    : installation.PreparationAvailability))),
            Query<CommunityWarmImageInput, CommunityDone>(CommunityCapabilities.InstallWarmImage, async (input, _, ct) =>
            {
                await installation.WarmSpaceCheckAsync(input.DistroId, input.VerifiedIso, ct).ConfigureAwait(false);
                return new();
            }),
            Query<CommunityDiskInput, CommunityDone>(CommunityCapabilities.InstallWarmShrink, async (input, _, ct) =>
            {
                await installation.WarmShrinkEstimateAsync(input.Disk, ct).ConfigureAwait(false);
                return new();
            }),
            Query<CommunityMeasureInput, DirectInstallSpaceEstimate>(CommunityCapabilities.InstallMeasure,
                (input, _, ct) => installation.MeasureSpaceAsync(input.DistroId, input.TargetDisk,
                    input.VerifiedIso, input.SelectedFiles, ct)),
            Mutation<CommunityPrepareInput, CommunityDone>(CommunityCapabilities.InstallPrepare, RiskClass.Destructive,
                async (input, call, ct) =>
                {
                    await installation.PrepareAsync(input.DistroId, input.TargetDisk, input.LinuxSizeBytes,
                        input.VerifiedIso, input.StagingDirectory, input.Stage2Url,
                        Throttle(call.Progress<DirectInstallProgress>(), (current, previous) => previous is null ||
                            current.Phase != previous.Phase || current.Message != previous.Message ||
                            (current.BytesTotal > 0 && current.BytesWritten >= current.BytesTotal)), ct)
                        .ConfigureAwait(false);
                    return new();
                }),
            Mutation<CommunityNoInput, CommunityDone>(CommunityCapabilities.InstallRegisterBoot, RiskClass.Destructive,
                async (_, call, ct) =>
                {
                    await installation.RegisterBootEntryAsync(call.Progress<DirectInstallProgress>(), ct)
                        .ConfigureAwait(false);
                    return new();
                }),
            Mutation<CommunityBootCleanupInput, CommunityBootCleanupResult>(CommunityCapabilities.BootCleanup,
                RiskClass.Elevated, async (input, _, ct) => new(await installation.CleanUpBootEntriesAsync(
                    input.InstallerPartitionGuid, input.BcdEntry, ct).ConfigureAwait(false))),
            Mutation<CommunityDriveInput, CommunityExitCode>(CommunityCapabilities.BitLockerOff, RiskClass.Elevated,
                async (input, _, ct) => new(await maintenance.StartBitLockerDecryptionAsync(input.SystemDrive, ct)
                    .ConfigureAwait(false))),
            Mutation<CommunityNoInput, CommunityDone>(CommunityCapabilities.RestartFirmware, RiskClass.Elevated,
                (_, _, _) =>
                {
                    maintenance.RestartToFirmware();
                    return Task.FromResult(new CommunityDone());
                }),
            Mutation<CommunityNoInput, CommunityDone>(CommunityCapabilities.RestartInstaller, RiskClass.Elevated,
                (_, _, _) =>
                {
                    maintenance.RestartToInstaller();
                    return Task.FromResult(new CommunityDone());
                }),
            Query<CommunityNoInput, CommunityUsbDrives>(CommunityCapabilities.UsbDrives, async (_, _, ct) =>
                new(await usb.EnumerateDrivesAsync(ct).ConfigureAwait(false))),
            Mutation<CommunityUsbWriteInput, CommunityDone>(CommunityCapabilities.UsbWrite, RiskClass.Destructive,
                async (input, call, ct) =>
                {
                    var frames = call.Progress<CommunityUsbProgress>();
                    await usb.WriteAsync(input.Input,
                        frames is null ? null : new Relay<UsbWriteProgress>(value => frames.Report(new(value, null))),
                        frames is null || !input.ReportResize ? null
                            : new Relay<string>(value => frames.Report(new(null, value))), ct).ConfigureAwait(false);
                    return new();
                }),
        ];
    }

    private static CommunityEvaluationEntry Evaluate(IProviderCompatibility providers, string distroId,
        PreflightReport report)
    {
        try
        {
            return new(distroId, providers.Evaluate(distroId, report), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One provider that cannot be evaluated is that provider's answer, not the end of the list.
            return new(distroId, null, CommunityFailure.From(ex));
        }
    }

    private static string Required(string? value) =>
        string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("A distribution ID is required.") : value;

    private static ThrottledProgress<T>? Throttle<T>(IProgress<T>? inner, Func<T, T?, bool> force) =>
        inner is null ? null : new ThrottledProgress<T>(inner, forceWhen: force);

    private static CommunityHandler<TInput, TResult> Query<TInput, TResult>(string id,
        Func<TInput, CommunityCall, CancellationToken, Task<TResult>> body)
        where TInput : class where TResult : class =>
        new(id, CommandKind.Query, RiskClass.Low, body);

    private static CommunityHandler<TInput, TResult> Mutation<TInput, TResult>(string id, RiskClass risk,
        Func<TInput, CommunityCall, CancellationToken, Task<TResult>> body)
        where TInput : class where TResult : class =>
        new(id, CommandKind.Mutation, risk, body);

    private sealed class Relay<T>(Action<T> forward) : IProgress<T>
    {
        public void Report(T value) => forward(value);
    }

    // The Linux installations and installer leftovers this process handed out, by their serialised form.
    private sealed class ObservedLinux
    {
        private readonly ConcurrentDictionary<string, byte> _known = new(StringComparer.Ordinal);

        internal void Remember(PreflightReport report)
        {
            foreach (var installation in report.LinuxInstallations) _known[Key(installation)] = 0;
            foreach (var leftover in report.SeedLeftovers) _known[Key(leftover)] = 0;
        }

        internal void Require(IReadOnlyList<LinuxInstallation> installations, IReadOnlyList<SeedLeftover> leftovers)
        {
            ArgumentNullException.ThrowIfNull(installations);
            ArgumentNullException.ThrowIfNull(leftovers);
            if (installations.Any(item => !_known.ContainsKey(Key(item))) ||
                leftovers.Any(item => !_known.ContainsKey(Key(item))))
                throw new InvalidOperationException(
                    "The selected Linux installation is not in the current system check. Refresh and try again.");
        }

        private static string Key<T>(T item) => typeof(T).Name + JsonSerializer.Serialize(item, CommunityPayload.Json);
    }
}

/// <summary>The request a handler serves, as the source of its typed progress.</summary>
internal sealed class CommunityCall(CommandRequest request, IProgress<CommandProgress>? frames)
{
    internal IProgress<T>? Progress<T>() => frames is null ? null : new Frames<T>(request, frames);

    private sealed class Frames<T>(CommandRequest request, IProgress<CommandProgress> frames) : IProgress<T>
    {
        public void Report(T value) => frames.Report(new(request.RequestId, request.OperationId,
            CommunityPayload.EncodeProgress(value)));
    }
}

internal sealed class CommunityHandler<TInput, TResult>(string id, CommandKind kind, RiskClass risk,
    Func<TInput, CommunityCall, CancellationToken, Task<TResult>> body) : ICommandHandler
    where TInput : class where TResult : class
{
    public CapabilityDescriptor Descriptor { get; } = new(id, 1, 1, 1, kind, risk, false,
        kind == CommandKind.Mutation ? AuthorityRequirement.Administrator : AuthorityRequirement.User, []);

    public async Task<object> ExecuteAsync(CommandRequest request, IProgress<CommandProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var input = request.Input.Deserialize<TInput>(CommunityPayload.Json) ?? throw new JsonException();
        CommunityOutcome outcome;
        try
        {
            var value = await body(input, new CommunityCall(request, progress), cancellationToken)
                .ConfigureAwait(false);
            outcome = new(JsonSerializer.SerializeToElement(value, CommunityPayload.Json), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The failure travels as data and is raised again in the wizard as the type the backend raised.
            outcome = new(null, CommunityFailure.From(ex));
        }
        return JsonSerializer.SerializeToElement(outcome, CommunityPayload.Json);
    }
}

/// <summary>Writes the backend's log lines beside the wizard's own, in the same line format.</summary>
internal sealed class BackendLogFileProvider(string directory) : ILoggerProvider
{
    private readonly object _gate = new();

    public ILogger CreateLogger(string categoryName) => new Writer(this, categoryName);

    public void Dispose() { }

    private void Write(LogLevel level, string category, string message, Exception? exception)
    {
        var now = DateTimeOffset.Now;
        var line = new StringBuilder()
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture))
            .Append(" [").Append(Abbreviation(level)).Append("] ")
            .Append(category).Append(": ").AppendLine(message);
        if (exception is not null) line.AppendLine(exception.ToString());
        var bytes = Encoding.UTF8.GetBytes(line.ToString());
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(directory);
                using var stream = new FileStream(Path.Join(directory,
                        "igloo-cli-" + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log"),
                    FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                stream.Write(bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A log line never fails the operation it describes.
            }
        }
    }

    private static string Abbreviation(LogLevel level) => level switch
    {
        LogLevel.Trace => "VRB",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        _ => "FTL",
    };

    private sealed class Writer(BackendLogFileProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            if (IsEnabled(logLevel)) owner.Write(logLevel, category, formatter(state, exception), exception);
        }
    }
}
