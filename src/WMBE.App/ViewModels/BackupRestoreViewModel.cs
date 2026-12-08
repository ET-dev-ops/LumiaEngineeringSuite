using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>A selectable partition read from a connected device's GPT.</summary>
public sealed record PartitionChoice(string Name, long SizeBytes)
{
    public string SizeText => SizeBytes >= 1024L * 1024 * 1024
        ? $"{SizeBytes / (1024d * 1024 * 1024):N2} GB" : $"{SizeBytes / (1024d * 1024):N1} MB";
    public string Display => $"{Name}  ·  {SizeText}";
}

/// <summary>
/// Backup &amp; Restore (Module 5). Reads a connected device's partition table (read-only), then:
///   • <b>Backup</b> — streams a chosen partition to an immutable image + SHA-256 sidecar
///     (<see cref="PartitionDumpEngine"/>), never writing to the device; and
///   • <b>Restore</b> — validates an image against the live partition (<see cref="PartitionRestoreEngine"/>)
///     and, only after a typed confirmation and with admin rights, writes it in place and verifies by
///     read-back. The destructive restore path has not been tested on real hardware and says so.
/// </summary>
public sealed class BackupRestoreViewModel : PageViewModel
{
    public BackupRestoreViewModel(AppServices s) : base(s, "Backup & Restore", "")
    {
        Group = "Backup & Restore";
        NavKey = "backupRestore";

        RefreshDisksCommand = new RelayCommand(() => _ = RefreshDisksAsync(), () => !IsBusy);
        ReadPartitionsCommand = new RelayCommand(() => _ = ReadPartitionsAsync(), () => !IsBusy && SelectedDisk is not null);

        BrowseDumpTargetCommand = new RelayCommand(BrowseDumpTarget);
        DumpCommand = new RelayCommand(() => _ = DumpAsync(), CanDump);

        BrowseRestoreImageCommand = new RelayCommand(BrowseRestoreImage);
        PreflightRestoreCommand = new RelayCommand(() => _ = RestoreAsync(DeviceWriteMode.Preflight), CanPreflightRestore);
        ExecuteRestoreCommand = new RelayCommand(() => _ = RestoreAsync(DeviceWriteMode.Execute), CanExecuteRestore);
    }

    public RelayCommand RefreshDisksCommand { get; }
    public RelayCommand ReadPartitionsCommand { get; }
    public RelayCommand BrowseDumpTargetCommand { get; }
    public RelayCommand DumpCommand { get; }
    public RelayCommand BrowseRestoreImageCommand { get; }
    public RelayCommand PreflightRestoreCommand { get; }
    public RelayCommand ExecuteRestoreCommand { get; }

    public int[] SectorSizes { get; } = { 512, 4096 };
    private int _sectorSize = 512;
    public int SectorSize { get => _sectorSize; set => SetProperty(ref _sectorSize, value); }

    public bool NeedsAdmin => !S.IsElevated;
    public bool IsElevated => S.IsElevated;

    // ---- Disks & partitions ----
    public ObservableCollection<PhysicalDiskInfo> Disks { get; } = new();

    private PhysicalDiskInfo? _selectedDisk;
    public PhysicalDiskInfo? SelectedDisk
    {
        get => _selectedDisk;
        set { if (SetProperty(ref _selectedDisk, value)) RaiseAll(); }
    }

    public ObservableCollection<PartitionChoice> Partitions { get; } = new();

    private PartitionChoice? _dumpPartition;
    public PartitionChoice? DumpPartition { get => _dumpPartition; set { if (SetProperty(ref _dumpPartition, value)) DumpCommand.RaiseCanExecuteChanged(); } }

    private PartitionChoice? _restorePartition;
    public PartitionChoice? RestorePartition
    {
        get => _restorePartition;
        set { if (SetProperty(ref _restorePartition, value)) { RaiseRestore(); OnPropertyChanged(nameof(RequiredRestoreToken)); } }
    }

