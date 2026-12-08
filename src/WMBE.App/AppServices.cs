using System.Collections.ObjectModel;
using Wmbe.App.Services;
using Wmbe.Core.Devices;
using Wmbe.Core.Engines;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;
using Wmbe.Data;

namespace Wmbe.App;

/// <summary>
/// Composition root. Constructs the logging, process/PowerShell infrastructure, all Core engines,
/// the SQLite database and configuration, and exposes them to the view-models. Kept deliberately
/// simple (manual wiring) so the dependency graph is obvious and the app pulls in no DI framework.
/// </summary>
public sealed class AppServices
{
    public IActivityLog Log { get; }
    public ProcessRunner ProcessRunner { get; }
    public PowerShellRunner PowerShell { get; }

    public EnvironmentProbe EnvironmentProbe { get; }
    public ImageEngine ImageEngine { get; }
    public ComponentEngine ComponentEngine { get; }
    public ServiceEngine ServiceEngine { get; }
    public ProcessEngine ProcessEngine { get; }
    public DriverEngine DriverEngine { get; }
    public RegistryEngine RegistryEngine { get; }
    public OptimizationEngine OptimizationEngine { get; }
    public DriverRepositoryEngine DriverRepository { get; }
    public DeploymentLogAnalyzer DeploymentLog { get; }
    public DeviceDetectionEngine DeviceDetection { get; }
    public PeAnalyzer PeAnalyzer { get; }
    public DeploymentEngine Deployment { get; }
    public LumiaDeploymentEngine LumiaDeployment { get; }
    public StorageEngine StorageEngine { get; }
    public WorkspaceManager Workspace { get; }
    public DriveWatcher DriveWatcher { get; }
    public BuildEngine BuildEngine { get; }

    // Stage C/D device-write engines (Modules 2/3/5/6). Live device paths run over an IUsbDevice
    // transport and are verified on hardware; the pure assessment/validation paths are what the UI
    // exercises without a connected phone.
    public PartitionRestoreEngine PartitionRestore { get; }
    public PartitionDumpEngine PartitionDump { get; }
    public BootloaderUnlockEngine BootloaderUnlock { get; }
    public EdlRecoveryEngine EdlRecovery { get; }
    /// <summary>Brick recovery that drives WDRT's thor2.exe (Recovery Center).</summary>
    public BrickRecoveryEngine BrickRecovery { get; }
    /// <summary>Flash-mode info, product read, interrupt boot and continue-to-Windows (read-only + mode switches).</summary>
    public LumiaUefiEngine LumiaUefi { get; }

    /// <summary>Native signed-FFU flash over the flash-mode USB interface (no thor2). Not hardware-tested.</summary>
    public FfuFlashEngine FfuFlash { get; }

    /// <summary>
    /// Opens the live Lumia flash-mode interface for a <b>write</b> session (native FFU flash). Returns the
    /// protocol bound to an opened USB device the caller must dispose, or an error. Uses the same interface
    /// GUID as the read-only <see cref="LumiaUefi"/> path; callers suspend <see cref="LumiaUefi"/> first so
    /// the read-only poller doesn't contend for the handle.
    /// </summary>
    public (LumiaFlashProtocol? Protocol, IUsbDevice? Device, string Error) OpenFlashProtocol()
        => WinUsbDevice.TryOpen(LumiaUefiProtocol.InterfaceGuid, null, out var dev, out var err)
            ? (new LumiaFlashProtocol(dev!, Log), dev, "")
            : (null, null, err);

    /// <summary>Downloads the Lumia WOA packages (drivers, UEFI, BootShim) from GitHub/Azure DevOps.</summary>
    public WoaDownloadEngine WoaDownload { get; }

    /// <summary>App-wide connected-phone detection (re-scans on every USB change).</summary>
    public PhoneMonitor Phone { get; }

    public WmbeDatabase Database { get; }
    public AppConfig Config { get; }

    /// <summary>Set by the main view-model so any page can request navigation (e.g. Dashboard → Workspace).</summary>
    public Action<Type>? NavigateTo { get; set; }

    /// <summary>Navigate by a page's stable NavKey (used by landing cards and module-hub quick links).</summary>
    public Action<string>? NavigateToKey { get; set; }

    /// <summary>
    /// Optimizations the user has queued (from the Optimization page) to apply in the next build.
    /// Shared live between the Optimization and Image Builder pages. Items are the exact per-item
    /// selections the user ticked — the build applies only these.
    /// </summary>
    public ObservableCollection<OptimizationRecommendation> BuildBasket { get; } = new();

    public bool IsElevated { get; } = Platform.IsElevated();

    public AppServices()
    {
        AppPaths.EnsureBaseDirectories();

        Log = new ActivityLog(AppPaths.NewSessionLogPath());
        Log.Info("App", $"Lumia Engineering Suite 0.6 starting. Elevated: {IsElevated}. Data: {AppPaths.LocalAppData}");

        ProcessRunner = new ProcessRunner(Log);
        PowerShell = new PowerShellRunner(ProcessRunner, Log);

        EnvironmentProbe = new EnvironmentProbe(PowerShell, Log);
        ImageEngine = new ImageEngine(PowerShell, Log);
        ComponentEngine = new ComponentEngine(PowerShell, Log);
        ServiceEngine = new ServiceEngine(PowerShell, Log);
        ProcessEngine = new ProcessEngine(PowerShell, Log);
        DriverEngine = new DriverEngine(PowerShell, Log);
        RegistryEngine = new RegistryEngine(ProcessRunner, Log);
        OptimizationEngine = new OptimizationEngine(Log);
        DriverRepository = new DriverRepositoryEngine(Log);
        DeploymentLog = new DeploymentLogAnalyzer(Log);
        DeviceDetection = new DeviceDetectionEngine(PowerShell, Log);
        PeAnalyzer = new PeAnalyzer(Log);
        Deployment = new DeploymentEngine(ProcessRunner, PowerShell, ImageEngine, Log);
        LumiaDeployment = new LumiaDeploymentEngine(ProcessRunner, PowerShell, Deployment,
            new WindowsBootWriter(ProcessRunner, Log), Log);
        StorageEngine = new StorageEngine(Log);
        Workspace = new WorkspaceManager(StorageEngine, Log, AppPaths.WorkspaceConfigPath, AppPaths.DefaultWorkspace);
        DriveWatcher = new DriveWatcher(() => Workspace.Location, Log);
        BuildEngine = new BuildEngine(ImageEngine, ComponentEngine, DriverEngine, RegistryEngine, StorageEngine, Log);

        PartitionRestore = new PartitionRestoreEngine(PowerShell, Log);
        PartitionDump = new PartitionDumpEngine(Log);
        BootloaderUnlock = new BootloaderUnlockEngine(Log);
        EdlRecovery = new EdlRecoveryEngine(Log);
        BrickRecovery = new BrickRecoveryEngine(ProcessRunner, DeviceDetection, Log);
        LumiaUefi = new LumiaUefiEngine(Log);
        FfuFlash = new FfuFlashEngine(Log);

        Database = new WmbeDatabase(AppPaths.DatabasePath, Log);
        Database.Initialize();

        // Migrate a legacy SQLite "workspace" setting into the new JSON workspace config (one-time).
        Workspace.SeedIfUnset(Database.GetSetting("workspace"));
        Workspace.EnsureLayout();

        Config = new AppConfig(Database, Workspace);

        WoaDownload = new WoaDownloadEngine(Log);
        Phone = new PhoneMonitor(this);
    }
}
