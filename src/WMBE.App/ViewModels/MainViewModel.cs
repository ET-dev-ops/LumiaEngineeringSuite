using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Data;
using Wmbe.App.Mvvm;
using Wmbe.Core.Logging;

namespace Wmbe.App.ViewModels;

/// <summary>A collapsible section of the sidebar menu.</summary>
public sealed class NavGroup : ObservableObject
{
    public NavGroup(string name, string glyph, IEnumerable<PageViewModel> pages)
    {
        Name = name;
        Glyph = glyph;
        Pages = new ObservableCollection<PageViewModel>(pages);
        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        _isExpanded = !HasHeader;
    }

    public string Name { get; }
    public string Glyph { get; }
    public bool HasHeader => Name.Length > 0;
    public ObservableCollection<PageViewModel> Pages { get; }
    public RelayCommand ToggleCommand { get; }

    private bool _isExpanded;
    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value || !HasHeader); }
}

public sealed class MainViewModel : ObservableObject
{
    private const int MaxLogRows = 500;

    // Sidebar sections, in display order. Phone / Unlock / Platform / Recovery mirror WPinternals' menu.
    private const string GHome = "";
    private const string GPhone = "Phone";
    private const string GUnlock = "Unlock";
    private const string GPlatform = "Platform";
    private const string GRecovery = "Recovery";
    private const string GWoa = "Windows on ARM";
    private const string GImage = "Windows Image Engineering";
    private const string GReverse = "Reverse Engineering";
    private const string GSettings = "Workspace & Settings";

    private static readonly (string Name, string Glyph)[] GroupOrder =
    {
        (GHome, ""), (GPhone, ""), (GUnlock, ""), (GPlatform, ""), (GRecovery, ""),
        (GWoa, ""), (GImage, ""), (GReverse, ""), (GSettings, ""),
    };

    public MainViewModel(AppServices services)
    {
        S = services;

        Pages = BuildPages(services);
        NavGroups = new ObservableCollection<NavGroup>(GroupOrder
            .Select(g => new NavGroup(g.Name, g.Glyph, Pages.Where(p => p.Group == g.Name)))
            .Where(g => g.Pages.Count > 0));
        _selectedPage = Pages[0]; // Landing page
        _selectedPage.IsCurrent = true;

        RestartElevatedCommand = new RelayCommand(RestartElevated, () => !S.IsElevated);
        ToggleLogCommand = new RelayCommand(() => IsLogVisible = !IsLogVisible);
        NavigateCommand = new RelayCommand(p => { if (p is PageViewModel page) SelectedPage = page; });
        OpenPhoneCommand = new RelayCommand(() => S.NavigateToKey?.Invoke("devices"));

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
    public ObservableCollection<NavGroup> NavGroups { get; }
    public ObservableCollection<LogEntry> LogEntries { get; } = new();

    /// <summary>The connected phone, shown at the top of the sidebar.</summary>
    public Services.PhoneMonitor Phone => S.Phone;

    private PageViewModel _selectedPage;
    public PageViewModel SelectedPage
    {
        get => _selectedPage;
        set
        {
            var old = _selectedPage;
            if (!SetProperty(ref _selectedPage, value) || value is null) return;
            if (old is not null) old.IsCurrent = false;
            value.IsCurrent = true;
            var group = NavGroups.FirstOrDefault(g => g.Pages.Contains(value));
            if (group is not null) group.IsExpanded = true;
            _ = value.EnsureInitializedAsync();
        }
    }

    public RelayCommand NavigateCommand { get; }
    public RelayCommand OpenPhoneCommand { get; }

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
    private static ObservableCollection<PageViewModel> BuildPages(AppServices s)
    {
        var pages = new ObservableCollection<PageViewModel>();

        // Every page's menu section, key and label are set here, in display order.
        void Add(PageViewModel page, string group, string navKey, string? label = null)
        {
            page.Group = group;
            page.NavKey = navKey;
            if (label is not null) page.NavTitle = label;
            pages.Add(page);
        }

        Add(new LandingViewModel(s), GHome, "home", "Home");
        Add(new DashboardViewModel(s), GHome, "dashboard");

        Add(new DeviceManagementViewModel(s), GPhone, "devices", "Phone Info");
        Add(new LumiaProfileViewModel(s), GPhone, "lumiaProfile", "Lumia Profile");

        Add(new BootloaderUnlockViewModel(s), GUnlock, "bootloaderUnlock", "Unlock Bootloader");
        Add(new RootAccessViewModel(s), GUnlock, "rootAccess", "Root Access");

        Add(new FlashFirmwareViewModel(s), GPlatform, "flashFirmware", "Flash Firmware");
        Add(new BackupRestoreViewModel(s), GPlatform, "backupRestore", "Backup & Restore");
        Add(new PartitionManagerViewModel(s), GPlatform, "partitions", "Partitions");

        Add(new RecoveryCenterViewModel(s), GRecovery, "recovery", "Recover a Bricked Phone");
        Add(new DiagnosticsViewModel(s), GRecovery, "diagnostics", "Deployment Diagnostics");

        Add(new DeploymentViewModel(s), GWoa, "deployment", "Deploy Windows");
        Add(new DriverManagementViewModel(s), GWoa, "drivers", "Drivers");

        Add(new ImageManagerViewModel(s), GImage, "imageEngineering");
        Add(new ComponentAnalyzerViewModel(s), GImage, "components");
        Add(new ServiceAnalyzerViewModel(s), GImage, "services");
        Add(new ProcessMonitorViewModel(s), GImage, "processes");
        Add(new DriverAnalyzerViewModel(s), GImage, "driverAnalyzer");
        Add(new RegistryAnalyzerViewModel(s), GImage, "registry");
        Add(new OptimizationViewModel(s), GImage, "optimization");
        Add(new ImageBuilderViewModel(s), GImage, "imageBuilder");
        Add(new BuildHistoryViewModel(s), GImage, "buildHistory");

        Add(new ReverseEngineeringViewModel(s), GReverse, "relab");

        Add(new WorkspaceViewModel(s), GSettings, "workspace");
        Add(new SettingsViewModel(s), GSettings, "settings");

        return pages;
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
