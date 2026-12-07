using System.Collections.ObjectModel;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Lumia Device Management (module Card 1). Detects connected Lumia / Windows Phone / Qualcomm-EDL
/// devices from the host PnP tree and reports each device's vendor and connection mode. Strictly
/// read-only — it never flashes, erases or changes a device; it only observes identity so the user
/// can confirm the right device before any action elsewhere.
/// </summary>
public sealed class DeviceManagementViewModel : PageViewModel
{
    public DeviceManagementViewModel(AppServices s) : base(s, "Lumia Device Management", "")
    {
        Group = "Device Management";
        NavKey = "devices";

        DetectCommand = new RelayCommand(() => _ = DetectAsync(), () => !IsBusy);
        OpenProfileCommand = new RelayCommand(() => S.NavigateToKey?.Invoke("lumiaProfile"));
        ConfirmModelCommand = new RelayCommand(ConfirmModel, () => SelectedModel is not null);

        foreach (var m in LumiaModelCatalog.All) ModelCandidates.Add(m);
        SelectedModel = ModelCandidates.FirstOrDefault();
        ApplyIdentification(DeviceIdentityEngine.Identify(Array.Empty<ModelEvidence>()));
    }

    public RelayCommand DetectCommand { get; }
    public RelayCommand OpenProfileCommand { get; }
    public RelayCommand ConfirmModelCommand { get; }

    public ObservableCollection<DetectedDevice> Devices { get; } = new();

    // ---- Model identification (950 vs 950 XL) ----
    public ObservableCollection<LumiaModelDescriptor> ModelCandidates { get; } = new();

    private LumiaModelDescriptor? _selectedModel;
    public LumiaModelDescriptor? SelectedModel
    {
        get => _selectedModel;
        set { if (SetProperty(ref _selectedModel, value)) ConfirmModelCommand.RaiseCanExecuteChanged(); }
    }

    public ObservableCollection<string> IdentificationReasons { get; } = new();

    private string _identificationSummary = "";
    public string IdentificationSummary { get => _identificationSummary; private set => SetProperty(ref _identificationSummary, value); }

    private string _identificationConfidence = "";
    public string IdentificationConfidence { get => _identificationConfidence; private set => SetProperty(ref _identificationConfidence, value); }

    private bool _modelIdentified;
    public bool ModelIdentified { get => _modelIdentified; private set => SetProperty(ref _modelIdentified, value); }

    private void ApplyIdentification(ModelIdentification id)
    {
        IdentificationSummary = id.Summary;
        IdentificationConfidence = id.ConfidenceText;
        ModelIdentified = id.IsIdentified;
        IdentificationReasons.Clear();
        foreach (var r in id.Reasons) IdentificationReasons.Add(r);
        if (id.Model is not null)
            SelectedModel = ModelCandidates.FirstOrDefault(m => m.Id == id.Model.Id) ?? SelectedModel;
    }

    private void ConfirmModel()
    {
        if (SelectedModel is null) return;
        ApplyIdentification(DeviceIdentityEngine.FromUserSelection(SelectedModel.Id));
        Status = $"Model set to {SelectedModel.FriendlyName}.";
    }

    private bool _hasRun;
    public bool HasRun { get => _hasRun; private set => SetProperty(ref _hasRun, value); }

    public bool HasDevices => Devices.Count > 0;

    private string _guidance = "Click Detect to scan for connected Lumia devices. Nothing is changed on any device — detection is read-only.";
    public string Guidance { get => _guidance; private set => SetProperty(ref _guidance, value); }

    private string _summary = "";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    private string _warnings = "";
    public string Warnings { get => _warnings; private set => SetProperty(ref _warnings, value); }
    public bool HasWarnings => !string.IsNullOrWhiteSpace(Warnings);

    protected override async Task InitializeAsync() => await DetectAsync();

    private async Task DetectAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        DetectCommand.RaiseCanExecuteChanged();
        Status = "Scanning devices…";
        Devices.Clear();

        try
        {
            var result = await S.DeviceDetection.DetectAsync();
            foreach (var d in result.Devices) Devices.Add(d);

            // Attempt model identification from the detected devices' USB descriptors. On Lumia this
            // narrows the vendor only (950 and 950 XL share USB IDs), so the honest result is "pick the
            // model manually" — the user confirms below, which the deployment then uses.
            var evidence = result.Devices
                .Where(d => d.Vendor is DeviceVendor.Nokia or DeviceVendor.Microsoft)
                .Select(d => ModelEvidence.UsbDescriptor(d.InstanceId))
                .ToList();
            if (evidence.Count > 0)
                ApplyIdentification(DeviceIdentityEngine.Identify(evidence));

            Guidance = result.Guidance ?? "";
            Warnings = string.Join(Environment.NewLine, result.Warnings);
            Summary = result.DeviceCount == 0
                ? "No Lumia-related device detected."
                : $"{result.DeviceCount} device(s) detected"
                  + (result.AnyEdl ? " · includes a 9008 (EDL) device" : result.AnyFlash ? " · includes a flash-mode device" : "");

            HasRun = true;
            OnPropertyChanged(nameof(HasDevices));
            OnPropertyChanged(nameof(HasWarnings));
            Status = "Scan complete.";
        }
        catch (Exception ex)
        {
            Warnings = "Detection failed: " + ex.Message;
            OnPropertyChanged(nameof(HasWarnings));
            Status = "Error.";
            S.Log.Error("Devices", ex.Message);
        }
        finally
        {
            IsBusy = false;
            DetectCommand.RaiseCanExecuteChanged();
        }
    }
}
