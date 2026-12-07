using System.Collections.ObjectModel;
using System.Diagnostics;
using Wmbe.App.Mvvm;
using Wmbe.Core.Infrastructure;

namespace Wmbe.App.ViewModels;

public sealed class SettingsViewModel : PageViewModel
{
    public SettingsViewModel(AppServices s) : base(s, "Settings", "")
    {
        _theme = s.Config.Theme;
        Themes = new ObservableCollection<string> { "Dark", "Light" };

        OpenWorkspacePageCommand = new RelayCommand(() => S.NavigateTo?.Invoke(typeof(WorkspaceViewModel)));
        OpenLogsCommand = new RelayCommand(() => OpenFolder(AppPaths.LogsDir));
        OpenDataCommand = new RelayCommand(() => OpenFolder(AppPaths.LocalAppData));
        RestartElevatedCommand = new RelayCommand(RestartElevated, () => !S.IsElevated);
    }

    public ObservableCollection<string> Themes { get; }
    public RelayCommand OpenWorkspacePageCommand { get; }
    public RelayCommand OpenLogsCommand { get; }
    public RelayCommand OpenDataCommand { get; }
    public RelayCommand RestartElevatedCommand { get; }

    /// <summary>Read-only display of the current workspace; management now lives on the Workspace page.</summary>
    public string WorkspacePath => S.Config.WorkspacePath;

    private string _theme;
    public string Theme
    {
        get => _theme;
        set
        {
            if (!SetProperty(ref _theme, value)) return;
            S.Config.Theme = value;
            App.ApplyTheme(value);
        }
    }

    public string DataPath => AppPaths.LocalAppData;
    public string DatabasePath => AppPaths.DatabasePath;
    public string ElevationText => S.IsElevated ? "Running as administrator" : "Running as standard user";

    public string DependencyNote =>
        "WMBE 0.3 needs no further installs. Later milestones (bootable-media generation) require the Windows PE add-on for the ADK and oscdimg.exe, which are not currently installed.";

    private string _status2 = "";
    public string Status2 { get => _status2; private set => SetProperty(ref _status2, value); }

    private void OpenFolder(string path)
    {
        try
        {
            System.IO.Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Status2 = "Open failed: " + ex.Message; }
    }

    private void RestartElevated()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null) return;
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex) { Status2 = "Elevation cancelled: " + ex.Message; }
    }
}
