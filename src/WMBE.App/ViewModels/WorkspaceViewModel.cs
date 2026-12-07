using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Module: Workspace Manager. Lets the user host the image workspace on any drive or folder
/// (internal, external, removable), view real capacity/usage, validate a destination, and relocate
/// the workspace — copying existing files and updating database references — without ever formatting
/// a drive or deleting data unprompted.
/// </summary>
public sealed class WorkspaceViewModel : PageViewModel
{
    public WorkspaceViewModel(AppServices s) : base(s, "Workspace", "")
    {
        RefreshCommand = new AsyncRelayCommand(LoadAsync, () => !IsBusy);
        BrowseCommand = new RelayCommand(Browse);
        UseSelectedDriveCommand = new RelayCommand(UseSelectedDrive, () => SelectedDrive is { IsReady: true });
        ApplyLocationCommand = new AsyncRelayCommand(ApplyLocationAsync, () => !IsBusy && !string.IsNullOrWhiteSpace(NewLocation));
        SaveConfigCommand = new RelayCommand(SaveConfig);
        OpenWorkspaceCommand = new RelayCommand(() => OpenFolder(CurrentLocation));

        var cfg = S.Workspace.Config;
        _newLocation = cfg.Location;
        _minimumFreeSpaceGb = cfg.MinimumFreeSpaceGB;
        _automaticSpaceChecks = cfg.AutomaticSpaceChecks;
        _preserveSourceImages = cfg.PreserveSourceImages;
    }

    public ObservableCollection<DriveCandidate> Drives { get; } = new();
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand BrowseCommand { get; }
    public RelayCommand UseSelectedDriveCommand { get; }
    public AsyncRelayCommand ApplyLocationCommand { get; }
    public RelayCommand SaveConfigCommand { get; }
    public RelayCommand OpenWorkspaceCommand { get; }

    private DriveCandidate? _selectedDrive;
    public DriveCandidate? SelectedDrive { get => _selectedDrive; set { if (SetProperty(ref _selectedDrive, value)) UseSelectedDriveCommand.RaiseCanExecuteChanged(); } }

    private string _newLocation;
    public string NewLocation { get => _newLocation; set { if (SetProperty(ref _newLocation, value)) ApplyLocationCommand.RaiseCanExecuteChanged(); } }

    private bool _copyExisting = true;
    public bool CopyExisting { get => _copyExisting; set => SetProperty(ref _copyExisting, value); }

    // ---- current workspace snapshot ----
    public string CurrentLocation => S.Workspace.Location;

    private string _driveSummary = "";
    public string DriveSummary { get => _driveSummary; private set => SetProperty(ref _driveSummary, value); }

    private double _totalGb, _freeGb, _usageGb;
    public double TotalGb { get => _totalGb; private set => SetProperty(ref _totalGb, value); }
    public double FreeGb { get => _freeGb; private set => SetProperty(ref _freeGb, value); }
    public double UsageGb { get => _usageGb; private set => SetProperty(ref _usageGb, value); }

    private StorageHealth _storageStatus = StorageHealth.Ready;
    public StorageHealth StorageStatus { get => _storageStatus; private set => SetProperty(ref _storageStatus, value); }

    private string _statusText = "";
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

    private string _validation = "";
    public string Validation { get => _validation; private set => SetProperty(ref _validation, value); }

    // ---- editable config ----
    private int _minimumFreeSpaceGb;
    public int MinimumFreeSpaceGb { get => _minimumFreeSpaceGb; set => SetProperty(ref _minimumFreeSpaceGb, value); }

    private bool _automaticSpaceChecks;
    public bool AutomaticSpaceChecks { get => _automaticSpaceChecks; set => SetProperty(ref _automaticSpaceChecks, value); }

    private bool _preserveSourceImages;
    public bool PreserveSourceImages { get => _preserveSourceImages; set => SetProperty(ref _preserveSourceImages, value); }

    protected override Task InitializeAsync() => LoadAsync();

