using System.Collections.ObjectModel;
using Wmbe.App.Mvvm;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Phone Info (WPinternals' "Info" page): the connected phone(s) as LES's app-wide detection sees them,
/// what the phone's flash app reports (platform, eMMC, firmware, bootloader security), and the boot
/// controls: interrupt boot, read product code, boot Windows. Updates by itself whenever a phone is
/// plugged in, removed or changes mode. Nothing here writes to the phone's storage.
/// </summary>
public sealed class DeviceManagementViewModel : PageViewModel
{
    private CancellationTokenSource? _interruptCts;

    public DeviceManagementViewModel(AppServices s) : base(s, "Phone Info", "")
    {
        DetectCommand = new RelayCommand(() => _ = RescanAsync(), () => !IsBusy);
        OpenProfileCommand = new RelayCommand(() => S.NavigateToKey?.Invoke("lumiaProfile"));
        InterruptBootCommand = new RelayCommand(() => _ = InterruptBootAsync(), () => !IsBusy && S.Phone.Count <= 1);
        CancelInterruptCommand = new RelayCommand(() => _interruptCts?.Cancel(), () => IsWaiting);
        ReadProductCommand = new RelayCommand(() => _ = ReadProductAsync(), () => !IsBusy && FlashInfo?.App == LumiaUefiApp.FlashApp);
        ContinueCommand = new RelayCommand(() => _ = ContinueAsync(), () => !IsBusy && S.Phone.FlashPhone is not null);
        S.Phone.Changed += Apply;
        Apply();
    }

    public RelayCommand DetectCommand { get; }
    public RelayCommand OpenProfileCommand { get; }
    public RelayCommand InterruptBootCommand { get; }
    public RelayCommand CancelInterruptCommand { get; }
    public RelayCommand ReadProductCommand { get; }
    public RelayCommand ContinueCommand { get; }

    public ObservableCollection<ConnectedPhone> Phones { get; } = new();
    public ObservableCollection<DetectedDevice> Devices { get; } = new();

    public bool HasPhones => Phones.Count > 0;
    public bool HasDevices => Devices.Count > 0;

    private string _summary = "Looking for a phone…";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    private string _guidance = "";
    public string Guidance { get => _guidance; private set => SetProperty(ref _guidance, value); }

    private string _warnings = "";
    public string Warnings { get => _warnings; private set => SetProperty(ref _warnings, value); }
    public bool HasWarnings => !string.IsNullOrWhiteSpace(Warnings);

    // ---- flash-mode details (from the flash app's info query)

    private LumiaUefiInfo? _flashInfo;
    public LumiaUefiInfo? FlashInfo { get => _flashInfo; private set { SetProperty(ref _flashInfo, value); OnPropertyChanged(nameof(HasFlashInfo)); OnPropertyChanged(nameof(EmmcText)); OnPropertyChanged(nameof(SecurityDetail)); } }
    public bool HasFlashInfo => FlashInfo is { Ok: true };

    public string EmmcText => FlashInfo?.EmmcBytes is long b ? $"{b / 1_000_000_000.0:0.00} GB ({FlashInfo.EmmcSectors:N0} sectors)" : "—";

    public string SecurityDetail => FlashInfo?.Security is not { } s ? "" :
        $"Platform secure boot {OnOff(s.PlatformSecureBoot)} · Secure FFU {OnOff(s.SecureFfu)} · UEFI secure boot {OnOff(s.UefiSecureBoot)} · " +
        $"JTAG {(s.JtagDisabled ? "disabled" : "enabled")} · RDC {(s.RdcPresent ? "present" : "none")} · Authenticated {(s.Authenticated ? "yes" : "no")}";

    private static string OnOff(bool b) => b ? "on" : "off";

    // ---- boot control state

    private bool _isWaiting;
    public bool IsWaiting { get => _isWaiting; private set { SetProperty(ref _isWaiting, value); CancelInterruptCommand.RaiseCanExecuteChanged(); } }

    private string _actionText = "";
    public string ActionText { get => _actionText; private set { SetProperty(ref _actionText, value); OnPropertyChanged(nameof(HasActionText)); } }
    public bool HasActionText => ActionText.Length > 0;

    private bool? _actionOk;
    /// <summary>True/false after an action finished (colours the result line); null while idle or waiting.</summary>
    public bool? ActionOk { get => _actionOk; private set => SetProperty(ref _actionOk, value); }

    private void Apply()
    {
        Phones.Clear();
        foreach (var p in S.Phone.Phones) Phones.Add(p);
        Devices.Clear();
        if (S.Phone.LastDetection is { } d)
            foreach (var dev in d.Devices) Devices.Add(dev);

        FlashInfo = S.Phone.FlashPhone?.Uefi;
        Summary = S.Phone.Count switch
        {
            0 => "No Lumia connected",
            1 => $"{S.Phone.Primary!.Headline} — {S.Phone.Primary.ModeText}",
            _ => $"{S.Phone.Count} phones connected"
        };
        Guidance = BuildGuidance();
        Warnings = string.Join(Environment.NewLine, S.Phone.LastDetection?.Warnings ?? new List<string>());
        Status = "LES re-checks automatically whenever USB devices change.";
        OnPropertyChanged(nameof(HasPhones));
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(HasWarnings));
        RaiseCommands();
    }

    private void RaiseCommands()
    {
        DetectCommand.RaiseCanExecuteChanged();
        InterruptBootCommand.RaiseCanExecuteChanged();
        CancelInterruptCommand.RaiseCanExecuteChanged();
        ReadProductCommand.RaiseCanExecuteChanged();
        ContinueCommand.RaiseCanExecuteChanged();
    }

    private string BuildGuidance()
    {
        if (S.Phone.Count == 0)
            return "Connect the phone by USB. To start it in flash mode: arm Interrupt boot below and restart the phone, or with the phone off hold Volume Up while plugging it in.";
        if (S.Phone.Count > 1)
            return "More than one phone is connected. Pages that write to a phone will ask you to pick one; recovery and the boot controls need just one connected.";
        var p = S.Phone.Primary!;
        return p.Mode switch
        {
            LumiaConnectionMode.Normal => "Windows 10 Mobile is running. To get to flash mode, arm Interrupt boot and restart the phone. Deployment needs mass-storage mode (unlocked bootloader).",
            LumiaConnectionMode.MassStorage => "The phone's storage is open to the PC. This is the mode Windows deployment and partition backup use.",
            LumiaConnectionMode.Flash when p.Uefi?.App == LumiaUefiApp.BootManager =>
                "The phone's boot manager is up — it's on its way into Windows. Arm Interrupt boot to stop it in flash mode.",
            LumiaConnectionMode.Flash when p.HasUefi =>
                "The phone is in flash mode. LES read its platform and security state from the flash app. Read product code gets the RM code; Boot Windows leaves flash mode.",
            LumiaConnectionMode.Flash =>
                "The phone is in flash mode (bootloader). LES couldn't query its flash app yet — close WPinternals or WDRT if they're open, then Re-scan.",
            LumiaConnectionMode.EmergencyDownload => "The phone is in Qualcomm emergency mode (9008) — it's bricked. Open Recover a Bricked Phone.",
            _ => "The phone's mode couldn't be determined from its USB identity."
        };
    }

    protected override Task InitializeAsync() => RescanAsync();

    private async Task RescanAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        RaiseCommands();
        try { await S.Phone.RefreshAsync(); Apply(); }
        finally
        {
            IsBusy = false;
            RaiseCommands();
        }
    }

    // ---- boot controls

    private async Task InterruptBootAsync()
    {
        if (IsBusy) return;
        IsBusy = true; IsWaiting = true; ActionOk = null; RaiseCommands();
        _interruptCts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<string>(t => ActionText = t);
            ActionText = "Waiting for the phone's boot manager. Restart the phone now (Settings → Restart, or hold Power + Volume Down for about 10 s).";
            var r = await S.Phone.InterruptBootAsync(progress, _interruptCts.Token);
            ActionOk = r.Ok;
            ActionText = r.Message;
        }
        catch (OperationCanceledException) { ActionOk = null; ActionText = "Interrupt boot cancelled."; }
        catch (Exception ex) { ActionOk = false; ActionText = "Interrupt boot failed: " + ex.Message; S.Log.Error("Phone", ex.ToString()); }
        finally
        {
            _interruptCts.Dispose(); _interruptCts = null;
            IsWaiting = false; IsBusy = false;
            Apply();
        }
    }

    private async Task ReadProductAsync()
    {
        if (IsBusy) return;
        IsBusy = true; ActionOk = null; RaiseCommands();
        ActionText = "Switching to the phone-info app, reading product type and code, switching back to flash mode…";
        try
        {
            var r = await S.Phone.ReadProductAsync();
            ActionOk = r.Ok;
            ActionText = r.Ok
                ? $"Product type {r.ProductType}, product code {r.ProductCode ?? "—"}" + (r.Note is null ? "." : $". {r.Note}")
                : "Couldn't read the product code: " + r.Error;
        }
        catch (Exception ex) { ActionOk = false; ActionText = "Product read failed: " + ex.Message; S.Log.Error("Phone", ex.ToString()); }
        finally { IsBusy = false; Apply(); }
    }

    private async Task ContinueAsync()
    {
        if (IsBusy) return;
        IsBusy = true; ActionOk = null; RaiseCommands();
        ActionText = "Asking the phone to boot Windows…";
        try
        {
            var r = await S.Phone.ContinueToWindowsAsync();
            ActionOk = r.Ok;
            ActionText = r.Message;
        }
        catch (Exception ex) { ActionOk = false; ActionText = "Couldn't leave flash mode: " + ex.Message; S.Log.Error("Phone", ex.ToString()); }
        finally { IsBusy = false; Apply(); }
    }
}
