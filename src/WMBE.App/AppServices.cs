using System.Collections.ObjectModel;
using Wmbe.App.Services;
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

        Database = new WmbeDatabase(AppPaths.DatabasePath, Log);
        Database.Initialize();

        // Migrate a legacy SQLite "workspace" setting into the new JSON workspace config (one-time).
        Workspace.SeedIfUnset(Database.GetSetting("workspace"));
        Workspace.EnsureLayout();

        Config = new AppConfig(Database, Workspace);
    }
}
