using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Driver Management (module Card 4): choose where drivers come from, scan the folder recursively,
/// and inventory the packages (INF, class, provider, version, architecture, hardware IDs, duplicates).
/// Strictly read-only — original driver sources are never modified or copied. Defaults are provided
/// for the known collections but every path is editable/browsable (not a hardcoded restriction).
/// </summary>
public sealed class DriverManagementViewModel : PageViewModel
{
    public DriverManagementViewModel(AppServices s) : base(s, "Driver Management", "\uE950")
    {
        Group = "Driver Management";
        NavKey = "drivers";

        _woaDefault = @"C:\Users\USER\Desktop\Lumia\WOA.Deployer\Downloaded";
        _mobileDefault = @"C:\Users\USER\Desktop\woa\MainOS-drivers";
        _workspaceDrivers = s.Workspace.Layout.Drivers;

        BrowseCommand = new RelayCommand(Browse);
        ScanCommand = new RelayCommand(() => _ = ScanAsync(), () => !IsBusy && !string.IsNullOrWhiteSpace(SelectedPath));

        SelectedPath = _woaDefault; // sensible default
    }

    private readonly string _woaDefault;
    private readonly string _mobileDefault;
    private readonly string _workspaceDrivers;

    public RelayCommand BrowseCommand { get; }
    public RelayCommand ScanCommand { get; }

    public ObservableCollection<DriverPackage> Packages { get; } = new();

    private DriverSourceKind _sourceKind = DriverSourceKind.WoaDownloaded;
    public DriverSourceKind SourceKind
    {
        get => _sourceKind;
        set
        {
            if (!SetProperty(ref _sourceKind, value)) return;
            SelectedPath = value switch
            {
                DriverSourceKind.WoaDownloaded => _woaDefault,
                DriverSourceKind.ExtractedMobile => _mobileDefault,
                DriverSourceKind.CustomWorkspace => _workspaceDrivers,
                _ => ""
            };
        }
    }

    private string _selectedPath = "";
    public string SelectedPath
    {
        get => _selectedPath;
        set { if (SetProperty(ref _selectedPath, value)) ScanCommand.RaiseCanExecuteChanged(); }
    }

    private string _summary = "Choose a driver source and scan.";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    private string _warnings = "";
    public string Warnings { get => _warnings; private set => SetProperty(ref _warnings, value); }

    public bool HasWarnings => !string.IsNullOrEmpty(Warnings);

    private void Browse()
    {
        var dlg = new OpenFolderDialog { Title = "Select a driver folder (scanned read-only)" };
        if (!string.IsNullOrWhiteSpace(SelectedPath) && Directory.Exists(SelectedPath))
            dlg.InitialDirectory = SelectedPath;
        if (dlg.ShowDialog() == true)
        {
            SourceKind = DriverSourceKind.CustomFolder;
            SelectedPath = dlg.FolderName;
        }
    }

    private async Task ScanAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        ScanCommand.RaiseCanExecuteChanged();
        Status = "Scanning…";
        Packages.Clear();
        Warnings = "";
        OnPropertyChanged(nameof(HasWarnings));

        var path = SelectedPath;
        try
        {
            var result = await Task.Run(() => S.DriverRepository.Scan(path));

            foreach (var p in result.Packages
                         .OrderByDescending(p => p.TargetsArm64)
                         .ThenBy(p => p.HardwareCategory)
                         .ThenBy(p => p.InfName))
                Packages.Add(p);

            Summary = result.PackageCount == 0
                ? (result.LooseSysCount > 0
                    ? $"No installable .inf packages — {result.LooseSysCount} raw .sys binaries (reference dump)."
                    : "No driver packages found in this folder.")
                : $"{result.PackageCount} package(s) · {result.Arm64Count} ARM64 · "
                  + $"{result.Duplicates.Count} duplicate name(s) · {result.LooseSysCount} loose .sys";

            Warnings = string.Join(Environment.NewLine, result.Warnings.Take(12));
            OnPropertyChanged(nameof(HasWarnings));
            Status = "Scan complete.";
        }
        catch (Exception ex)
        {
            Status = "Scan failed: " + ex.Message;
            S.Log.Error("DriverScan", ex.Message);
        }
        finally
        {
            IsBusy = false;
            ScanCommand.RaiseCanExecuteChanged();
        }
    }
}
