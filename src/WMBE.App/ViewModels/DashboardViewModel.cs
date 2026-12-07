using System.Collections.ObjectModel;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

public sealed class DashboardViewModel : PageViewModel
{
    public DashboardViewModel(AppServices s) : base(s, "Dashboard", "")
    {
        RefreshCommand = new AsyncRelayCommand(LoadAsync);
        ScanTotalsCommand = new AsyncRelayCommand(ScanTotalsAsync, () => !IsBusy);
        ManageWorkspaceCommand = new RelayCommand(() => S.NavigateTo?.Invoke(typeof(WorkspaceViewModel)));
    }

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand ScanTotalsCommand { get; }
    public RelayCommand ManageWorkspaceCommand { get; }

    // ---- Workspace storage panel ----
    public string WorkspaceLocation => S.Workspace.Location;

    private string _workspaceDrive = "";
    public string WorkspaceDrive { get => _workspaceDrive; private set => SetProperty(ref _workspaceDrive, value); }

    private double _wsTotalGb, _wsFreeGb, _wsUsageGb;
    public double WsTotalGb { get => _wsTotalGb; private set => SetProperty(ref _wsTotalGb, value); }
    public double WsFreeGb { get => _wsFreeGb; private set => SetProperty(ref _wsFreeGb, value); }
    public double WsUsageGb { get => _wsUsageGb; private set => SetProperty(ref _wsUsageGb, value); }

    private Wmbe.Core.Models.StorageHealth _wsStatus = Wmbe.Core.Models.StorageHealth.Ready;
    public Wmbe.Core.Models.StorageHealth WsStatus { get => _wsStatus; private set => SetProperty(ref _wsStatus, value); }

    private string _wsStatusText = "";
    public string WsStatusText { get => _wsStatusText; private set => SetProperty(ref _wsStatusText, value); }

    public ObservableCollection<ToolStatus> Tools { get; } = new();
    public ObservableCollection<DiskInfo> Disks { get; } = new();

    private EnvironmentInfo? _env;
    public EnvironmentInfo? Env { get => _env; private set => SetProperty(ref _env, value); }

    private string _diskWarning = "";
    public string DiskWarning { get => _diskWarning; private set => SetProperty(ref _diskWarning, value); }

    private string _lastBuild = "No builds yet.";
    public string LastBuild { get => _lastBuild; private set => SetProperty(ref _lastBuild, value); }

    private string? _packages, _services, _drivers;
    public string? PackagesCount { get => _packages; private set => SetProperty(ref _packages, value); }
    public string? ServicesCount { get => _services; private set => SetProperty(ref _services, value); }
    public string? DriversCount { get => _drivers; private set => SetProperty(ref _drivers, value); }

    protected override Task InitializeAsync() => LoadAsync();

    private async Task LoadAsync()
    {
        IsBusy = true;
        Status = "Capturing live environment…";
        try
        {
            var env = await S.EnvironmentProbe.CaptureAsync();
            Env = env;
            Tools.Clear();
            foreach (var t in env.Tools) Tools.Add(t);
            Disks.Clear();
            foreach (var d in env.Disks) Disks.Add(d);

            var low = env.LowestFreeGb;
            DiskWarning = low < 40
                ? $"Low free space: smallest fixed disk has {low:N1} GB free. Real image servicing needs ~30–50 GB per build — relocate the workspace (Settings) to a drive with room before building."
                : "";

            var builds = S.Database.GetBuildHistory();
            LastBuild = builds.Count == 0
                ? "No builds yet."
                : $"Build #{builds[0].BuildNumber} — {builds[0].Status} ({builds[0].BuildDate.LocalDateTime:g})";

            await RefreshWorkspacePanelAsync();

            Status = $"Environment captured {env.CapturedAt.LocalDateTime:T}.";
        }
        finally { IsBusy = false; }
    }

    /// <summary>Refreshes just the workspace storage panel (used when a drive connects/disconnects).</summary>
    public void NotifyWorkspaceChanged() => _ = RefreshWorkspacePanelAsync();

    private async Task RefreshWorkspacePanelAsync()
    {
        OnPropertyChanged(nameof(WorkspaceLocation));
        var a = S.Workspace.AssessFree();
        WorkspaceDrive = a.DriveRoot;
        WsTotalGb = a.TotalGb;
        WsFreeGb = a.AvailableGb;
        WsStatus = a.Status;
        WsStatusText = a.Message;
        WsUsageGb = await Task.Run(() => FolderSizeGb(S.Workspace.Location));
    }

    private static double FolderSizeGb(string path)
    {
        try
        {
            if (!System.IO.Directory.Exists(path)) return 0;
            long bytes = 0;
            foreach (var f in System.IO.Directory.EnumerateFiles(path, "*", System.IO.SearchOption.AllDirectories))
            {
                try { bytes += new System.IO.FileInfo(f).Length; } catch { /* ignore */ }
            }
            return Math.Round(bytes / (1024.0 * 1024 * 1024), 2);
        }
        catch { return 0; }
    }

    private async Task ScanTotalsAsync()
    {
        IsBusy = true;
        Status = "Scanning package/service/driver totals (live)…";
        try
        {
            var comps = await S.ComponentEngine.AnalyzeAsync(AnalysisTarget.LiveSystem);
            PackagesCount = comps.Count.ToString("N0");

            var svcs = await S.ServiceEngine.GetServicesAsync();
            ServicesCount = svcs.Count.ToString("N0");

            var drv = await S.DriverEngine.GetDriversAsync(AnalysisTarget.LiveSystem);
            DriversCount = drv.Count.ToString("N0");

            Status = "Totals updated.";
        }
        catch (Exception ex)
        {
            Status = "Totals scan incomplete: " + ex.Message +
                     (S.IsElevated ? "" : "  (Some live queries require administrator.)");
        }
        finally { IsBusy = false; }
    }
}
