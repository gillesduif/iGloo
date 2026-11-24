using System.ComponentModel;
using System.IO;
using System.Text.Json;
using FluentAssertions;
using Igloo.Command.Contracts;
using Igloo.Core.Abstractions;
using Igloo.Core.Host;
using Igloo.Core.Models;
using Igloo.Core.Runtime;
using Igloo.Core.Safety;
using Igloo.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Igloo.Community.App.Tests;

/// <summary>The wizard's proxies against the backend's handlers, with every request, frame and result passed through its wire text.</summary>
public sealed class CommunityBackendTests
{
    private static readonly PartitionInfo LinuxRoot = new(5, "ext4", 30L << 30, "Linux café", false, false,
        OffsetBytes: 200L << 30, GptType: "{0fc63daf-8483-4772-8e79-3d69d8477de4}");

    private static readonly DiskInfo Disk = new(@"\\.\PHYSICALDRIVE0", "Corsair MP700", 931L << 30, 12L << 30, "GPT",
        [
            new(1, "FAT32", 100L << 20, "EFI", true, false, OffsetBytes: 1 << 20),
            new(3, "NTFS", 700L << 30, "Windows", false, true, ShrinkableBytes: 300L << 30, OffsetBytes: 117 << 20),
            LinuxRoot,
        ])
    { GptDiskGuid = Guid.Parse("5d1f6f9e-3b6e-4f0a-9d53-2f5d1c0a7b11") };

    private static readonly LinuxInstallation Linux = new("Debian GNU/Linux", 0, "Corsair MP700", [LinuxRoot],
        30L << 30, 3);

    private static readonly PreflightReport Report = new()
    {
        IsUefi = true,
        SecureBootEnabled = false,
        TpmPresent = true,
        BitLocker = BitLockerState.NotEncrypted,
        Disks = [Disk],
        GpuVendor = "nvidia",
        GpuModel = "NVIDIA GeForce RTX 5070",
        GpuDeviceId = "10de:2c05",
        TotalRamBytes = 32L << 30,
        Displays = [new() { PnpId = "GSM5B09", WidthPx = 3840, HeightPx = 2160, RefreshHz = 144, ScalePercent = 150, IsPrimary = true }],
        Findings = [new(FindingSeverity.Warning, "tpm", "TPM is present", "Nothing to do")],
        LinuxInstallations = [Linux],
        SeedLeftovers = [new(0, "Corsair MP700", new(6, "FAT32", 8L << 30, "OEMDRV", false, false))],
    };

    private static readonly IsoAcquisitionResult Iso = new(@"C:\cache\debian.iso", true, true, 4L << 30,
        new string('a', 64));

    [Fact]
    public async Task The_catalogue_arrives_with_the_directory_its_logos_are_read_from()
    {
        var backend = new Backend();
        await backend.Catalog.LoadAsync(@"C:\Program Files\iGloo\distros");

        backend.Catalog.LoadedDistros.Should().BeEquivalentTo(backend.Fakes.LoadedDistros);
        backend.Catalog.LoadedDistros[0].LogoAbsolutePath.Should().Be(backend.Fakes.LoadedDistros[0].LogoAbsolutePath)
            .And.NotBeNull();
        backend.Compatibility.IsLoaded("debian").Should().BeTrue();
        backend.Compatibility.IsLoaded("ubuntu").Should().BeFalse();
    }

    [Fact]
    public async Task Every_distribution_is_evaluated_in_one_request_and_a_failing_one_fails_alone()
    {
        var backend = new Backend();
        await backend.Catalog.LoadAsync(@"C:\distros");
        var report = await backend.Preflight.InspectAsync();
        var requestsBefore = backend.Transport.Requests.Count;

        backend.Compatibility.Evaluate("debian", report).Should().BeEquivalentTo(
            [new PreflightFinding(FindingSeverity.Blocker, "secure-boot", "Secure Boot must be disabled to install this distribution.")]);
        var failure = Assert.Throws<InvalidOperationException>(() => backend.Compatibility.Evaluate("ubuntu", report));

        failure.Message.Should().Be("The provider is not loaded.");
        backend.Transport.Requests.Skip(requestsBefore).Should().Equal(CommunityCapabilities.ProvidersEvaluate);
    }