    private async Task LoadAsync()
    {
        IsBusy = true;
        RefreshCommand.RaiseCanExecuteChanged();
        StorageStatus = StorageHealth.Ready;
        try
        {
            Drives.Clear();
            foreach (var d in S.StorageEngine.EnumerateDrives()) Drives.Add(d);

            var free = S.Workspace.AssessFree();
            StorageStatus = free.Status;
            TotalGb = free.TotalGb;
            FreeGb = free.AvailableGb;
            DriveSummary = free.DriveRoot;
            StatusText = free.Message;

            // Workspace footprint (metadata-only; does not read file contents).
            UsageGb = await Task.Run(() => FolderSizeGb(CurrentLocation));

            OnPropertyChanged(nameof(CurrentLocation));
        }
        finally { IsBusy = false; RefreshCommand.RaiseCanExecuteChanged(); }
    }

    private void Browse()
    {
        var dlg = new OpenFolderDialog { Title = "Choose a workspace folder (on any drive)" };
        if (dlg.ShowDialog() == true) { NewLocation = dlg.FolderName; ValidateNew(); }
    }

    private void UseSelectedDrive()
    {
        if (SelectedDrive is null) return;
        NewLocation = Path.Combine(SelectedDrive.Root, "Windows11MobileWorkspace");
        ValidateNew();
    }

    private void ValidateNew()
    {
        var v = S.Workspace.Validate(NewLocation);
        Validation = v.IsValid
            ? (v.Warnings.Count == 0 ? $"OK — {v.FileSystem}, writable." : string.Join("  ", v.Warnings))
            : $"Not usable: {v.Error}";
    }

    private async Task ApplyLocationAsync()
    {
        var oldPath = S.Workspace.Location;
        var newPath = NewLocation.Trim();

        var v = S.Workspace.Validate(newPath);
        if (!v.IsValid) { StorageStatus = StorageHealth.Unavailable; StatusText = $"Destination not usable: {v.Error}"; return; }
        if (v.Warnings.Count > 0 &&
            MessageBox.Show(string.Join("\n\n", v.Warnings) + "\n\nUse this location anyway?",
                "Workspace filesystem warning", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        var same = string.Equals(Path.GetFullPath(oldPath), Path.GetFullPath(newPath), StringComparison.OrdinalIgnoreCase);
        var copy = CopyExisting && !same && Directory.Exists(oldPath);

        IsBusy = true;
        try
        {
            StatusText = "Working…";
            var progress = new Progress<string>(m => StatusText = m);
            var result = await S.Workspace.RelocateAsync(newPath, copy, progress);
            if (!result.Success)
            {
                StorageStatus = StorageHealth.Insufficient;
                StatusText = result.Message;
                return;
            }

            // Keep build-history paths pointing at the moved files.
            if (copy)
            {
                var n = S.Database.RewriteWorkspacePaths(oldPath, newPath);
                if (n > 0) S.Log.Info("Workspace", $"Updated {n} build record path(s).");
            }

            StatusText = result.Message;

            // Offer (never force) to remove the old workspace after a successful copy.
            if (copy && Directory.Exists(oldPath) &&
                MessageBox.Show($"Workspace copied to:\n{newPath}\n\nDelete the old workspace at:\n{oldPath}?\n\nThis cannot be undone.",
                    "Remove old workspace?", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                try { Directory.Delete(oldPath, true); StatusText += "  Old workspace deleted."; }
                catch (Exception ex) { StatusText += $"  Could not delete old workspace: {ex.Message}"; }
            }

            await LoadAsync();
        }
        catch (Exception ex) { StorageStatus = StorageHealth.Unavailable; StatusText = "Relocation failed: " + ex.Message; }
        finally { IsBusy = false; }
    }

    private void SaveConfig()
    {
        S.Workspace.UpdateConfig(c =>
        {
            c.MinimumFreeSpaceGB = Math.Max(0, MinimumFreeSpaceGb);
            c.AutomaticSpaceChecks = AutomaticSpaceChecks;
            c.PreserveSourceImages = PreserveSourceImages;
        });
        StatusText = "Workspace settings saved.";
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { StatusText = "Open failed: " + ex.Message; }
    }

    private static double FolderSizeGb(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return 0;
            long bytes = 0;
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { bytes += new FileInfo(f).Length; } catch { /* ignore */ }
            }
            return Math.Round(bytes / (1024.0 * 1024 * 1024), 2);
        }
        catch { return 0; }
    }
}
