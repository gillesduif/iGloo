using System.Collections.Concurrent;
using System.ComponentModel;
using System.Management;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using Igloo.Command.Contracts;
using Igloo.Core.Abstractions;
using Igloo.Core.Models;
using Igloo.Core.Runtime;
using Igloo.Core.Safety;
using Igloo.Core.Services;

namespace Igloo.Core.Host;

/// <summary>The private capability family the Community wizard reaches its backend through. Not part of the public CLI surface.</summary>
public static class CommunityCapabilities
{
    /// <summary>The session argument that makes the CLI host this family.</summary>
    public const string SessionProfile = "community";

    public const string Catalog = "community.catalog.read";
    public const string ProvidersEvaluate = "community.providers.evaluate";
    public const string ProviderInspect = "community.provider.inspect";
    public const string SystemInspect = "community.system.inspect";
    public const string SystemReclaim = "community.system.reclaim";
    public const string LinuxRemove = "community.linux.remove";
    public const string ProfilePackages = "community.profile.packages";
    public const string ProfilePicture = "community.profile.picture";
    public const string ProfileFlatpak = "community.profile.flatpak";
    public const string StagingRun = "community.staging.run";
    public const string InstallAvailability = "community.install.availability";
    public const string InstallWarmImage = "community.install.warm.image";
    public const string InstallWarmShrink = "community.install.warm.shrink";
    public const string InstallMeasure = "community.install.measure";
    public const string InstallPrepare = "community.install.prepare";
    public const string InstallRegisterBoot = "community.install.boot.register";
    public const string BootCleanup = "community.install.boot.cleanup";
    public const string BitLockerOff = "community.windows.bitlocker.off";
    public const string RestartFirmware = "community.windows.restart.firmware";
    public const string RestartInstaller = "community.windows.restart.installer";
    public const string UsbDrives = "community.usb.drives";
    public const string UsbWrite = "community.usb.write";
}

public sealed record CommunityNoInput;
public sealed record CommunityCatalog(IReadOnlyList<CommunityCatalogEntry> Distros);
/// <param name="SourceDirectory">The manifest does not serialise its own directory; both processes read the same one.</param>
public sealed record CommunityCatalogEntry(DistroManifest Manifest, string? SourceDirectory, bool Loaded);
public sealed record CommunityReportInput(PreflightReport Report);
public sealed record CommunityEvaluation(IReadOnlyList<CommunityEvaluationEntry> Distros);
public sealed record CommunityEvaluationEntry(string DistroId, IReadOnlyList<PreflightFinding>? Findings,
    CommunityFailure? Failure);
public sealed record CommunityDistroInput(string? DistroId);
public sealed record CommunityProviderInspection(ProviderInspection? Inspection);
public sealed record CommunityDiskNumberInput(uint DiskNumber);
public sealed record CommunityBytes(long Bytes);
public sealed record CommunityLinuxRemoveInput(IReadOnlyList<LinuxInstallation> Installations,
    IReadOnlyList<SeedLeftover> Leftovers, bool RemovingAllLinux);
public sealed record CommunityPackages(IReadOnlyList<AppSuggestion> Suggestions);
public sealed record CommunityText(string? Value);
public sealed record CommunityNameInput(string Name);
/// <summary>An observation as its three facts; the type itself hides a value that was not observed.</summary>
public sealed record CommunityAvailability(ObservationAvailability Availability, string? Code, bool Value);
public sealed record CommunityWarmImageInput(string DistroId, IsoAcquisitionResult VerifiedIso);
public sealed record CommunityDiskInput(DiskInfo Disk);
public sealed record CommunityMeasureInput(string DistroId, DiskInfo TargetDisk,
    IsoAcquisitionResult VerifiedIso, FileStagingRequest SelectedFiles);
public sealed record CommunityPrepareInput(string DistroId, DiskInfo TargetDisk, long LinuxSizeBytes,
    IsoAcquisitionResult VerifiedIso, string StagingDirectory, Uri? Stage2Url);
public sealed record CommunityBootCleanupInput(string InstallerPartitionGuid, string BcdEntry);
public sealed record CommunityBootCleanupResult(BootCleanupOutcome Outcome);
public sealed record CommunityDriveInput(string SystemDrive);
public sealed record CommunityExitCode(int ExitCode);
public sealed record CommunityUsbDrives(IReadOnlyList<UsbDriveInfo> Drives);
public sealed record CommunityUsbWriteInput(UsbPreparationInput Input, bool ReportResize);
/// <summary>One of the two progress channels of the USB write.</summary>
public sealed record CommunityUsbProgress(UsbWriteProgress? Write, string? Resize);
public sealed record CommunityDone;

/// <summary>What a Community capability returns: its value, or the failure the backend raised.</summary>
public sealed record CommunityOutcome(JsonElement? Value, CommunityFailure? Failure);

