using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Devices;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Flash Firmware (Module 3) — flashes a signed FFU to a Lumia that is <b>already in flash mode</b>,
/// natively over the flash-app USB protocol (<c>NOKXFS</c>), with no external tool: no thor2, no
/// WPinternals. This is a <b>signed</b> flash (no exploit, no signature bypass) — exactly what thor2 and
/// WPinternals do — so it does not require an unlocked bootloader, but the FFU must be signed for the
/// connected phone. Pre-flight is read-only (device identity + FFU↔model compatibility); the flash itself
/// is gated on admin and a typed token and verified by a post-flash readout.
///
/// <para><b>Not hardware-tested.</b> The native write path has never run against a real phone; the framing
/// is reconstructed from WPinternals' documented byte layout. It cannot recover an EDL (9008) brick — that
/// still needs the Recovery Center (thor2's emergency programmer). Treat the FFU as read-only.</para>
/// </summary>
public sealed class FlashFirmwareViewModel : PageViewModel
{
    private CancellationTokenSource? _cts;

    public FlashFirmwareViewModel(AppServices s) : base(s, "Flash Firmware", "")
    {
        Group = "Platform";
        NavKey = "flashFirmware";

        BrowseFfuCommand = new RelayCommand(BrowseFfu, () => !IsBusy);
        PreflightCommand = new AsyncRelayCommand(PreflightAsync, () => !IsBusy && File.Exists(FfuPath));
        FlashCommand = new AsyncRelayCommand(FlashAsync, CanFlash);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy && _cts is not null);
    }

    public RelayCommand BrowseFfuCommand { get; }
    public AsyncRelayCommand PreflightCommand { get; }
    public AsyncRelayCommand FlashCommand { get; }
    public RelayCommand CancelCommand { get; }

    public bool IsElevated => S.IsElevated;

    private string _ffuPath = "";
    public string FfuPath { get => _ffuPath; set { if (SetProperty(ref _ffuPath, value)) { Plan = null; RaiseCans(); } } }

    private FfuFlashPlan? _plan;
    public FfuFlashPlan? Plan
    {
        get => _plan;
        private set
        {
            SetProperty(ref _plan, value);
            OnPropertyChanged(nameof(HasPlan));
            OnPropertyChanged(nameof(PlanOk));
            OnPropertyChanged(nameof(PlanMessage));
            OnPropertyChanged(nameof(RequiredToken));
            RaiseCans();
        }
    }
    public bool HasPlan => Plan is not null;
    public bool PlanOk => Plan is { Ok: true };
    public string PlanMessage => Plan?.Message ?? "";
    public string RequiredToken => Plan is { Ok: true } p ? FfuFlashPlan.RequiredConfirmationToken(p.DeviceModel) : "";

    public ObservableCollection<string> Reasons { get; } = new();

    private string _token = "";
    public string Token { get => _token; set { if (SetProperty(ref _token, value)) RaiseCans(); } }

    private FfuFlashResult? _result;
    public FfuFlashResult? Result
    {
        get => _result;
        private set { SetProperty(ref _result, value); OnPropertyChanged(nameof(HasResult)); OnPropertyChanged(nameof(ResultOk)); }
    }
    public bool HasResult => Result is not null;
    public bool ResultOk => Result is { Ok: true };

    private bool CanFlash() =>
        !IsBusy && S.IsElevated && Plan is { Ok: true } &&
        string.Equals(Token.Trim(), RequiredToken, StringComparison.Ordinal);

    private void RaiseCans()
    {
        BrowseFfuCommand.RaiseCanExecuteChanged();
        PreflightCommand.RaiseCanExecuteChanged();
        FlashCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
    }

    private void BrowseFfu()
    {
        var dlg = new OpenFileDialog { Title = "Choose the signed FFU to flash", Filter = "Full Flash Update (*.ffu)|*.ffu|All files (*.*)|*.*" };
        if (dlg.ShowDialog() == true) FfuPath = dlg.FileName;
    }

    /// <summary>Read-only pre-flight: read the connected phone, read the FFU, and check they match.</summary>
    private async Task PreflightAsync()
    {
        if (IsBusy || !File.Exists(FfuPath)) return;
        IsBusy = true; Result = null; Plan = null; Reasons.Clear(); RaiseCans();
        Status = "Reading the phone and the FFU…";
        try
        {
            if (S.LumiaUefi.Blocker() is { } why) { Status = why; return; }

            var plan = await WithSuspendedPollerAsync(() => Task.Run(() =>
            {
                var (protocol, device, err) = S.OpenFlashProtocol();
                if (protocol is null) return new FfuFlashPlan { Message = "Couldn't open the phone's flash interface: " + err };
                using (device)
                {
                    var info = protocol.ReadDeviceInfo();
                    var ffu = FfuReader.Read(FfuPath);
                    return FfuFlashEngine.BuildPlan(ffu, info);
                }
            }));

            Plan = plan;
            foreach (var r in plan.Reasons) Reasons.Add(r);
            Status = plan.Ok ? "Pre-flight passed." : "Pre-flight blocked the flash.";
        }
        catch (Exception ex) { Status = "Pre-flight failed: " + ex.Message; S.Log.Error("Flash", ex.ToString()); }
        finally { IsBusy = false; RaiseCans(); }
    }

    private async Task FlashAsync()
    {
        if (!CanFlash()) return;
        IsBusy = true; Result = null; RaiseCans();
        _cts = new CancellationTokenSource();
        Status = "Flashing — do not unplug the phone or close LES.";
        var progress = new Progress<FlashProgress>(p =>
        {
            if (p.TotalBytes > 0) SetProgress(p.Percent, $"{p.Stage}: {p.Percent}%");
        });
        try
        {
            if (S.LumiaUefi.Blocker() is { } why) { Status = why; return; }

            var result = await WithSuspendedPollerAsync(() => Task.Run(async () =>
            {
                var (protocol, device, err) = S.OpenFlashProtocol();
                if (protocol is null) return new FfuFlashResult { Summary = "Couldn't open the phone's flash interface: " + err };
                using (device)
                {
                    var cfg = new FfuFlashConfig { FfuPath = FfuPath, Mode = DeviceWriteMode.Execute, ConfirmationToken = Token.Trim() };
                    return await S.FfuFlash.RunAsync(protocol, cfg, progress, _cts!.Token);
                }
            }));

            Result = result;
            Status = result.Ok
                ? result.Summary + " This native flash path is not hardware-tested — confirm the phone boots before relying on it."
                : result.Summary;
            S.Log.Info("Flash", "Native FFU flash: " + result.Summary);
        }
        catch (OperationCanceledException) { Status = "Cancelled."; }
        catch (Exception ex) { Status = "Flash failed: " + ex.Message; S.Log.Error("Flash", ex.ToString()); }
        finally
        {
            ResetProgress();
            _cts?.Dispose(); _cts = null;
            IsBusy = false; Token = ""; RaiseCans();
        }
    }

    /// <summary>
    /// Suspends the read-only flash-mode poller for the duration of <paramref name="work"/> so it doesn't
    /// contend for the USB handle, waiting briefly for any in-flight read to let go first.
    /// </summary>
    private async Task<T> WithSuspendedPollerAsync<T>(Func<Task<T>> work)
    {
        S.LumiaUefi.Suspended = true;
        for (int i = 0; i < 50 && S.LumiaUefi.IsBusy; i++) await Task.Delay(100);
        try { return await work(); }
        finally { S.LumiaUefi.Suspended = false; }
    }
}
