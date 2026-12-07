using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.App.Views;
using Wmbe.Core.Models;
using Wmbe.Core.Profiles;

namespace Wmbe.App.ViewModels;

public sealed class ImageBuilderViewModel : PageViewModel
{
    public ImageBuilderViewModel(AppServices s) : base(s, "ARM64 Image Builder", "")
    {
        Profiles = new ObservableCollection<ProfileKind>(Enum.GetValues<ProfileKind>());
        _profile = ProfileKind.Mobile;
        BrowseCommand = new RelayCommand(Browse);
        AddDriverFolderCommand = new RelayCommand(AddDriverFolder);
        AddDriverFilesCommand = new RelayCommand(AddDriverFiles);
        RemoveDriverCommand = new RelayCommand(RemoveDriver, () => SelectedDriver is not null);
        BrowseExportCommand = new RelayCommand(BrowseExport);
        ClearOptimizationsCommand = new RelayCommand(() => S.BuildBasket.Clear(), () => S.BuildBasket.Count > 0);
        RunCommand = new AsyncRelayCommand(RunAsync, () => !IsBusy && System.IO.File.Exists(SourceImagePath));

        S.BuildBasket.CollectionChanged += (_, _) => ClearOptimizationsCommand.RaiseCanExecuteChanged();
    }

    public ObservableCollection<ProfileKind> Profiles { get; }
    public ObservableCollection<BuildStep> Steps { get; } = new();
    public ObservableCollection<string> DriverPaths { get; } = new();

    /// <summary>Optimizations queued from the Optimization page (shared, live). Applied as-is by the build.</summary>
    public ObservableCollection<OptimizationRecommendation> QueuedOptimizations => S.BuildBasket;

    public RelayCommand BrowseCommand { get; }
    public RelayCommand AddDriverFolderCommand { get; }
    public RelayCommand AddDriverFilesCommand { get; }
    public RelayCommand RemoveDriverCommand { get; }
    public RelayCommand BrowseExportCommand { get; }
    public RelayCommand ClearOptimizationsCommand { get; }
    public AsyncRelayCommand RunCommand { get; }

    public bool IsElevated => S.IsElevated;

    private string _sourceImagePath = "";
    public string SourceImagePath { get => _sourceImagePath; set { if (SetProperty(ref _sourceImagePath, value)) RunCommand.RaiseCanExecuteChanged(); } }

    private int _editionIndex = 1;
    public int EditionIndex { get => _editionIndex; set => SetProperty(ref _editionIndex, value); }

    private ProfileKind _profile;
    public ProfileKind Profile { get => _profile; set => SetProperty(ref _profile, value); }

    private bool _allowServicing;
    public bool AllowServicing { get => _allowServicing; set => SetProperty(ref _allowServicing, value); }

    private string? _selectedDriver;
    public string? SelectedDriver { get => _selectedDriver; set { if (SetProperty(ref _selectedDriver, value)) RemoveDriverCommand.RaiseCanExecuteChanged(); } }

    private string _exportImagePath = "";
    public string ExportImagePath { get => _exportImagePath; set => SetProperty(ref _exportImagePath, value); }

    public string WorkspacePath => S.Config.WorkspacePath;

    public string Note =>
        "Analysis mode (default): the pipeline validates the source, checks free space and makes a working copy — the original is never touched; servicing steps are skipped and reported as such. " +
        "With 'Allow servicing' ticked AND the app running as administrator, the working copy is mounted and real changes are applied — drivers integrated, approved registry changes written, then committed and optionally exported. " +
        "Destructive servicing always asks for confirmation first and never runs against the live system or the original image.";

