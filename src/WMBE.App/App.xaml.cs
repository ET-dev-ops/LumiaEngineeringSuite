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
            Services.Phone.Attach(window);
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
            ("BootloaderUnlockView",  () => new Views.BootloaderUnlockView()),
            ("RootAccessView",        () => new Views.RootAccessView()),
            ("FlashFirmwareView",     () => new Views.FlashFirmwareView()),
            ("BackupRestoreView",     () => new Views.BackupRestoreView()),
            ("RecoveryCenterView",    () => new Views.RecoveryCenterView()),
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
        // The shell: sidebar sections, phone badge and page host, laid out off-screen with real view-models.
        try
        {
            var services = new AppServices();
            var window = new MainWindow
            {
                DataContext = new MainViewModel(services),
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false
            };
            window.Width = 1320; window.Height = 860;
            window.Show();
            window.UpdateLayout();
            if (window.Content is FrameworkElement root)
            {
                // Picture of the shell for review (%TEMP%\wmbe-shell.png).
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    (int)root.ActualWidth, (int)root.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bmp.Render(root);
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using var fs = File.Create(Path.Combine(Path.GetTempPath(), "wmbe-shell.png"));
                png.Save(fs);
            }
            window.Close();
            sb.AppendLine("OK    MainWindow (sidebar + phone badge)");
        }
        catch (Exception ex) { fail++; sb.AppendLine($"FAIL  MainWindow: {ex.GetType().Name}: {ex.Message}"); }

        sb.AppendLine($"---- {views.Length + 1 - fail}/{views.Length + 1} views OK, {fail} failed ----");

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
