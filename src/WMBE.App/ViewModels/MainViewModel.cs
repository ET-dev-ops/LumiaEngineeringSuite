using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Data;
using Wmbe.App.Mvvm;
using Wmbe.Core.Logging;

namespace Wmbe.App.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private const int MaxLogRows = 500;

    // Sidebar group headings (functional areas), in display order.
    private const string GHome = "Home";
    private const string GDevices = "Device Management";
    private const string GDeploy = "Windows ARM Deployment";
    private const string GImage = "Windows Image Engineering";
    private const string GDrivers = "Driver Management";
    private const string GReverse = "Reverse Engineering";
    private const string GDiag = "Diagnostics & Recovery";
    private const string GSettings = "Workspace & Settings";

    public MainViewModel(AppServices services)
    {
        S = services;

        Pages = BuildPages(services);
        _selectedPage = Pages[0]; // Landing page

        // Grouped view for the sidebar (groups appear in insertion order).
        PagesView = CollectionViewSource.GetDefaultView(Pages);
        PagesView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(PageViewModel.Group)));

        RestartElevatedCommand = new RelayCommand(RestartElevated, () => !S.IsElevated);
        ToggleLogCommand = new RelayCommand(() => IsLogVisible = !IsLogVisible);

        // Navigate by type (e.g. Dashboard's "Manage Workspace" button, Settings → Workspace).
        S.NavigateTo = type =>
        {
            var target = Pages.FirstOrDefault(p => p.GetType() == type);
            if (target is not null) Application.Current?.Dispatcher.Invoke(() => SelectedPage = target);
        };

        // Navigate by stable key (landing cards + module-hub quick links).
        S.NavigateToKey = key =>
        {
            var target = Pages.FirstOrDefault(p => string.Equals(p.NavKey, key, StringComparison.OrdinalIgnoreCase));
            if (target is not null) Application.Current?.Dispatcher.Invoke(() => SelectedPage = target);
        };

        // Live external-drive detection: refresh the dashboard storage panel when the workspace
        // drive connects or disconnects (the watcher also logs the event to the operation log).
        S.DriveWatcher.AvailabilityChanged += _ =>
        {
            var dash = Pages.OfType<DashboardViewModel>().FirstOrDefault();
            if (dash is not null) Application.Current?.Dispatcher.Invoke(dash.NotifyWorkspaceChanged);
        };

        S.Log.EntryWritten += OnLogEntry;
    }

    public AppServices S { get; }
    public ObservableCollection<PageViewModel> Pages { get; }
    public ICollectionView PagesView { get; }
    public ObservableCollection<LogEntry> LogEntries { get; } = new();

    private PageViewModel _selectedPage;
    public PageViewModel SelectedPage
    {
        get => _selectedPage;
        set
        {
            if (SetProperty(ref _selectedPage, value) && value is not null)
                _ = value.EnsureInitializedAsync();
        }
    }

    public bool IsElevated => S.IsElevated;
    public string ElevationText => S.IsElevated ? "Administrator" : "Standard user";
    public string WorkspacePath => S.Config.WorkspacePath;

    private bool _isLogVisible = true;
    public bool IsLogVisible { get => _isLogVisible; set => SetProperty(ref _isLogVisible, value); }

    public string VersionText => "Lumia Engineering Suite 0.6";

    public RelayCommand RestartElevatedCommand { get; }
    public RelayCommand ToggleLogCommand { get; }

    public async Task InitializeAsync()
    {
        await SelectedPage.EnsureInitializedAsync();
    }

    /// <summary>
    /// Builds the full navigable page set, grouped by functional area and in display order.
    /// Existing WMBE pages are preserved under "Windows Image Engineering"; the five new
    /// top-level areas are hub pages until their modules are built out in later phases.
    /// </summary>
    private ObservableCollection<PageViewModel> BuildPages(AppServices s)
    {
        // --- Existing pages (keep behaviour; assign group + nav key) ---
        var landing = new LandingViewModel(s);

        var dashboard = new DashboardViewModel(s) { Group = GHome, NavKey = "dashboard" };
        var lumiaProfile = new LumiaProfileViewModel(s) { Group = GDevices, NavKey = "lumiaProfile" };

        var imageManager = new ImageManagerViewModel(s) { Group = GImage, NavKey = "imageEngineering" };
        var componentAnalyzer = new ComponentAnalyzerViewModel(s) { Group = GImage, NavKey = "components" };
        var serviceAnalyzer = new ServiceAnalyzerViewModel(s) { Group = GImage, NavKey = "services" };
        var processMonitor = new ProcessMonitorViewModel(s) { Group = GImage, NavKey = "processes" };
        var driverAnalyzer = new DriverAnalyzerViewModel(s) { Group = GImage, NavKey = "driverAnalyzer" };
        var registryAnalyzer = new RegistryAnalyzerViewModel(s) { Group = GImage, NavKey = "registry" };
        var optimization = new OptimizationViewModel(s) { Group = GImage, NavKey = "optimization" };
        var imageBuilder = new ImageBuilderViewModel(s) { Group = GImage, NavKey = "imageBuilder" };
        var buildHistory = new BuildHistoryViewModel(s) { Group = GImage, NavKey = "buildHistory" };

        var workspace = new WorkspaceViewModel(s) { Group = GSettings, NavKey = "workspace" };
        var settings = new SettingsViewModel(s) { Group = GSettings, NavKey = "settings" };

        // --- New top-level functional areas ---
        var deviceManagement = new DeviceManagementViewModel(s);

        var deployment = new DeploymentViewModel(s);

        var partitionManager = new PartitionManagerViewModel(s);

        var firmwareInspection = new FirmwareInspectionViewModel(s);

        var driverManagement = new DriverManagementViewModel(s);

        var reLab = new ReverseEngineeringViewModel(s);

        var diagnostics = new DiagnosticsViewModel(s);

        // Assemble in group/display order (CollectionViewSource groups contiguous items).
        return new ObservableCollection<PageViewModel>
        {
            landing, dashboard,
            deviceManagement, lumiaProfile,
            deployment,
            partitionManager,
            firmwareInspection,
            imageManager, componentAnalyzer, serviceAnalyzer, processMonitor,
            driverAnalyzer, registryAnalyzer, optimization, imageBuilder, buildHistory,
            driverManagement,
            reLab,
            diagnostics,
            workspace, settings,
        };
    }

    private void OnLogEntry(object? sender, LogEntry e)
    {
        var app = Application.Current;
        if (app is null) return;
        app.Dispatcher.BeginInvoke(() =>
        {
            LogEntries.Add(e);
            while (LogEntries.Count > MaxLogRows) LogEntries.RemoveAt(0);
        });
    }

    private void RestartElevated()
    {
        try
        {
            var exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
            if (exe is null) return;
            var psi = new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" };
            Process.Start(psi);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            S.Log.Warn("App", $"Elevation relaunch cancelled/failed: {ex.Message}");
        }
    }
}