/// <summary>The JSON form of everything a Community capability carries.</summary>
public static class CommunityPayload
{
    // A progress frame carries the typed progress in its phase text, so the public frame keeps its shape.
    private const string ProgressPrefix = "community:";

    public static JsonSerializerOptions Json { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        // Nulls are written, so a required member that happens to be null still reads back.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    public static string EncodeProgress<T>(T value) =>
        ProgressPrefix + JsonSerializer.Serialize(value, Json);

    public static bool TryDecodeProgress<T>(string? phase, out T? value)
    {
        value = default;
        if (phase is null || !phase.StartsWith(ProgressPrefix, StringComparison.Ordinal))
            return false;
        try
        {
            value = JsonSerializer.Deserialize<T>(phase.AsSpan(ProgressPrefix.Length), Json);
            return value is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static CommunityAvailability From(Observation<bool> observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        return new(observation.Availability, observation.Code,
            observation.Availability == ObservationAvailability.Available && observation.Value);
    }

    public static Observation<bool> ToObservation(CommunityAvailability availability)
    {
        ArgumentNullException.ThrowIfNull(availability);
        return availability.Availability == ObservationAvailability.Available
            ? Observations.Available(availability.Value)
            : Observations.Failure<bool>(availability.Availability, availability.Code ?? "Unavailable");
    }
}

/// <summary>A backend failure in a form that crosses the process boundary and is raised again as the same type.</summary>
public sealed record CommunityFailure(IReadOnlyList<string> Types, string Message, int HResult,
    string? StackTrace, IReadOnlyList<CommunityFailure> Inner)
{
    private const int MaxDepth = 8;
    private const int MaxInner = 8;

    public string? Heading { get; init; }
    public int? NativeErrorCode { get; init; }
    public string? StagingDirectory { get; init; }
    public BrowserProfileStagingFailure? BrowserReason { get; init; }
    public IReadOnlyList<string>? Browsers { get; init; }
    public IsoAcquisitionFailureKind? IsoKind { get; init; }

    public static CommunityFailure From(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return From(error, 0);
    }

    private static CommunityFailure From(Exception error, int depth)
    {
        var types = new List<string>();
        for (var type = error.GetType(); type is not null && type != typeof(object); type = type.BaseType)
            types.Add(type.FullName ?? type.Name);
        IEnumerable<Exception> inner = depth >= MaxDepth ? []
            : error is AggregateException aggregate ? aggregate.InnerExceptions
            : error.InnerException is { } single ? [single] : [];
        var browser = error as BrowserProfileStagingException;
        return new(types, error.Message, error.HResult, error.StackTrace,
            inner.Take(MaxInner).Select(e => From(e, depth + 1)).ToArray())
        {
            Heading = (error as InstallationRefusedException)?.Heading,
            NativeErrorCode = (error as Win32Exception)?.NativeErrorCode,
            StagingDirectory = (error as IncompleteFileStagingCleanupException)?.StagingDirectory,
            BrowserReason = browser?.Reason,
            Browsers = browser?.Browsers,
            IsoKind = (error as IsoAcquisitionFailureException)?.Kind,
        };
    }

    /// <summary>The nearest type this side can construct, so every catch clause behaves as it did in one process.</summary>
    public Exception ToException()
    {
        var inner = Inner.Count == 0 ? null : Inner[0].ToException();
        Exception? created = null;
        foreach (var type in Types)
        {
            created = Create(type, inner);
            if (created is not null) break;
        }
        created ??= new CommunityRemoteException(Message, inner) { RemoteType = Types.Count > 0 ? Types[0] : null };
        if (HResult != 0) created.HResult = HResult;
        if (!string.IsNullOrEmpty(StackTrace))
            ExceptionDispatchInfo.SetRemoteStackTrace(created, StackTrace);
        return created;
    }

    private Exception? Create(string type, Exception? inner) => type switch
    {
        "Igloo.Core.Abstractions.InstallationRefusedException" => Heading is { } heading
            ? new InstallationRefusedException(heading, Message, inner)
            : With(m => new InstallationRefusedException(m), (m, i) => new InstallationRefusedException(m, i), inner),
        "Igloo.Core.Abstractions.IncompleteFileStagingCleanupException"
            when StagingDirectory is { Length: > 0 } directory && Inner is [{ Inner: [var original, var cleanup] }] =>
            new IncompleteFileStagingCleanupException(directory, original.ToException(), cleanup.ToException()),
        "Igloo.Core.Abstractions.BrowserProfileStagingException" =>
            new BrowserProfileStagingException(Message, inner, BrowserReason ?? default) { Browsers = Browsers ?? [] },
        "Igloo.Core.Abstractions.FreeSpaceNotReclaimedException" =>
            With(m => new FreeSpaceNotReclaimedException(m), (m, i) => new FreeSpaceNotReclaimedException(m, i), inner),
        "Igloo.Core.Abstractions.IsoAcquisitionFailureException" =>
            new IsoAcquisitionFailureException(IsoKind ?? IsoAcquisitionFailureKind.SourceMetadataUnavailable, Message, inner),
        "Igloo.Core.Abstractions.VolumeSnapshotUnavailableException" =>
            With(m => new VolumeSnapshotUnavailableException(m), (m, i) => new VolumeSnapshotUnavailableException(m, i), inner),
        "Igloo.Core.Safety.HostProtectedException" =>
            With(m => new HostProtectedException(m), (m, i) => new HostProtectedException(m, i), inner),
        "Igloo.Core.Runtime.ResourceBusyException" =>
            With(m => new ResourceBusyException(m), (m, i) => new ResourceBusyException(m, i), inner),
        "System.ComponentModel.Win32Exception" => NativeErrorCode is { } code
            ? new Win32Exception(code, Message)
            : With(m => new Win32Exception(m), (m, i) => new Win32Exception(m, i), inner),
        "System.Management.ManagementException" =>
            With(m => new ManagementException(m), (m, i) => new ManagementException(m, i), inner),
        "System.Runtime.InteropServices.COMException" => new CommunityRemoteComException(Message, HResult),
        "System.IO.FileNotFoundException" => new FileNotFoundException(Message, inner),
        "System.IO.DirectoryNotFoundException" => new DirectoryNotFoundException(Message, inner),
        "System.IO.DriveNotFoundException" => new DriveNotFoundException(Message, inner),
        "System.IO.PathTooLongException" => new PathTooLongException(Message, inner),
        "System.IO.EndOfStreamException" => new EndOfStreamException(Message, inner),
        "System.IO.InvalidDataException" => new InvalidDataException(Message, inner),
        "System.IO.IOException" => new IOException(Message, inner),
        "System.UnauthorizedAccessException" => new UnauthorizedAccessException(Message, inner),
        "System.Security.SecurityException" => new SecurityException(Message, inner),
        "System.ObjectDisposedException" => new ObjectDisposedException(Message, inner),
        "System.PlatformNotSupportedException" => new PlatformNotSupportedException(Message, inner),
        "System.NotSupportedException" => new NotSupportedException(Message, inner),
        "System.NotImplementedException" => new NotImplementedException(Message, inner),
        "System.InvalidOperationException" => new InvalidOperationException(Message, inner),
        "System.ArgumentNullException" => new ArgumentNullException(Message, inner),
        "System.ArgumentOutOfRangeException" => new ArgumentOutOfRangeException(Message, inner),
        "System.ArgumentException" => new ArgumentException(Message, inner),
        "System.FormatException" => new FormatException(Message, inner),
        "System.OverflowException" => new OverflowException(Message, inner),
        "System.ArithmeticException" => new ArithmeticException(Message, inner),
        "System.InvalidCastException" => new InvalidCastException(Message, inner),
        "System.TimeoutException" => new TimeoutException(Message, inner),
        "System.Threading.Tasks.TaskCanceledException" => new TaskCanceledException(Message, inner),
        "System.OperationCanceledException" => new OperationCanceledException(Message, inner),
        "System.Collections.Generic.KeyNotFoundException" => new KeyNotFoundException(Message, inner),
        "System.Text.Json.JsonException" => new JsonException(Message, inner),
        "System.Net.Http.HttpRequestException" => new HttpRequestException(Message, inner),
        // Its message already lists the inner ones; naming it again would list them twice.
        "System.AggregateException" => new AggregateException(Inner.Select(i => i.ToException())),
        _ => null,
    };

    private Exception With(Func<string, Exception> plain, Func<string, Exception, Exception> withInner,
        Exception? inner) => inner is null ? plain(Message) : withInner(Message, inner);
}

/// <summary>A COM failure the backend raised; the runtime reserves the base type for its own use, callers catch it by that base.</summary>
public sealed class CommunityRemoteComException : COMException
{
    public CommunityRemoteComException() { }
    public CommunityRemoteComException(string message) : base(message) { }
    public CommunityRemoteComException(string message, Exception innerException) : base(message, innerException) { }
    public CommunityRemoteComException(string message, int errorCode) : base(message, errorCode) { }
}

/// <summary>A backend failure of a type this side cannot construct; it is none of the types a caller handles by name.</summary>
public sealed class CommunityRemoteException : Exception
{
    public CommunityRemoteException() { }
    public CommunityRemoteException(string message) : base(message) { }
    public CommunityRemoteException(string message, Exception? innerException) : base(message, innerException) { }

    /// <summary>The full name of the type the backend raised.</summary>
    public string? RemoteType { get; init; }
}