    // ---- Backup ----
    private string _dumpTargetPath = "";
    public string DumpTargetPath { get => _dumpTargetPath; set { if (SetProperty(ref _dumpTargetPath, value)) DumpCommand.RaiseCanExecuteChanged(); } }

    private string _dumpResult = "";
    public string DumpResult { get => _dumpResult; private set => SetProperty(ref _dumpResult, value); }
    public bool HasDumpResult => !string.IsNullOrWhiteSpace(DumpResult);

    // ---- Restore ----
    private string _restoreImagePath = "";
    public string RestoreImagePath { get => _restoreImagePath; set { if (SetProperty(ref _restoreImagePath, value)) RaiseRestore(); } }

    private string _restoreToken = "";
    public string RestoreToken { get => _restoreToken; set { if (SetProperty(ref _restoreToken, value)) ExecuteRestoreCommand.RaiseCanExecuteChanged(); } }

    private string _restoreResult = "";
    public string RestoreResult { get => _restoreResult; private set => SetProperty(ref _restoreResult, value); }
    public bool HasRestoreResult => !string.IsNullOrWhiteSpace(RestoreResult);

    public string RequiredRestoreToken => (SelectedDisk is not null && RestorePartition is not null)
        ? PartitionRestoreEngine.RequiredConfirmationToken(SelectedDisk, RestorePartition.Name)
        : "";

    private string _error = "";
    public string Error { get => _error; private set => SetProperty(ref _error, value); }
    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    protected override async Task InitializeAsync() => await RefreshDisksAsync();

    // ---- Disk/partition reads ----
    private async Task RefreshDisksAsync()
    {
        if (IsBusy) return;
        IsBusy = true; RaiseAll(); Status = "Enumerating disks…";
        try
        {
            var keep = SelectedDisk?.Number;
            var disks = await S.Deployment.EnumerateDisksAsync();
            Disks.Clear();
            foreach (var d in disks) Disks.Add(d);
            SelectedDisk = Disks.FirstOrDefault(d => d.Number == keep) ?? Disks.FirstOrDefault();
            Status = $"{Disks.Count} disk(s) found.";
        }
        catch (Exception ex) { Status = "Disk enumeration failed: " + ex.Message; S.Log.Error("Backup", ex.Message); }
        finally { IsBusy = false; RaiseAll(); }
    }

    private async Task ReadPartitionsAsync()
    {
        var disk = SelectedDisk;
        if (disk is null || IsBusy) return;
        IsBusy = true; RaiseAll(); Status = "Reading partition table…";
        Error = ""; OnPropertyChanged(nameof(HasError));
        Partitions.Clear();
        try
        {
            var sector = SectorSize;
            var gpt = await Task.Run(() => PhysicalDiskReader.ReadGpt(disk.Number, sector));
            if (!gpt.IsValid)
            {
                Error = gpt.Error ?? "No readable GPT on the selected disk.";
                Status = "No GPT found.";
                return;
            }
            foreach (var p in gpt.Partitions.Where(p => !string.IsNullOrWhiteSpace(p.Name)))
                Partitions.Add(new PartitionChoice(p.Name, p.SizeBytes));
            DumpPartition = Partitions.FirstOrDefault();
            RestorePartition = Partitions.FirstOrDefault();
            Status = $"{Partitions.Count} partition(s) read from disk {disk.Number}.";
        }
        catch (Exception ex) { Error = ex.Message; Status = "Read failed."; S.Log.Error("Backup", ex.Message); }
        finally { OnPropertyChanged(nameof(HasError)); IsBusy = false; RaiseAll(); }
    }

    // ---- Backup (dump) ----
    private bool CanDump() => !IsBusy && SelectedDisk is not null && DumpPartition is not null && !string.IsNullOrWhiteSpace(DumpTargetPath);

