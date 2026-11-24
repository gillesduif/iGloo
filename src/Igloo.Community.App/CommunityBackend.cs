using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Igloo.Cli.Client;
using Igloo.Command.Contracts;
using Igloo.Core.Abstractions;
using Igloo.Core.Host;
using Igloo.Core.Models;
using Igloo.Core.Runtime;

namespace Igloo.Community.App;

/// <summary>Carries one request to the backend: the CLI session in the product, a dispatcher in tests.</summary>
internal interface ICommunityTransport
{
    Task<CommandResult> ExecuteAsync(CommandRequest request, IProgress<CommandProgress>? progress,
        CancellationToken cancellationToken);
}

/// <summary>The CLI process the wizard's backend runs in; started on first use and again after it ended.</summary>
internal sealed class CliSessionTransport(string applicationDirectory)
    : ICommunityTransport, IAsyncDisposable, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CliCommandSession? _session;
    private Task<byte[]>? _identity;
    private bool _disposed;
    private int _closing;

    public async Task<CommandResult> ExecuteAsync(CommandRequest request, IProgress<CommandProgress>? progress,
        CancellationToken cancellationToken)
    {
        var session = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await session.ExecuteAsync(request, progress, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CliCommandSession> OpenAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session is { IsOpen: true } open) return open;
            if (_session is { } ended)
            {
                _session = null;
                await ended.DisposeAsync().ConfigureAwait(false);
            }
            // A session after the first runs only the package the first one ran.
            var pinned = _identity is null ? default : new ReadOnlyMemory<byte>(await _identity.ConfigureAwait(false));
            if (_identity is not null && pinned.IsEmpty)
                throw new CliTransportException(CliTransportError.IdentityMismatch,
                    "The packaged CLI files could not be verified.");
            // Not the caller's token: one cancelled request must not end the start every other request waits for.
            _session = await CliCommandSession.StartForApplicationAsync(applicationDirectory,
                CommunityCapabilities.SessionProfile, pinned, CancellationToken.None).ConfigureAwait(false);
            // Read behind the first start, so the window does not wait for it.
            _identity ??= Task.Run(() =>
            {
                try
                {
                    return CliCommandSession.ReadApplicationPackageIdentity(applicationDirectory);
                }
                catch (CliTransportException)
                {
                    return [];
                }
            });
            return _session;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _disposed = true;
            if (_session is { } session) await session.DisposeAsync().ConfigureAwait(false);
            _session = null;
        }
        finally
        {
            _gate.Release();
        }
        _gate.Dispose();
    }

    // A container that is disposed synchronously still closes the session.
    public void Dispose() => Task.Run(async () => await DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
}

/// <summary>Sends a Community capability request and gives back its value, or raises the failure the backend raised.</summary>
internal sealed class CommunityBackendClient(ICommunityTransport transport)
{
    internal Task<TResult> InvokeAsync<TResult>(string capability, object input,
        CancellationToken cancellationToken = default) where TResult : class =>
        InvokeAsync<TResult, CommunityDone>(capability, input, null, cancellationToken);

    internal async Task<TResult> InvokeAsync<TResult, TProgress>(string capability, object input,
        IProgress<TProgress>? progress, CancellationToken cancellationToken = default)
        where TResult : class where TProgress : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        ArgumentNullException.ThrowIfNull(input);
        var request = new CommandRequest(CommandProtocol.Version, capability, 1, Guid.NewGuid(), Guid.NewGuid(),
            JsonSerializer.SerializeToElement(input, input.GetType(), CommunityPayload.Json));
        var result = await transport.ExecuteAsync(request,
            progress is null ? null : new Frames<TProgress>(progress), cancellationToken).ConfigureAwait(false);
        if (result.Error is { } error)
            throw error.Code switch
            {
                CommandErrorCode.Cancelled => new OperationCanceledException("Operation cancelled.", cancellationToken),
                CommandErrorCode.ResourceBusy => new ResourceBusyException(),
                _ => new InvalidOperationException($"The iGloo backend did not run {capability} ({error.Code})."),
            };
        try
        {
            var outcome = result.Data?.Deserialize<CommunityOutcome>(CommunityPayload.Json)
                ?? throw new InvalidDataException($"The iGloo backend returned no result for {capability}.");
            if (outcome.Failure is { } failure) throw failure.ToException();
            return outcome.Value?.Deserialize<TResult>(CommunityPayload.Json)
                ?? throw new InvalidDataException($"The iGloo backend returned no result for {capability}.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The iGloo backend returned an unreadable result for {capability}.", ex);
        }
    }

    // For the synchronous members of the backend's interfaces; never on a thread the request itself needs.
    internal TResult Invoke<TResult>(string capability, object input) where TResult : class =>
        Task.Run(() => InvokeAsync<TResult>(capability, input)).GetAwaiter().GetResult();

    private sealed class Frames<TProgress>(IProgress<TProgress> progress) : IProgress<CommandProgress>
        where TProgress : class
    {
        public void Report(CommandProgress value)
        {
            // The dispatcher's own frames carry a plain phase name and are not for the wizard.
            if (CommunityPayload.TryDecodeProgress<TProgress>(value.Phase, out var decoded) && decoded is not null)
                progress.Report(decoded);
        }
    }
}

