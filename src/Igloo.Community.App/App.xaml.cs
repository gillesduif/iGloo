using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Igloo.Community.App.ViewModels;
using Igloo.Cli.Client;
using Igloo.Core.Abstractions;
using Igloo.Core.Host;
using Igloo.Core.Runtime;
using Igloo.Core.Safety;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace Igloo.Community.App;

public partial class IglooApp : Application
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnStartup(e);

        _host = BuildHost();

        // Log unhandled exceptions so any crash leaves a diagnosable record  but
        // do NOT swallow them, and do NOT force software rendering. An earlier
        // attempt to "survive" WPF render faults that way masked nothing and made
        // the whole UI run on the CPU (slideshow-slow on real GPUs). Reverted:
        // fail loudly, keep hardware acceleration, fix the actual root cause.
        DispatcherUnhandledException += (_, args) =>
            Log.Fatal(args.Exception, "Unhandled dispatcher exception");

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log.Fatal(args.ExceptionObject as Exception,
                "Unhandled AppDomain exception (terminating: {IsTerminating})", args.IsTerminating);
            Log.CloseAndFlush();
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };

        await _host.StartAsync();
        Log.Information("Igloo starting up");

        if (e.Args is [BootCleanup.Argument, var installerPartition, var bcdEntry])
        {
            await CleanUpBootEntriesAsync(_host, installerPartition, bcdEntry);
            Shutdown();
            return;
        }

        var distrosDir = FindDistrosDirectory();

        await _host.Services.GetRequiredService<IBackendCatalog>().LoadAsync(distrosDir);

        _host.Services.GetRequiredService<MainWindow>().Show();
    }

    // Started by the task the wizard scheduled at Restart; no window is shown.
    private static async Task CleanUpBootEntriesAsync(IHost host, string installerPartition, string bcdEntry)
    {
        try
        {
            var outcome = await host.Services.GetRequiredService<IInstallationPreparation>()
                .CleanUpBootEntriesAsync(installerPartition, bcdEntry);
            Log.Information("Boot entry cleanup ended: {Outcome}", outcome);
        }
        catch (Exception ex) when (ex is HostProtectedException or ResourceBusyException
                                       or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Boot entry cleanup did not run");
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            // Asynchronously: closing the CLI session waits for its process.
            if (_host is IAsyncDisposable asyncHost)
                await asyncHost.DisposeAsync();
            else
                _host.Dispose();
        }
        Log.CloseAndFlush();
        base.OnExit(e);
    }

    private static IHost BuildHost() =>
        Host.CreateDefaultBuilder()
            .UseSerilog((_, cfg) => cfg
                .MinimumLevel.Debug()
                .WriteTo.File(
                    path: Path.Join(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Igloo", "logs", "igloo-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    formatProvider: CultureInfo.InvariantCulture,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"))
            .ConfigureServices(RegisterServices)
            .Build();

    [SupportedOSPlatform("windows")]
    internal static void RegisterServices(IServiceCollection services)
    {
        // The wizard hosts no backend: each of these sends its calls to the packaged CLI's session.
        services.AddSingleton(_ => new CliSessionTransport(AppContext.BaseDirectory));
        services.AddSingleton<ICommunityTransport>(sp => sp.GetRequiredService<CliSessionTransport>());
        services.AddSingleton<CommunityBackendClient>();
        services.AddSingleton<CliProviderCatalog>();
        services.AddSingleton<IBackendCatalog>(sp => sp.GetRequiredService<CliProviderCatalog>());
        services.AddSingleton<IProviderCatalog>(sp => sp.GetRequiredService<CliProviderCatalog>());
        services.AddSingleton<IProviderCompatibility, CliProviderCompatibility>();
        services.AddSingleton<IPreflightWorkflow, CliPreflightWorkflow>();
        services.AddSingleton<IUserProfileInspection, CliUserProfileInspection>();
        services.AddSingleton<IMigrationStagingWorkflow, CliMigrationStagingWorkflow>();
        services.AddSingleton<IInstallationPreparation, CliInstallationPreparation>();
        services.AddSingleton<IWindowsMaintenance, CliWindowsMaintenance>();
        services.AddSingleton<IUsbPreparation, CliUsbPreparation>();
        // Created on first use and off the UI thread: the client hashes its whole package.
        services.AddSingleton(_ => new Lazy<CliCommandClient>(() => CliCommandClient.ForApplication(
            AppContext.BaseDirectory, TimeSpan.FromHours(3))));
        services.AddSingleton<IIsoWorkflow>(sp => new CliIsoWorkflow(
            sp.GetRequiredService<Lazy<CliCommandClient>>()));

        // ViewModels - singletons so wizard state is preserved when navigating back
        services.AddSingleton<WelcomeViewModel>();
        services.AddSingleton<PreflightViewModel>();
        services.AddSingleton<DistroSelectionViewModel>();
        services.AddSingleton<IsoAcquisitionViewModel>();
        services.AddSingleton<MigrationSetupViewModel>();
        services.AddSingleton<DiskSelectionViewModel>();
        services.AddSingleton<DirectInstallViewModel>();
        services.AddSingleton<FileStagingViewModel>();
        services.AddSingleton<UsbWriterViewModel>();
        services.AddSingleton<MainWindowViewModel>();

        // Views
        services.AddSingleton<MainWindow>();
    }

    private static string FindDistrosDirectory()
    {
        var adjacent = Path.Join(AppContext.BaseDirectory, "distros");
        var directory = new DirectoryInfo(adjacent);
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The adjacent iGloo provider package is unavailable.");
        Log.Information("Distros directory: {Dir} (adjacent to exe)", directory.FullName);
        return directory.FullName;
    }
}