    private string _summary = "";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    private void Browse()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select the source install image (install.wim / install.esd)",
            Filter = "Windows install image (*.wim;*.esd)|*.wim;*.esd|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() == true) SourceImagePath = dlg.FileName;
    }

    private void AddDriverFolder()
    {
        var dlg = new OpenFolderDialog { Title = "Select a folder of drivers (searched recursively)" };
        if (dlg.ShowDialog() == true && !DriverPaths.Contains(dlg.FolderName))
            DriverPaths.Add(dlg.FolderName);
    }

    private void AddDriverFiles()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select driver .inf file(s)",
            Filter = "Driver setup information (*.inf)|*.inf|All files (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dlg.ShowDialog() == true)
            foreach (var f in dlg.FileNames)
                if (!DriverPaths.Contains(f)) DriverPaths.Add(f);
    }

    private void RemoveDriver()
    {
        if (SelectedDriver is not null) DriverPaths.Remove(SelectedDriver);
    }

    private void BrowseExport()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export final image as…",
            Filter = "Windows image (*.wim)|*.wim",
            DefaultExt = ".wim",
            AddExtension = true
        };
        if (dlg.ShowDialog() == true) ExportImagePath = dlg.FileName;
    }

    /// <summary>
    /// Verifies the workspace can host a full build. When it cannot, shows the drive-selection dialog
    /// so the user can relocate to a drive/folder with room. Returns true if the build may proceed.
    /// </summary>
    private bool EnsureWorkspaceHasSpace()
    {
        if (!S.Workspace.Config.AutomaticSpaceChecks) return true;
        if (!File.Exists(SourceImagePath)) return true; // validation step will handle a missing source

        var srcLen = new FileInfo(SourceImagePath).Length;
        var assessment = S.Workspace.Assess(ImageOperation.FullBuild, srcLen);
        if (assessment.CanProceed) return true;

        var suitable = S.StorageEngine.SuitableDrives(assessment.RequiredGb);
        var dlg = new InsufficientStorageDialog(assessment, suitable) { Owner = Application.Current?.MainWindow };
        var ok = dlg.ShowDialog();
        if (ok != true || string.IsNullOrWhiteSpace(dlg.ChosenWorkspacePath))
        {
            Summary = $"Build cancelled — {assessment.Message}";
            Status = "Insufficient storage.";
            return false;
        }

        S.Workspace.SetLocation(dlg.ChosenWorkspacePath!);
        OnPropertyChanged(nameof(WorkspacePath));

        var again = S.Workspace.Assess(ImageOperation.FullBuild, srcLen);
        if (!again.CanProceed)
        {
            Summary = "Still insufficient after changing workspace: " + again.Message;
            Status = "Insufficient storage.";
            return false;
        }
        Status = "Workspace changed to " + S.Workspace.Location;
        return true;
    }

    private async Task RunAsync()
    {
        var servicing = AllowServicing && S.IsElevated;

        // Destructive servicing requires explicit confirmation enumerating exactly what will happen.
        if (AllowServicing && !S.IsElevated)
        {
            MessageBox.Show(
                "'Allow servicing' is ticked but WMBE is not running as administrator. Mounting and modifying an image needs admin rights.\n\n" +
                "Restart WMBE as administrator (Dashboard → Restart as Administrator), or untick 'Allow servicing' to run an analysis-only build.",
                "Administrator required", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (servicing)
        {
            var optComponents = QueuedOptimizations.Count(r => r.Id.StartsWith("cmp:", StringComparison.Ordinal));
            var optServices = QueuedOptimizations.Count - optComponents;
            var msg =
                "This will MOUNT and MODIFY a working copy of the image, then commit the changes.\n\n" +
                $"• Source (never modified): {SourceImagePath}\n" +
                $"• Edition index: {EditionIndex}\n" +
                $"• Apply optimizations: {optComponents} component change(s)" +
                    (optServices > 0 ? $" ({optServices} queued service item(s) are deferred to registry config)" : "") + "\n" +
                $"• Integrate drivers: {DriverPaths.Count} path(s)\n" +
                $"• Export final image: {(string.IsNullOrWhiteSpace(ExportImagePath) ? "no (keep committed working copy)" : ExportImagePath)}\n\n" +
                "The original source and your live Windows installation are never touched. Continue?";
            if (MessageBox.Show(msg, "Confirm image servicing", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
        }

        // Storage pre-flight: a build always makes a working copy, so verify the workspace can host it
        // BEFORE starting. If not, offer the user another drive/folder rather than failing mid-build.
        if (!EnsureWorkspaceHasSpace())
            return;

        IsBusy = true;
        Steps.Clear();
        Summary = "Starting build…";
        Status = "Running pipeline…";

        var plan = new BuildPlan
        {
            SourceImagePath = SourceImagePath,
            EditionIndex = EditionIndex,
            WorkspaceRoot = S.Config.WorkspacePath,
            Profile = Profile,
            AllowServicing = AllowServicing,
            DriversToIntegrate = DriverPaths.ToList(),
            Optimizations = QueuedOptimizations.ToList(),
            ExportImagePath = string.IsNullOrWhiteSpace(ExportImagePath) ? null : ExportImagePath,
            MinimumFreeSpaceGB = S.Workspace.Config.MinimumFreeSpaceGB,
        };

        var progress = new Progress<BuildStep>(step =>
        {
            var existing = Steps.FirstOrDefault(x => x.Name == step.Name);
            if (existing is null) Steps.Add(step);
            else
            {
                var i = Steps.IndexOf(existing);
                Steps[i] = step; // trigger UI refresh
            }
        });

        try
        {
            var record = await S.BuildEngine.RunAsync(plan, progress);
            S.Database.AddBuildRecord(record);
            Summary = $"Build #{record.BuildNumber}: {record.Status}. {record.ValidationResults}";
            Status = "Done. Recorded in Build History.";
        }
        catch (Exception ex)
        {
            Summary = "Build failed: " + ex.Message;
            Status = "Failed.";
        }
        finally { IsBusy = false; }
    }
}