internal sealed class CliProviderCatalog(CommunityBackendClient backend) : IBackendCatalog, IProviderCatalog
{
    private IReadOnlyList<CommunityCatalogEntry> _entries = [];

    public IReadOnlyList<DistroManifest> LoadedDistros { get; private set; } = [];

    internal bool IsLoaded(string distroId) => _entries.Any(entry => entry.Loaded &&
        string.Equals(entry.Manifest.Id, distroId, StringComparison.Ordinal));

    // The CLI reads the provider package beside itself, which is the directory the wizard names.
    public async Task LoadAsync(string distrosDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distrosDirectory);
        var catalog = await backend.InvokeAsync<CommunityCatalog>(CommunityCapabilities.Catalog,
            new CommunityNoInput(), cancellationToken).ConfigureAwait(false);
        _entries = catalog.Distros;
        LoadedDistros = catalog.Distros
            .Select(entry => entry.Manifest with { SourceDirectory = entry.SourceDirectory }).ToArray();
    }
}

internal sealed class CliProviderCompatibility(CommunityBackendClient backend, CliProviderCatalog catalog)
    : IProviderCompatibility
{
    // One request per report: the wizard asks for every distribution in turn.
    private readonly ConditionalWeakTable<PreflightReport, Dictionary<string, CommunityEvaluationEntry>>
        _evaluations = [];

    public bool IsLoaded(string distroId) => catalog.IsLoaded(distroId);

    public IReadOnlyList<PreflightFinding> Evaluate(string distroId, PreflightReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var evaluated = _evaluations.GetValue(report, key => backend.Invoke<CommunityEvaluation>(
                CommunityCapabilities.ProvidersEvaluate, new CommunityReportInput(key)).Distros
            .ToDictionary(entry => entry.DistroId, StringComparer.Ordinal));
        if (!evaluated.TryGetValue(distroId, out var entry)) return [];
        if (entry.Failure is { } failure) throw failure.ToException();
        return entry.Findings ?? [];
    }

    public async Task<ProviderInspection?> InspectAsync(string distroId,
        CancellationToken cancellationToken = default) =>
        (await backend.InvokeAsync<CommunityProviderInspection>(CommunityCapabilities.ProviderInspect,
            new CommunityDistroInput(distroId), cancellationToken).ConfigureAwait(false)).Inspection;
}

internal sealed class CliPreflightWorkflow(CommunityBackendClient backend) : IPreflightWorkflow
{
    public Task<PreflightReport> InspectAsync(CancellationToken cancellationToken = default) =>
        backend.InvokeAsync<PreflightReport>(CommunityCapabilities.SystemInspect, new CommunityNoInput(),
            cancellationToken);

    public async Task<long> ReclaimAdjacentFreeSpaceAsync(uint diskNumber,
        CancellationToken cancellationToken = default) =>
        (await backend.InvokeAsync<CommunityBytes>(CommunityCapabilities.SystemReclaim,
            new CommunityDiskNumberInput(diskNumber), cancellationToken).ConfigureAwait(false)).Bytes;

    public Task RemoveLinuxAsync(IReadOnlyList<LinuxInstallation> installations,
        IReadOnlyList<SeedLeftover> leftovers, bool removingAllLinux, IProgress<string>? progress,
        CancellationToken cancellationToken = default) =>
        backend.InvokeAsync<CommunityDone, string>(CommunityCapabilities.LinuxRemove,
            new CommunityLinuxRemoveInput(installations, leftovers, removingAllLinux), progress, cancellationToken);
}

internal sealed class CliUserProfileInspection(CommunityBackendClient backend) : IUserProfileInspection
{
    public IReadOnlyList<AppSuggestion> GetSuggestedPackages() =>
        backend.Invoke<CommunityPackages>(CommunityCapabilities.ProfilePackages, new CommunityNoInput()).Suggestions;

    public string? FindAccountPicture() =>
        backend.Invoke<CommunityText>(CommunityCapabilities.ProfilePicture, new CommunityNoInput()).Value;

    public string? FlatpakForBrowser(string browserName) =>
        backend.Invoke<CommunityText>(CommunityCapabilities.ProfileFlatpak, new CommunityNameInput(browserName)).Value;
}

internal sealed class CliMigrationStagingWorkflow(CommunityBackendClient backend) : IMigrationStagingWorkflow
{
    public Task<FileStagingResult> StageAsync(LocalMigrationStagingInput input,
        IProgress<FileStagingProgress>? progress, CancellationToken cancellationToken = default) =>
        backend.InvokeAsync<FileStagingResult, FileStagingProgress>(CommunityCapabilities.StagingRun, input,
            progress, cancellationToken);
}

