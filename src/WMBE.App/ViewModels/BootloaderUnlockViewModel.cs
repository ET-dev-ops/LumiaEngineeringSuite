using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Bootloader &amp; Unlocking (Module 2) — the honest front-end for <see cref="BootloaderUnlockEngine"/>
/// and <see cref="RootAccessEngine"/>. It assesses whether a specific unit's unlock prerequisites are
/// met (identified model + a model-matched signed loader + matched patch definitions) and reports the
/// risks and recovery path. LES ships none of the unlock resources (they depend on a bootloader
/// vulnerability and signed, model/firmware-specific binaries), so when anything is missing the unlock
/// is <b>blocked, not attempted blind</b>. The destructive on-device unlock runs over the USB flash
/// transport, which is not yet hardware-verified; this page prepares and authorizes it and shows the
/// exact confirmation phrase, but never claims an unlock succeeded without on-device verification.
/// </summary>
public sealed class BootloaderUnlockViewModel : PageViewModel
{
    public BootloaderUnlockViewModel(AppServices s) : base(s, "Bootloader & Unlock", "")
    {
        Group = "Bootloader & Unlock";
        NavKey = "bootloaderUnlock";

        foreach (var m in LumiaModelCatalog.All) Models.Add(m);
        _selectedModel = LumiaModelCatalog.Lumia950Xl;

        BrowseLoaderCommand = new RelayCommand(BrowseLoader);
        BrowsePatchesCommand = new RelayCommand(BrowsePatches);
        AssessCommand = new RelayCommand(Assess, () => SelectedModel is not null);
    }

    public ObservableCollection<LumiaModelDescriptor> Models { get; } = new();

    private LumiaModelDescriptor? _selectedModel;
    public LumiaModelDescriptor? SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (!SetProperty(ref _selectedModel, value)) return;
            AssessCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(RequiredUnlockToken));
            Report = null; OnPropertyChanged(nameof(HasReport));
        }
    }

    /// <summary>Whether a phone is currently readable in flash mode. Without a live readout this is a
    /// user-asserted precondition; the real readout happens on the connected device.</summary>
    private bool _deviceInFlashMode;
    public bool DeviceInFlashMode
    {
        get => _deviceInFlashMode;
        set => SetProperty(ref _deviceInFlashMode, value);
    }

    private string _loaderPath = "";
    public string LoaderPath { get => _loaderPath; set => SetProperty(ref _loaderPath, value); }

    private string _patchesPath = "";
    public string PatchesPath { get => _patchesPath; set => SetProperty(ref _patchesPath, value); }

    public RelayCommand BrowseLoaderCommand { get; }
    public RelayCommand BrowsePatchesCommand { get; }
    public RelayCommand AssessCommand { get; }

    private UnlockRequirementsReport? _report;
    public UnlockRequirementsReport? Report { get => _report; private set => SetProperty(ref _report, value); }
    public bool HasReport => Report is not null;

    public ObservableCollection<string> Satisfied { get; } = new();
    public ObservableCollection<string> Missing { get; } = new();
    public ObservableCollection<string> Risks { get; } = new();
    public ObservableCollection<string> Recovery { get; } = new();

    public string RequiredUnlockToken => SelectedModel is null
        ? ""
        : UnlockRunResult.RequiredConfirmationToken(SelectedModel.Id);

    private void BrowseLoader()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select the model-matched signed unlock/engineering loader (read-only)",
            Filter = "Loader / boot images (*.bin;*.mbn;*.ffu;*.img)|*.bin;*.mbn;*.ffu;*.img|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) LoaderPath = dlg.FileName;
    }

    private void BrowsePatches()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select the model/firmware-matched patch definitions (read-only)",
            Filter = "Patch definitions (*.json;*.xml;*.txt)|*.json;*.xml;*.txt|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) PatchesPath = dlg.FileName;
    }

    private void Assess()
    {
        if (SelectedModel is null) return;

        var device = new FlashDeviceInfo
        {
            Ok = DeviceInFlashMode,
            Error = DeviceInFlashMode ? null : "No phone asserted to be in flash mode.",
            GuessedModel = DeviceInFlashMode ? SelectedModel.Id : LumiaModelId.Unknown,
            ProductCode = DeviceInFlashMode ? SelectedModel.ProductCodes.FirstOrDefault() : null
        };

        var resources = new UnlockResourceSet
        {
            LoaderPath = string.IsNullOrWhiteSpace(LoaderPath) ? null : LoaderPath,
            PatchDefinitionsPath = string.IsNullOrWhiteSpace(PatchesPath) ? null : PatchesPath,
            // LES ships no validator for third-party loaders, so validation is never asserted here — the
            // report will correctly list it as a missing prerequisite.
            LoaderValidated = false
        };

        var report = BootloaderUnlockEngine.AssessRequirements(device, resources);
        Report = report;

        Fill(Satisfied, report.Satisfied);
        Fill(Missing, report.Missing);
        Fill(Risks, report.Risks);
        Fill(Recovery, report.Recovery);

        OnPropertyChanged(nameof(HasReport));
        Status = report.Summary;
        S.Log.Info("Unlock", report.CanProceed
            ? "Unlock prerequisites satisfied (still gated by on-device verification)."
            : $"Unlock blocked — {report.Missing.Count} prerequisite(s) missing.");
    }

    private static void Fill(ObservableCollection<string> target, IEnumerable<string> source)
    {
        target.Clear();
        foreach (var s in source) target.Add(s);
    }
}
