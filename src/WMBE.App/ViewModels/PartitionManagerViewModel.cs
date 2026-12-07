using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Partition Manager (module 4) — read-only. Two sources:
///   • a full-disk image or GPT/partition dump (Stage A, always available), and
///   • a <em>connected</em> physical disk read live over the raw device (Stage B1) — e.g. a phone in
///     Mass Storage mode — which needs administrator rights.
/// Both go through <see cref="GptReader"/> + <see cref="GptAnalyzer"/> and are presented identically:
/// classified partitions with the boot-critical firmware flagged. Strictly read-only; it never writes.
/// </summary>
public sealed class PartitionManagerViewModel : PageViewModel
{
    public PartitionManagerViewModel(AppServices s) : base(s, "Partition Manager", "")
    {
        Group = "Partition Manager";
        NavKey = "partitions";

        BrowseCommand = new RelayCommand(Browse);
        ReadFileCommand = new RelayCommand(() => _ = ReadFileAsync(), () => !IsBusy && !string.IsNullOrWhiteSpace(ImagePath));
        RefreshDisksCommand = new RelayCommand(() => _ = RefreshDisksAsync(), () => !IsBusy);
        ReadDiskCommand = new RelayCommand(() => _ = ReadDiskAsync(), () => !IsBusy && SelectedDisk is not null);
    }

    public RelayCommand BrowseCommand { get; }
    public RelayCommand ReadFileCommand { get; }
    public RelayCommand RefreshDisksCommand { get; }
    public RelayCommand ReadDiskCommand { get; }

    public int[] SectorSizes { get; } = { 512, 4096 };

    private int _sectorSize = 512;
    public int SectorSize { get => _sectorSize; set => SetProperty(ref _sectorSize, value); }

    // ---- File source ----
    private string _imagePath = "";
    public string ImagePath
    {
        get => _imagePath;
        set { if (SetProperty(ref _imagePath, value)) ReadFileCommand.RaiseCanExecuteChanged(); }
    }

    // ---- Connected-disk source ----
    public ObservableCollection<PhysicalDiskInfo> Disks { get; } = new();

    private PhysicalDiskInfo? _selectedDisk;
    public PhysicalDiskInfo? SelectedDisk
    {
        get => _selectedDisk;
        set { if (SetProperty(ref _selectedDisk, value)) ReadDiskCommand.RaiseCanExecuteChanged(); }
    }

    /// <summary>Reading a raw physical disk needs admin; surfaced so the UI can warn up front.</summary>
    public bool NeedsAdmin => !S.IsElevated;

    // ---- Result ----
    public ObservableCollection<ClassifiedPartition> Partitions { get; } = new();

    private GptAnalysisResult? _analysis;
    public GptAnalysisResult? Analysis { get => _analysis; private set => SetProperty(ref _analysis, value); }
    public bool HasResult => Analysis is not null && Partitions.Count > 0;

    private string _layoutSummary = "Open a disk image/dump, or read a connected disk, to inspect its layout (read-only).";
    public string LayoutSummary { get => _layoutSummary; private set => SetProperty(ref _layoutSummary, value); }

    private string _details = "";
    public string Details { get => _details; private set => SetProperty(ref _details, value); }

    private string _error = "";
    public string Error { get => _error; private set => SetProperty(ref _error, value); }
    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    protected override async Task InitializeAsync() => await RefreshDisksAsync();

    private void Browse()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select a disk image or GPT/partition dump (read-only)",
            Filter = "Disk images (*.img;*.bin;*.raw;*.dd;*.vhd;*.dmp)|*.img;*.bin;*.raw;*.dd;*.vhd;*.dmp|All files (*.*)|*.*"
        };
        if (!string.IsNullOrWhiteSpace(ImagePath) && File.Exists(ImagePath))
            dlg.InitialDirectory = Path.GetDirectoryName(ImagePath);
        if (dlg.ShowDialog() == true) ImagePath = dlg.FileName;
    }

    private async Task RefreshDisksAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        AllCommandsChanged();
        Status = "Enumerating disks…";
        try
        {
            var keep = SelectedDisk?.Number;
            var disks = await S.Deployment.EnumerateDisksAsync();
            Disks.Clear();
            foreach (var d in disks) Disks.Add(d);
            SelectedDisk = Disks.FirstOrDefault(d => d.Number == keep) ?? Disks.FirstOrDefault();
            Status = $"{Disks.Count} disk(s) found.";
        }
        catch (Exception ex)
        {
            Status = "Disk enumeration failed: " + ex.Message;
            S.Log.Error("Partitions", ex.Message);
        }
        finally { IsBusy = false; AllCommandsChanged(); }
    }

    private async Task ReadFileAsync()
    {
        var path = ImagePath;
        var sector = SectorSize;
        await ReadAsync($"image “{Path.GetFileName(path)}”",
            () => GptReader.Read(path, sector));
    }

    private async Task ReadDiskAsync()
    {
        var disk = SelectedDisk;
        if (disk is null) return;
        var sector = SectorSize;
        await ReadAsync($"disk {disk.Number} ({disk.FriendlyName})",
            () => PhysicalDiskReader.ReadGpt(disk.Number, sector));
    }

    /// <summary>Shared read+present path for both the file and connected-disk sources.</summary>
    private async Task ReadAsync(string source, Func<GptLayout> read)
    {
        if (IsBusy) return;
        IsBusy = true;
        AllCommandsChanged();
        Status = "Reading GPT…";
        Error = "";
        OnPropertyChanged(nameof(HasError));
        Partitions.Clear();
        try
        {
            var (layout, analysis) = await Task.Run(() =>
            {
                var l = read();
                return (l, GptAnalyzer.Analyze(l));
            });

            if (!layout.IsValid)
            {
                Analysis = null;
                LayoutSummary = "No readable GPT.";
                Error = layout.Error ?? "No readable GPT was found.";
                Status = "No GPT found.";
                return;
            }

            Analysis = analysis;
            foreach (var p in analysis.Partitions) Partitions.Add(p);
            LayoutSummary = $"{analysis.Summary}  (source: {source})";
            Details =
                $"Disk GUID {layout.DiskGuid} · sector {layout.SectorSize} B · " +
                $"header CRC {(layout.HeaderCrcValid ? "OK" : "MISMATCH")} · " +
                $"entries CRC {(layout.EntriesCrcValid ? "OK" : "MISMATCH")}";
            Status = $"{Partitions.Count} partition(s) read.";
        }
        catch (Exception ex)
        {
            Analysis = null;
            Error = ex.Message;
            Status = "Read failed.";
            S.Log.Error("Partitions", ex.Message);
        }
        finally
        {
            OnPropertyChanged(nameof(HasResult));
            OnPropertyChanged(nameof(HasError));
            IsBusy = false;
            AllCommandsChanged();
        }
    }

    private void AllCommandsChanged()
    {
        ReadFileCommand.RaiseCanExecuteChanged();
        RefreshDisksCommand.RaiseCanExecuteChanged();
        ReadDiskCommand.RaiseCanExecuteChanged();
    }
}
