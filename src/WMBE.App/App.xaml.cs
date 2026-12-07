using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Wmbe.App.ViewModels;

namespace Wmbe.App;

public partial class App : Application
{
    public AppServices Services { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Contains("--selfcheck"))
        {
            RunSelfCheck();
            return;
        }

        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            try { Services?.Log.Error("App", $"Fatal: {ex.ExceptionObject}"); } catch { }
        };

        try
        {
            Services = new AppServices();
            ApplyTheme(Services.Config.Theme);

            var main = new MainViewModel(Services);
            var window = new MainWindow { DataContext = main };
            window.Show();
            _ = main.InitializeAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"WMBE failed to start:\n\n{ex}", "WMBE — startup error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try { Services?.Log.Error("App", $"Unhandled UI exception: {e.Exception}"); } catch { }
        MessageBox.Show($"An unexpected error occurred:\n\n{e.Exception.Message}", "WMBE",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    /// <summary>
    /// Headless UI verification: instantiates every page view so its XAML is parsed and all
    /// StaticResource/converter references are resolved (the real failure mode). Writes a report
    /// and exits with the number of failures. Invoke with: WMBE.exe --selfcheck
    /// </summary>
    private void RunSelfCheck()
    {
        try { ApplyTheme("Dark"); } catch { }

        var views = new (string Name, Func<UserControl> Make)[]
        {
            ("LandingView",           () => new Views.LandingView()),
            ("DriverManagementView",  () => new Views.DriverManagementView()),
            ("DiagnosticsView",       () => new Views.DiagnosticsView()),
            ("DeviceManagementView",  () => new Views.DeviceManagementView()),
            ("ReverseEngineeringView",() => new Views.ReverseEngineeringView()),
            ("DeploymentView",        () => new Views.DeploymentView()),
            ("PartitionManagerView",  () => new Views.PartitionManagerView()),
            ("FirmwareInspectionView",() => new Views.FirmwareInspectionView()),
            ("DashboardView",         () => new Views.DashboardView()),
            ("ImageManagerView",      () => new Views.ImageManagerView()),
            ("ComponentAnalyzerView", () => new Views.ComponentAnalyzerView()),
            ("ServiceAnalyzerView",   () => new Views.ServiceAnalyzerView()),
            ("ProcessMonitorView",    () => new Views.ProcessMonitorView()),
            ("DriverAnalyzerView",    () => new Views.DriverAnalyzerView()),
            ("RegistryAnalyzerView",  () => new Views.RegistryAnalyzerView()),
            ("OptimizationView",      () => new Views.OptimizationView()),
            ("ImageBuilderView",      () => new Views.ImageBuilderView()),
            ("LumiaProfileView",      () => new Views.LumiaProfileView()),
            ("BuildHistoryView",      () => new Views.BuildHistoryView()),
            ("WorkspaceView",         () => new Views.WorkspaceView()),
            ("SettingsView",          () => new Views.SettingsView()),
        };

        var sb = new StringBuilder();
        int fail = 0;
        foreach (var v in views)
        {
            try { _ = v.Make(); sb.AppendLine($"OK    {v.Name}"); }
            catch (Exception ex) { fail++; sb.AppendLine($"FAIL  {v.Name}: {ex.GetType().Name}: {ex.Message}"); }
        }
        sb.AppendLine($"---- {views.Length - fail}/{views.Length} views OK, {fail} failed ----");

        var outFile = Path.Combine(Path.GetTempPath(), "wmbe-selfcheck.txt");
        try { File.WriteAllText(outFile, sb.ToString()); } catch { }

        Shutdown(fail);
    }

    /// <summary>Swaps the first merged dictionary between the Dark and Light palettes.</summary>
    public static void ApplyTheme(string theme)
    {
        var uri = new Uri(theme.Equals("Light", StringComparison.OrdinalIgnoreCase)
            ? "Theme/Light.xaml" : "Theme/Dark.xaml", UriKind.Relative);
        var dict = new ResourceDictionary { Source = uri };
        Current.Resources.MergedDictionaries[0] = dict;
    }
}