    private void BrowseDumpTarget()
    {
        var name = DumpPartition is null ? "partition" : DumpPartition.Name;
        var dlg = new SaveFileDialog
        {
            Title = "Save partition dump (a new, immutable image)",
            Filter = "Partition image (*.img)|*.img|All files (*.*)|*.*",
            FileName = $"{name}.img",
            OverwritePrompt = true
        };
        if (dlg.ShowDialog() == true) DumpTargetPath = dlg.FileName;
    }

    private async Task DumpAsync()
    {
        if (!CanDump()) return;
        IsBusy = true; RaiseAll(); DumpResult = ""; OnPropertyChanged(nameof(HasDumpResult));
        Status = "Dumping partition…";
        var cfg = new PartitionDumpConfig
        {
            Disk = SelectedDisk, PartitionName = DumpPartition!.Name,
            OutputPath = DumpTargetPath, SectorSize = SectorSize
        };
        var progress = new Progress<FlashProgress>(p => SetProgress(p.Percent, $"{p.Stage} — {p.Percent}%"));
        try
        {
            var result = await S.PartitionDump.RunAsync(cfg, progress);
            DumpResult = result.Summary;
            Status = result.Ok ? "Dump complete." : "Dump failed.";
        }
        catch (Exception ex) { DumpResult = "Error: " + ex.Message; Status = "Dump failed."; S.Log.Error("Dump", ex.Message); }
        finally { OnPropertyChanged(nameof(HasDumpResult)); IsBusy = false; RaiseAll(); }
    }

    // ---- Restore ----
    private bool CanPreflightRestore() => !IsBusy && SelectedDisk is not null && RestorePartition is not null && !string.IsNullOrWhiteSpace(RestoreImagePath);
    private bool CanExecuteRestore() =>
        CanPreflightRestore() && S.IsElevated &&
        string.Equals(RestoreToken.Trim(), RequiredRestoreToken, StringComparison.Ordinal);

    private void BrowseRestoreImage()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select a partition image to restore (read-only source)",
            Filter = "Partition image (*.img;*.bin;*.raw)|*.img;*.bin;*.raw|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) RestoreImagePath = dlg.FileName;
    }

    private async Task RestoreAsync(DeviceWriteMode mode)
    {
        if (!CanPreflightRestore()) return;
        if (mode == DeviceWriteMode.Execute && !CanExecuteRestore()) return;
        IsBusy = true; RaiseAll(); RestoreResult = ""; OnPropertyChanged(nameof(HasRestoreResult));
        Status = mode == DeviceWriteMode.Preflight ? "Validating restore…" : "Restoring partition…";
        var cfg = new PartitionRestoreConfig
        {
            Disk = SelectedDisk, PartitionName = RestorePartition!.Name, ImagePath = RestoreImagePath,
            Mode = mode, Elevated = S.IsElevated, ConfirmationToken = RestoreToken, SectorSize = SectorSize
        };
        var progress = new Progress<FlashProgress>(p => SetProgress(p.Percent, $"{p.Stage} — {p.Percent}%"));
        try
        {
            var result = await S.PartitionRestore.RunAsync(cfg, progress);
            RestoreResult = result.Summary;
            Status = result.Ok ? (mode == DeviceWriteMode.Preflight ? "Pre-flight passed." : "Restore verified.") : "Restore not completed.";
        }
        catch (Exception ex) { RestoreResult = "Error: " + ex.Message; Status = "Restore failed."; S.Log.Error("Restore", ex.Message); }
        finally { OnPropertyChanged(nameof(HasRestoreResult)); IsBusy = false; RaiseAll(); }
    }

    private void RaiseAll()
    {
        RefreshDisksCommand.RaiseCanExecuteChanged();
        ReadPartitionsCommand.RaiseCanExecuteChanged();
        DumpCommand.RaiseCanExecuteChanged();
        RaiseRestore();
    }

    private void RaiseRestore()
    {
        PreflightRestoreCommand.RaiseCanExecuteChanged();
        ExecuteRestoreCommand.RaiseCanExecuteChanged();
    }
}