    [Fact]
    public async Task The_system_check_arrives_unchanged()
    {
        var backend = new Backend();

        (await backend.Preflight.InspectAsync()).Should().BeEquivalentTo(Report);
    }

    [Fact]
    public async Task Linux_is_removed_only_when_this_backend_reported_it()
    {
        var backend = new Backend();
        var report = await backend.Preflight.InspectAsync();
        var said = new List<string>();

        await backend.Preflight.RemoveLinuxAsync(report.LinuxInstallations, report.SeedLeftovers, true,
            new Sink<string>(said));

        backend.Fakes.Removed.Should().ContainSingle().Which.Should().BeEquivalentTo(
            (Report.LinuxInstallations, Report.SeedLeftovers, true));
        said.Should().Equal("Removing Linux…");

        var invented = Linux with { Partitions = [LinuxRoot with { Index = 3, Label = "Windows" }] };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backend.Preflight.RemoveLinuxAsync([invented], [], false, null));
        backend.Fakes.Removed.Should().HaveCount(1);
    }

    [Fact]
    public async Task Adjacent_free_space_is_reclaimed_on_the_disk_that_was_named()
    {
        var backend = new Backend();

        (await backend.Preflight.ReclaimAdjacentFreeSpaceAsync(2)).Should().Be(5L << 30);
        backend.Fakes.ReclaimedDisk.Should().Be(2u);

        backend.Fakes.Throw = new FreeSpaceNotReclaimedException("Drive C: could not be extended.");
        (await Assert.ThrowsAsync<FreeSpaceNotReclaimedException>(() =>
            backend.Preflight.ReclaimAdjacentFreeSpaceAsync(2))).Message.Should().Be("Drive C: could not be extended.");
    }

    [Fact]
    public void The_profile_is_read_through_the_backend()
    {
        var backend = new Backend();

        backend.Profile.GetSuggestedPackages().Should().BeEquivalentTo(
            [new AppSuggestion("Visual Studio Code", "Visual Studio Code", "com.visualstudio.code", null)]);
        backend.Profile.FindAccountPicture().Should().Be(@"C:\Users\gilles\picture.png");
        backend.Profile.FlatpakForBrowser("Google Chrome").Should().Be("com.google.Chrome");
        backend.Profile.FlatpakForBrowser("Unknown").Should().BeNull();
    }

    [Fact]
    public async Task Staging_receives_the_selection_and_reports_each_file()
    {
        var backend = new Backend();
        var input = new LocalMigrationStagingInput(
            new("debian", [@"C:\Users\gilles\Documents"])
            {
                FolderNames = ["Documents"],
                BrowserRelativePaths = [@"AppData\Local\Microsoft\Edge\User Data"],
                BrowserProfiles = [new() { Name = "Microsoft Edge", Engine = "chromium", IncludesPasswords = true }],
                BrowserFilesFromSnapshot = true,
            },
            new()
            {
                WindowsUsername = "gilles",
                LinuxUsername = "gilles",
                LinuxPassword = "pässwörd \"quoted\"",
                Keymap = "be",
                SelectedFolderNames = ["Documents"],
            },
            Report, Disk, DiskInstallMode.DualBoot, 30)
        { IncludeWifiNetworks = false };
        var seen = new List<FileStagingProgress>();

        var result = await backend.Staging.StageAsync(input, new Sink<FileStagingProgress>(seen));

        result.Should().Be(new FileStagingResult(@"C:\staging\gen-1", 1234, 7));
        backend.Fakes.Staged.Should().BeEquivalentTo(input);
        seen.Should().Equal(new FileStagingProgress(FileStagingPhase.Scanning, 0, 0, "café.txt"),
            new FileStagingProgress(FileStagingPhase.Complete, 1234, 1234, ""));
    }

    [Fact]
    public async Task A_running_browser_stops_staging_with_the_browsers_named()
    {
        var backend = new Backend
        {
            Fakes =
            {
                Throw = new BrowserProfileStagingException("Close the selected browsers and retry staging.", null,
                    BrowserProfileStagingFailure.BrowserRunning) { Browsers = ["Microsoft Edge", "Brave"] },
            },
        };

        var failure = await Assert.ThrowsAsync<BrowserProfileStagingException>(() =>
            backend.Staging.StageAsync(StagingInput(), null));

        failure.Reason.Should().Be(BrowserProfileStagingFailure.BrowserRunning);
        failure.Browsers.Should().Equal("Microsoft Edge", "Brave");
    }

    [Fact]
    public async Task An_incomplete_staging_folder_is_named_with_both_failures()
    {
        var backend = new Backend
        {
            Fakes =
            {
                Throw = new IncompleteFileStagingCleanupException(@"C:\staging\gen-2",
                    new IOException("The disk is full."), new UnauthorizedAccessException("Access is denied.")),
            },
        };

        var failure = await Assert.ThrowsAsync<IncompleteFileStagingCleanupException>(() =>
            backend.Staging.StageAsync(StagingInput(), null));

        failure.StagingDirectory.Should().Be(@"C:\staging\gen-2");
        failure.OriginalError.Should().BeOfType<IOException>().Which.Message.Should().Be("The disk is full.");
        failure.CleanupError.Should().BeOfType<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task The_preparation_receives_its_target_and_reports_each_step()
    {
        var backend = new Backend();
        var seen = new List<DirectInstallProgress>();

        await backend.Installation.PrepareAsync("debian", Disk, 30L << 30, Iso, @"C:\staging\gen-1",
            new Uri("https://example.org/stage2/"), new Sink<DirectInstallProgress>(seen));

        backend.Fakes.Prepared.Should().BeEquivalentTo(("debian", Disk, 30L << 30, Iso, @"C:\staging\gen-1",
            new Uri("https://example.org/stage2/")));
        seen.Should().Equal(new DirectInstallProgress(DirectInstallPhase.ShrinkingPartition, Message: "Checking disk…"),
            new DirectInstallProgress(DirectInstallPhase.CopyingIso, 10, 100, "Copying installer…"),
            new DirectInstallProgress(DirectInstallPhase.CopyingIso, 100, 100, "Copying installer…"));
    }

    [Fact]
    public async Task A_refusal_arrives_with_its_heading_and_its_text()
    {
        var backend = new Backend
        {
            Fakes =
            {
                Throw = new InstallationRefusedException("Multiple EFI system partitions detected on Disk 0",
                    "The Windows EFI partition must be the first one on the drive. Remove conflicting OS partitions and try again."),
            },
        };

        var refusal = await Assert.ThrowsAsync<InstallationRefusedException>(() =>
            backend.Installation.PrepareAsync("debian", Disk, 30L << 30, Iso, @"C:\staging", null, null));

        refusal.Heading.Should().Be("Multiple EFI system partitions detected on Disk 0");
        refusal.Message.Should().Be(
            "The Windows EFI partition must be the first one on the drive. Remove conflicting OS partitions and try again.");
    }

    [Theory]
    [MemberData(nameof(BackendFailures))]
    public async Task A_backend_failure_is_raised_as_the_type_the_wizard_handles(Exception thrown, Type expected)
    {
        var backend = new Backend { Fakes = { Throw = thrown } };

        var raised = await Record.ExceptionAsync(() =>
            backend.Installation.RegisterBootEntryAsync(null));

        raised.Should().BeOfType(expected);
        raised!.Message.Should().Be(thrown.Message);
    }

    public static TheoryData<Exception, Type> BackendFailures() => new()
    {
        { new HostProtectedException("This computer is marked as a protected host. Not started: diskpart."), typeof(HostProtectedException) },
        { new ResourceBusyException(), typeof(ResourceBusyException) },
        { new InvalidOperationException("Direct install could not verify the current disk inventory."), typeof(InvalidOperationException) },
        { new InvalidDataException("The staged migration manifest is invalid."), typeof(InvalidDataException) },
        { new NotSupportedException("The selected provider does not support direct dual-boot installation."), typeof(NotSupportedException) },
        { new UnauthorizedAccessException("Access is denied."), typeof(UnauthorizedAccessException) },
        { new FileNotFoundException("grubx64.efi was not found."), typeof(FileNotFoundException) },
        { new VolumeSnapshotUnavailableException("No snapshot."), typeof(VolumeSnapshotUnavailableException) },
        { new System.Management.ManagementException("Provider failure."), typeof(System.Management.ManagementException) },
        { new OverflowException("The size does not fit."), typeof(OverflowException) },
        // A type this side does not know keeps the nearest one it does.
        { new UnknownIoFailure("The device is not ready."), typeof(IOException) },
        // One with no such ancestor is none of the types a view model names.
        { new UnknownFailure("Something else."), typeof(CommunityRemoteException) },
    };

    [Fact]
    public async Task A_com_failure_is_still_caught_as_one_and_keeps_its_code()
    {
        // The Target Disk page names this type in its catch clause, and a failed storage query raises it.
        var backend = new Backend
        {
            Fakes = { Throw = System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x80041001)) },
        };

        var raised = await Record.ExceptionAsync(() => backend.Installation.RegisterBootEntryAsync(null));

        raised.Should().BeAssignableTo<System.Runtime.InteropServices.COMException>()
            .Which.HResult.Should().Be(unchecked((int)0x80041001));
    }

    [Fact]
    public async Task A_windows_error_keeps_its_code_and_the_backend_stack()
    {
        var backend = new Backend();
        backend.Fakes.ThrowFromBackend = () => throw new Win32Exception(5, "Access is denied.");

        var raised = await Assert.ThrowsAsync<Win32Exception>(() =>
            backend.Installation.RegisterBootEntryAsync(null));

        raised.NativeErrorCode.Should().Be(5);
        raised.ToString().Should().Contain(nameof(FakeBackend) + ".");
    }

    [Fact]
    public async Task Cancelling_the_wizard_request_cancels_the_backend_and_ends_as_a_cancellation()
    {
        var backend = new Backend();
        backend.Fakes.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();

        var preparing = backend.Installation.PrepareAsync("debian", Disk, 30L << 30, Iso, @"C:\staging", null, null,
            cancellation.Token);
        await backend.Fakes.Entered.Task;
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparing);
    }

    [Fact]
    public async Task The_remaining_installation_calls_arrive_with_their_arguments()
    {
        var backend = new Backend();
        var files = new FileStagingRequest("debian", [@"C:\Users\gilles\Documents"]);

        backend.Installation.PreparationAvailability.Value.Should().BeTrue();
        var unavailable = backend.Installation.GetDistroPreparationAvailability("fedora-kde");
        unavailable.Availability.Should().Be(ObservationAvailability.Unsupported);
        unavailable.Code.Should().Be("no-binding");
        (await backend.Installation.MeasureSpaceAsync("debian", Disk, Iso, files)).Should().BeEquivalentTo(
            new DirectInstallSpaceEstimate(300L << 30, 9L << 30, 1L << 30)
            { UnallocatedBytes = 12L << 30, SingleInstallerPartition = true, HonoursLinuxSize = true });
        backend.Fakes.Measured.Should().BeEquivalentTo(("debian", Disk, Iso, files));
        await backend.Installation.WarmSpaceCheckAsync("debian", Iso);
        await backend.Installation.WarmShrinkEstimateAsync(Disk);
        backend.Fakes.Warmed.Should().Equal("image:debian", @"shrink:\\.\PHYSICALDRIVE0");
        var said = new List<DirectInstallProgress>();
        await backend.Installation.RegisterBootEntryAsync(new Sink<DirectInstallProgress>(said));
        said.Should().Equal(new DirectInstallProgress(DirectInstallPhase.RegisteringBootEntry, Message: "Restarting…"));
        (await backend.Installation.CleanUpBootEntriesAsync("p", "b")).Should().Be(BootCleanupOutcome.Removed);
        backend.Fakes.CleanedUp.Should().Be(("p", "b"));
    }

    [Fact]
    public async Task Windows_maintenance_and_the_usb_writer_run_in_the_backend()
    {
        var backend = new Backend();

        (await backend.Maintenance.StartBitLockerDecryptionAsync("C:")).Should().Be(0);
        backend.Maintenance.RestartToInstaller();
        backend.Maintenance.RestartToFirmware();
        backend.Fakes.Maintenance.Should().Equal("bitlocker:C:", "installer", "firmware");

        var drive = new UsbDriveInfo(2, "SanDisk", 32L << 30, @"\\.\PHYSICALDRIVE2", "USB\\VID", 512);
        (await backend.Usb.EnumerateDrivesAsync()).Should().BeEquivalentTo([drive]);
        var written = new List<UsbWriteProgress>();
        var resized = new List<string>();
        var input = new UsbPreparationInput(drive, Iso.LocalPath, @"C:\staging", Disk, DiskInstallMode.DualBoot, 30,
            new string('a', 64)) { DistroId = "fedora-kde", VerifiedIso = Iso };
        await backend.Usb.WriteAsync(input, new Sink<UsbWriteProgress>(written), new Sink<string>(resized));
        backend.Fakes.UsbWritten.Should().BeEquivalentTo(input);
        written.Should().Equal(new UsbWriteProgress(UsbWritePhase.WritingIso, 1, 2, "Writing…"));
        resized.Should().Equal("Shrinking…");
    }

    [Fact]
    public void The_family_is_private_named_and_marks_what_changes_the_computer()
    {
        var handlers = new Backend().Handlers;

        handlers.Select(h => h.Descriptor.Id).Should().OnlyHaveUniqueItems()
            .And.OnlyContain(id => id.StartsWith("community.", StringComparison.Ordinal)).And.HaveCount(22);
        foreach (var destructive in new[]
                 {
                     CommunityCapabilities.LinuxRemove, CommunityCapabilities.InstallPrepare,
                     CommunityCapabilities.InstallRegisterBoot, CommunityCapabilities.UsbWrite,
                 })
            handlers.Single(h => h.Descriptor.Id == destructive).Descriptor.Should().Match<CapabilityDescriptor>(d =>
                d.Kind == CommandKind.Mutation && d.Risk == RiskClass.Destructive &&
                d.Authority == AuthorityRequirement.Administrator);
    }

    [Fact]
    public void The_wizard_registers_no_backend_of_its_own()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        IglooApp.RegisterServices(services);

        string[] platform = ["Igloo.Preflight", "Igloo.Migration", "Igloo.Iso", "Igloo.UsbWriter",
            "Igloo.Core.Runtime", "Igloo.Core.Runtime.Execution"];
        services.Where(d => platform.Contains((d.ImplementationType ?? d.ServiceType).Assembly.GetName().Name))
            .Should().BeEmpty();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IInstallationPreparation>().Should().BeOfType<CliInstallationPreparation>();
        provider.GetRequiredService<IPreflightWorkflow>().Should().BeOfType<CliPreflightWorkflow>();
        provider.GetRequiredService<IMigrationStagingWorkflow>().Should().BeOfType<CliMigrationStagingWorkflow>();
        provider.GetRequiredService<IProviderCatalog>().Should().BeOfType<CliProviderCatalog>();
        provider.GetRequiredService<IProviderCompatibility>().Should().BeOfType<CliProviderCompatibility>();
        provider.GetRequiredService<IUserProfileInspection>().Should().BeOfType<CliUserProfileInspection>();
        provider.GetRequiredService<IWindowsMaintenance>().Should().BeOfType<CliWindowsMaintenance>();
        provider.GetRequiredService<IUsbPreparation>().Should().BeOfType<CliUsbPreparation>();
        provider.GetRequiredService<IIsoWorkflow>().Should().BeOfType<CliIsoWorkflow>();
    }

    private static LocalMigrationStagingInput StagingInput() => new(new("debian", []),
        new() { WindowsUsername = "gilles", LinuxUsername = "gilles" }, Report, Disk, DiskInstallMode.DualBoot, 30);

    private sealed class UnknownIoFailure : IOException
    {
        public UnknownIoFailure() { }
        public UnknownIoFailure(string message) : base(message) { }
        public UnknownIoFailure(string message, Exception innerException) : base(message, innerException) { }
    }

    private sealed class UnknownFailure : Exception
    {
        public UnknownFailure() { }
        public UnknownFailure(string message) : base(message) { }
        public UnknownFailure(string message, Exception innerException) : base(message, innerException) { }
    }

    private sealed class Sink<T>(List<T> seen) : IProgress<T>
    {
        public void Report(T value)
        {
            lock (seen) seen.Add(value);
        }
    }

    // The proxies over a transport that hands each request to the real handlers.
    private sealed class Backend
    {
        internal Backend()
        {
            Handlers = CommunityGateway.CreateHandlers(Fakes, Fakes, Fakes, Fakes, Fakes, Fakes, Fakes, Fakes);
            Transport = new Loopback(Handlers);
            var client = new CommunityBackendClient(Transport);
            Catalog = new CliProviderCatalog(client);
            Compatibility = new CliProviderCompatibility(client, Catalog);
            Preflight = new CliPreflightWorkflow(client);
            Profile = new CliUserProfileInspection(client);
            Staging = new CliMigrationStagingWorkflow(client);
            Installation = new CliInstallationPreparation(client);
            Maintenance = new CliWindowsMaintenance(client);
            Usb = new CliUsbPreparation(client);
        }

        internal FakeBackend Fakes { get; init; } = new();
        internal IReadOnlyList<ICommandHandler> Handlers { get; }
        internal Loopback Transport { get; }
        internal CliProviderCatalog Catalog { get; }
        internal CliProviderCompatibility Compatibility { get; }
        internal CliPreflightWorkflow Preflight { get; }
        internal CliUserProfileInspection Profile { get; }
        internal CliMigrationStagingWorkflow Staging { get; }
        internal CliInstallationPreparation Installation { get; }
        internal CliWindowsMaintenance Maintenance { get; }
        internal CliUsbPreparation Usb { get; }
    }

    // What the dispatcher and the pipe do to a request, without a process: everything crosses as text.
    private sealed class Loopback(IReadOnlyList<ICommandHandler> handlers) : ICommunityTransport
    {
        internal List<string> Requests { get; } = [];

        public async Task<CommandResult> ExecuteAsync(CommandRequest request, IProgress<CommandProgress>? progress,
            CancellationToken cancellationToken)
        {
            var wire = Through(request);
            lock (Requests) Requests.Add(wire.CapabilityId);
            var handler = handlers.Single(h => h.Descriptor.Id == wire.CapabilityId);
            CommandResult result;
            try
            {
                var data = await handler.ExecuteAsync(wire, progress is null ? null : new Frames(wire, progress),
                    cancellationToken);
                result = new(CommandProtocol.Version, wire.CapabilityId, wire.CapabilityVersion, wire.RequestId,
                    wire.CorrelationId, null, true,
                    JsonSerializer.SerializeToElement(data, CommandProtocol.JsonOptions), null, [], []);
            }
            catch (OperationCanceledException)
            {
                result = new(CommandProtocol.Version, wire.CapabilityId, wire.CapabilityVersion, wire.RequestId,
                    wire.CorrelationId, null, false, null,
                    new(CommandErrorCode.Cancelled, "Operation cancelled."), [], []);
            }
            return Through(result);
        }

        private static T Through<T>(T value) => JsonSerializer.Deserialize<T>(
            JsonSerializer.Serialize(value, CommandProtocol.JsonOptions), CommandProtocol.JsonOptions)!;

        private sealed class Frames(CommandRequest request, IProgress<CommandProgress> progress)
            : IProgress<CommandProgress>
        {
            public void Report(CommandProgress value) => progress.Report(Through(new CommandStreamEvent("progress",
                CommandProtocol.Version, request.RequestId, request.CorrelationId, Progress: value)).Progress!);
        }
    }

    private sealed class FakeBackend : IProviderCatalog, IProviderCompatibility, IPreflightWorkflow,
        IUserProfileInspection, IMigrationStagingWorkflow, IInstallationPreparation, IWindowsMaintenance,
        IUsbPreparation
    {
        internal Exception? Throw { get; set; }
        internal Action? ThrowFromBackend { get; set; }
        internal TaskCompletionSource? Hold { get; set; }
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<(IReadOnlyList<LinuxInstallation>, IReadOnlyList<SeedLeftover>, bool)> Removed { get; } = [];
        internal uint? ReclaimedDisk { get; private set; }
        internal LocalMigrationStagingInput? Staged { get; private set; }
        internal (string, DiskInfo, long, IsoAcquisitionResult, string, Uri?)? Prepared { get; private set; }
        internal (string, DiskInfo, IsoAcquisitionResult, FileStagingRequest)? Measured { get; private set; }
        internal List<string> Warmed { get; } = [];
        internal (string, string)? CleanedUp { get; private set; }
        internal List<string> Maintenance { get; } = [];
        internal UsbPreparationInput? UsbWritten { get; private set; }

        public IReadOnlyList<DistroManifest> LoadedDistros { get; } =
        [
            new()
            {
                Id = "debian", DisplayName = "Debian", Description = "Stable.", Logo = "logo.svg",
                SupportedInstallModes = ["dual-boot"], Tags = ["stable"],
                Iso = new() { DownloadUrl = new("https://cdimage.debian.org/debian.iso"), Sha256 = "" },
                MinimumRequirements = new() { MinDiskBytes = 20L << 30, RequiresUefi = true },
                SourceDirectory = @"C:\Program Files\iGloo\distros\debian",
            },
            new()
            {
                Id = "ubuntu", DisplayName = "Ubuntu", Description = "Parked.", Status = "planned",
                Iso = new() { DownloadUrl = new("https://releases.ubuntu.com/ubuntu.iso"), Sha256 = new string('b', 64) },
            },
        ];

        public bool IsLoaded(string distroId) => distroId == "debian";

        public IReadOnlyList<PreflightFinding> Evaluate(string distroId, PreflightReport report) =>
            distroId == "debian"
                ? [new(FindingSeverity.Blocker, "secure-boot", "Secure Boot must be disabled to install this distribution.")]
                : throw new InvalidOperationException("The provider is not loaded.");

        public Task<ProviderInspection?> InspectAsync(string distroId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ProviderInspection?>(new(distroId, 20L << 30, "hash"));

        public Task<PreflightReport> InspectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Report);

        public Task<long> ReclaimAdjacentFreeSpaceAsync(uint diskNumber, CancellationToken cancellationToken = default)
        {
            Fail();
            ReclaimedDisk = diskNumber;
            return Task.FromResult(5L << 30);
        }

        public Task RemoveLinuxAsync(IReadOnlyList<LinuxInstallation> installations,
            IReadOnlyList<SeedLeftover> leftovers, bool removingAllLinux, IProgress<string>? progress,
            CancellationToken cancellationToken = default)
        {
            Removed.Add((installations, leftovers, removingAllLinux));
            progress?.Report("Removing Linux…");
            return Task.CompletedTask;
        }

        public IReadOnlyList<AppSuggestion> GetSuggestedPackages() =>
            [new("Visual Studio Code", "Visual Studio Code", "com.visualstudio.code", null)];

        public string? FindAccountPicture() => @"C:\Users\gilles\picture.png";

        public string? FlatpakForBrowser(string browserName) =>
            browserName == "Google Chrome" ? "com.google.Chrome" : null;

        public Task<FileStagingResult> StageAsync(LocalMigrationStagingInput input,
            IProgress<FileStagingProgress>? progress, CancellationToken cancellationToken = default)
        {
            Fail();
            Staged = input;
            progress?.Report(new(FileStagingPhase.Scanning, 0, 0, "café.txt"));
            progress?.Report(new(FileStagingPhase.Complete, 1234, 1234, ""));
            return Task.FromResult(new FileStagingResult(@"C:\staging\gen-1", 1234, 7));
        }

        public Observation<bool> PreparationAvailability => Observations.Available(true);

        public Observation<bool> GetDistroPreparationAvailability(string distroId) =>
            Observations.Failure<bool>(ObservationAvailability.Unsupported, "no-binding");

        public Task<DirectInstallSpaceEstimate> MeasureSpaceAsync(string distroId, DiskInfo targetDisk,
            IsoAcquisitionResult verifiedIso, FileStagingRequest selectedFiles,
            CancellationToken cancellationToken = default)
        {
            Measured = (distroId, targetDisk, verifiedIso, selectedFiles);
            return Task.FromResult(new DirectInstallSpaceEstimate(300L << 30, 9L << 30, 1L << 30)
            { UnallocatedBytes = 12L << 30, SingleInstallerPartition = true, HonoursLinuxSize = true });
        }

        public Task WarmSpaceCheckAsync(string distroId, IsoAcquisitionResult verifiedIso,
            CancellationToken cancellationToken = default)
        {
            Warmed.Add("image:" + distroId);
            return Task.CompletedTask;
        }

        public Task WarmShrinkEstimateAsync(DiskInfo disk, CancellationToken cancellationToken = default)
        {
            Warmed.Add("shrink:" + disk.DeviceId);
            return Task.CompletedTask;
        }

        public async Task PrepareAsync(string distroId, DiskInfo targetDisk, long linuxSizeBytes,
            IsoAcquisitionResult verifiedIso, string stagingDirectory, Uri? stage2Url,
            IProgress<DirectInstallProgress>? progress, CancellationToken cancellationToken = default)
        {
            Fail();
            if (Hold is { } hold)
            {
                Entered.TrySetResult();
                await hold.Task.WaitAsync(cancellationToken);
            }
            Prepared = (distroId, targetDisk, linuxSizeBytes, verifiedIso, stagingDirectory, stage2Url);
            progress?.Report(new(DirectInstallPhase.ShrinkingPartition, Message: "Checking disk…"));
            progress?.Report(new(DirectInstallPhase.CopyingIso, 10, 100, "Copying installer…"));
            // Inside the throttle window and not a change of step: the backend holds this one back.
            progress?.Report(new(DirectInstallPhase.CopyingIso, 20, 100, "Copying installer…"));
            progress?.Report(new(DirectInstallPhase.CopyingIso, 100, 100, "Copying installer…"));
        }

        public Task RegisterBootEntryAsync(IProgress<DirectInstallProgress>? progress,
            CancellationToken cancellationToken = default)
        {
            ThrowFromBackend?.Invoke();
            Fail();
            progress?.Report(new(DirectInstallPhase.RegisteringBootEntry, Message: "Restarting…"));
            return Task.CompletedTask;
        }

        public Task<BootCleanupOutcome> CleanUpBootEntriesAsync(string installerPartitionGuid, string bcdEntry,
            CancellationToken cancellationToken = default)
        {
            CleanedUp = (installerPartitionGuid, bcdEntry);
            return Task.FromResult(BootCleanupOutcome.Removed);
        }

        public Task<int> StartBitLockerDecryptionAsync(string systemDrive, CancellationToken cancellationToken = default)
        {
            Maintenance.Add("bitlocker:" + systemDrive);
            return Task.FromResult(0);
        }

        public void RestartToFirmware() => Maintenance.Add("firmware");

        public void RestartToInstaller() => Maintenance.Add("installer");

        public Task<IReadOnlyList<UsbDriveInfo>> EnumerateDrivesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UsbDriveInfo>>(
                [new(2, "SanDisk", 32L << 30, @"\\.\PHYSICALDRIVE2", "USB\\VID", 512)]);

        public Task WriteAsync(UsbPreparationInput input, IProgress<UsbWriteProgress>? progress,
            IProgress<string>? resizeProgress, CancellationToken cancellationToken = default)
        {
            UsbWritten = input;
            progress?.Report(new(UsbWritePhase.WritingIso, 1, 2, "Writing…"));
            resizeProgress?.Report("Shrinking…");
            return Task.CompletedTask;
        }

        private void Fail()
        {
            if (Throw is { } failure) throw failure;
        }
    }
}
