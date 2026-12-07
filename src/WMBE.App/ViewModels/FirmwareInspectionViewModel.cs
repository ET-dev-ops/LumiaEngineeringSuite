using System.IO;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Firmware &amp; FFU inspection (module 3) — read-only Stage-A entry point. Opens a Full Flash Update
/// (.ffu) firmware file and reads its metadata with <see cref="FfuReader"/>: the signed-image
/// security header, chunk size, and the image manifest (platform IDs such as
/// "Microsoft.MSM8994.P6211", sector size, OS version). It never flashes, modifies, or overwrites
/// the firmware. Signature-chain verification and the binary write-descriptor tables are a later,
/// flash-time concern and are shown as sizes only rather than claimed as validated.
/// </summary>
public sealed class FirmwareInspectionViewModel : PageViewModel
{
    public FirmwareInspectionViewModel(AppServices s) : base(s, "Firmware & FFU", "")
    {
        Group = "Firmware & FFU";
        NavKey = "firmware";

        BrowseCommand = new RelayCommand(Browse);
        InspectCommand = new RelayCommand(() => _ = InspectAsync(), () => !IsBusy && !string.IsNullOrWhiteSpace(FfuPath));
    }

    public RelayCommand BrowseCommand { get; }
    public RelayCommand InspectCommand { get; }

    private string _ffuPath = "";
    public string FfuPath
    {
        get => _ffuPath;
        set { if (SetProperty(ref _ffuPath, value)) InspectCommand.RaiseCanExecuteChanged(); }
    }

    private FfuInfo? _info;
    public FfuInfo? Info { get => _info; private set => SetProperty(ref _info, value); }
    public bool HasInfo => Info is { IsFfu: true };

    private string _platformIds = "";
    public string PlatformIds { get => _platformIds; private set => SetProperty(ref _platformIds, value); }

    // ---- Device compatibility ----
    public IReadOnlyList<LumiaModelDescriptor> Models { get; } = LumiaModelCatalog.All;

    private LumiaModelDescriptor? _selectedModel = LumiaModelCatalog.Lumia950Xl;
    public LumiaModelDescriptor? SelectedModel
    {
        get => _selectedModel;
        set { if (SetProperty(ref _selectedModel, value)) CheckCompatibility(); }
    }

    private FfuCompatibilityResult? _compatibility;
    public FfuCompatibilityResult? Compatibility { get => _compatibility; private set => SetProperty(ref _compatibility, value); }
    public bool HasCompatibility => Compatibility is not null && HasInfo;

    private void CheckCompatibility()
    {
        if (Info is { IsFfu: true } && SelectedModel is not null)
            Compatibility = FfuCompatibilityChecker.Check(Info, SelectedModel);
        else
            Compatibility = null;
        OnPropertyChanged(nameof(HasCompatibility));
        OnPropertyChanged(nameof(FlashAllowed));
        OnPropertyChanged(nameof(FlashGateText));
        OnPropertyChanged(nameof(RequiredFlashToken));
    }

    // ---- Flash authorization (Module 3) ----
    // Flashing is gated by FfuFlashEngine.BuildPlan against a LIVE flash-mode readout of the phone. This
    // card shows what that gate will require, using the compatibility result above; it never flashes.

    /// <summary>True when the FFU is compatible with the selected model (the live readout must still agree).</summary>
    public bool FlashAllowed => Compatibility?.Result == FfuCompatibility.Compatible;

    public string FlashGateText => Compatibility?.Result switch
    {
        FfuCompatibility.Compatible =>
            "This FFU matches the selected model. On the device, LES first reads the phone in flash mode; the flash is allowed only if that readout identifies the same model.",
        FfuCompatibility.Incompatible =>
            "Blocked: this FFU is for a different SoC than the selected model. Flashing the wrong FFU bricks the phone.",
        null => "Inspect an FFU to see whether it may be flashed.",
        _ => "Blocked until compatibility is confirmed: the FFU manifest does not identify a matching platform."
    };

    public string RequiredFlashToken => SelectedModel is null ? "" : FfuFlashPlan.RequiredConfirmationToken(SelectedModel.Id);

    private string _error = "";
    public string Error { get => _error; private set => SetProperty(ref _error, value); }
    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    private void Browse()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select a Full Flash Update firmware file (read-only)",
            Filter = "FFU firmware (*.ffu)|*.ffu|All files (*.*)|*.*"
        };
        if (!string.IsNullOrWhiteSpace(FfuPath) && File.Exists(FfuPath))
            dlg.InitialDirectory = Path.GetDirectoryName(FfuPath);
        if (dlg.ShowDialog() == true) FfuPath = dlg.FileName;
    }

    private async Task InspectAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        InspectCommand.RaiseCanExecuteChanged();
        Status = "Reading FFU metadata…";
        Error = "";
        OnPropertyChanged(nameof(HasError));
        var path = FfuPath;
        try
        {
            var info = await Task.Run(() => FfuReader.Read(path));
            Info = info;

            if (!info.IsFfu)
            {
                PlatformIds = "";
                CheckCompatibility();
                Error = info.Error ?? "Not a recognizable FFU file.";
                Status = "Not an FFU.";
                return;
            }

            PlatformIds = info.PlatformIds.Count > 0 ? string.Join(", ", info.PlatformIds) : "(none found in manifest)";
            CheckCompatibility();
            Status = info.ImageHeaderFound
                ? "FFU metadata read."
                : "Signed FFU — image header not at the expected offset (older/variant layout); security facts only.";
        }
        catch (Exception ex)
        {
            Info = null;
            CheckCompatibility();
            Error = ex.Message;
            Status = "Read failed.";
            S.Log.Error("Firmware", ex.Message);
        }
        finally
        {
            OnPropertyChanged(nameof(HasInfo));
            OnPropertyChanged(nameof(HasError));
            IsBusy = false;
            InspectCommand.RaiseCanExecuteChanged();
        }
    }
}