internal sealed class CliInstallationPreparation(CommunityBackendClient backend) : IInstallationPreparation
{
    public Observation<bool> PreparationAvailability => Availability(null);

    public Observation<bool> GetDistroPreparationAvailability(string distroId) => Availability(distroId);

    private Observation<bool> Availability(string? distroId) => CommunityPayload.ToObservation(
        backend.Invoke<CommunityAvailability>(CommunityCapabilities.InstallAvailability,
            new CommunityDistroInput(distroId)));

    public Task<DirectInstallSpaceEstimate> MeasureSpaceAsync(string distroId, DiskInfo targetDisk,
        IsoAcquisitionResult verifiedIso, FileStagingRequest selectedFiles,
        CancellationToken cancellationToken = default) =>
        backend.InvokeAsync<DirectInstallSpaceEstimate>(CommunityCapabilities.InstallMeasure,
            new CommunityMeasureInput(distroId, targetDisk, verifiedIso, selectedFiles), cancellationToken);

    public Task WarmSpaceCheckAsync(string distroId, IsoAcquisitionResult verifiedIso,
        CancellationToken cancellationToken = default) =>
        backend.InvokeAsync<CommunityDone>(CommunityCapabilities.InstallWarmImage,
            new CommunityWarmImageInput(distroId, verifiedIso), cancellationToken);

    public Task WarmShrinkEstimateAsync(DiskInfo disk, CancellationToken cancellationToken = default) =>
        backend.InvokeAsync<CommunityDone>(CommunityCapabilities.InstallWarmShrink,
            new CommunityDiskInput(disk), cancellationToken);

    public Task PrepareAsync(string distroId, DiskInfo targetDisk, long linuxSizeBytes,
        IsoAcquisitionResult verifiedIso, string stagingDirectory, Uri? stage2Url,
        IProgress<DirectInstallProgress>? progress, CancellationToken cancellationToken = default) =>
        backend.InvokeAsync<CommunityDone, DirectInstallProgress>(CommunityCapabilities.InstallPrepare,
            new CommunityPrepareInput(distroId, targetDisk, linuxSizeBytes, verifiedIso, stagingDirectory,
                stage2Url), progress, cancellationToken);

    public Task RegisterBootEntryAsync(IProgress<DirectInstallProgress>? progress,
        CancellationToken cancellationToken = default) =>
        backend.InvokeAsync<CommunityDone, DirectInstallProgress>(CommunityCapabilities.InstallRegisterBoot,
            new CommunityNoInput(), progress, cancellationToken);

    public async Task<BootCleanupOutcome> CleanUpBootEntriesAsync(string installerPartitionGuid, string bcdEntry,
        CancellationToken cancellationToken = default) =>
        (await backend.InvokeAsync<CommunityBootCleanupResult>(CommunityCapabilities.BootCleanup,
            new CommunityBootCleanupInput(installerPartitionGuid, bcdEntry), cancellationToken)
            .ConfigureAwait(false)).Outcome;
}

internal sealed class CliWindowsMaintenance(CommunityBackendClient backend) : IWindowsMaintenance
{
    public async Task<int> StartBitLockerDecryptionAsync(string systemDrive,
        CancellationToken cancellationToken = default) =>
        (await backend.InvokeAsync<CommunityExitCode>(CommunityCapabilities.BitLockerOff,
            new CommunityDriveInput(systemDrive), cancellationToken).ConfigureAwait(false)).ExitCode;

    public void RestartToFirmware() =>
        backend.Invoke<CommunityDone>(CommunityCapabilities.RestartFirmware, new CommunityNoInput());

    public void RestartToInstaller() =>
        backend.Invoke<CommunityDone>(CommunityCapabilities.RestartInstaller, new CommunityNoInput());
}

internal sealed class CliUsbPreparation(CommunityBackendClient backend) : IUsbPreparation
{
    public async Task<IReadOnlyList<UsbDriveInfo>> EnumerateDrivesAsync(
        CancellationToken cancellationToken = default) =>
        (await backend.InvokeAsync<CommunityUsbDrives>(CommunityCapabilities.UsbDrives, new CommunityNoInput(),
            cancellationToken).ConfigureAwait(false)).Drives;

    public Task WriteAsync(UsbPreparationInput input, IProgress<UsbWriteProgress>? progress,
        IProgress<string>? resizeProgress, CancellationToken cancellationToken = default) =>
        backend.InvokeAsync<CommunityDone, CommunityUsbProgress>(CommunityCapabilities.UsbWrite,
            new CommunityUsbWriteInput(input, resizeProgress is not null),
            progress is null && resizeProgress is null ? null : new UsbChannels(progress, resizeProgress),
            cancellationToken);

    private sealed class UsbChannels(IProgress<UsbWriteProgress>? write, IProgress<string>? resize)
        : IProgress<CommunityUsbProgress>
    {
        public void Report(CommunityUsbProgress value)
        {
            if (value.Write is { } written) write?.Report(written);
            if (value.Resize is { } resized) resize?.Report(resized);
        }
    }
}
