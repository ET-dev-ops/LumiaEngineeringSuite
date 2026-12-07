using System.Diagnostics;
using Wmbe.Core.Devices;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Talks to a Lumia's UEFI boot manager / flash app / phone-info app over the "Lumia BootMgr" USB
/// interface, like WPinternals' Info page and its "interrupt boot". Read-only queries and mode switches
/// only (see <see cref="LumiaUefiProtocol.AllowedCommands"/>).
///
/// <para>One action at a time: a gate serialises every USB exchange, and nothing is sent while thor2,
/// WPinternals or WDRT run, or while <see cref="Suspended"/> is set (Recovery Center sets it for the
/// whole of a thor2 run, so LES never opens the phone between thor2's stages).</para>
///
/// <para>Mode switches are reported as done only once the phone answers from the new app.</para>
/// </summary>
public sealed class LumiaUefiEngine
{
    private readonly IActivityLog _log;
    private readonly Func<(IUsbDevice? Device, string Error)> _open;
    private readonly Func<bool> _present;
    private readonly Func<IEnumerable<string>> _processes;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Polling interval while waiting for the boot manager to appear.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(120);
    /// <summary>How long to wait for the phone to answer from a new app after a switch.</summary>
    public TimeSpan SwitchSettle { get; set; } = TimeSpan.FromSeconds(12);

    public LumiaUefiEngine(IActivityLog log,
        Func<(IUsbDevice? Device, string Error)>? open = null,
        Func<bool>? present = null,
        Func<IEnumerable<string>>? runningProcesses = null)
    {
        _log = log;
        _open = open ?? OpenWinUsb;
        _present = present ?? (() => WinUsbDevice.IsInterfacePresent(LumiaUefiProtocol.InterfaceGuid));
        _processes = runningProcesses ?? (() => Process.GetProcesses().Select(p => { try { return p.ProcessName; } catch { return ""; } }));
    }

    private static (IUsbDevice?, string) OpenWinUsb()
        => WinUsbDevice.TryOpen(LumiaUefiProtocol.InterfaceGuid, null, out var d, out var err) ? (d, "") : (null, err);

    /// <summary>Set while another part of LES (a thor2 run) owns the phone. Nothing is sent while it is.</summary>
    public bool Suspended { get; set; }

    /// <summary>True while an action holds the phone (e.g. interrupt boot is waiting).</summary>
    public bool IsBusy => _gate.CurrentCount == 0;

    /// <summary>Why LES won't talk to the phone right now, or null.</summary>
    public string? Blocker()
    {
        if (Suspended) return "A recovery run is using the phone.";
        var running = _processes().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, b) in RecoveryPlanner.BlockingProcesses)
            if (running.Contains(name)) return b.Problem + " LES won't talk to the phone while it is.";
        return null;
    }

    private (LumiaUefiSession? Session, string Error) Connect()
    {
        var (dev, err) = _open();
        return dev is null ? (null, err) : (new LumiaUefiSession(dev), "");
    }

    // ------------------------------------------------------------------ info

    /// <summary>
    /// Sends the info query (and, in the flash app, reads the firmware version). Read-only. With
    /// <paramref name="skipIfBusy"/> it returns null instead of waiting when another action holds the phone.
    /// </summary>
    public async Task<LumiaUefiInfo?> ReadInfoAsync(bool skipIfBusy = false, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(skipIfBusy ? 0 : Timeout.Infinite, ct)) return null;
        try
        {
            if (Blocker() is { } why) return skipIfBusy ? null : new LumiaUefiInfo { Error = why };
            return await Task.Run(() =>
            {
                var (s, err) = Connect();
                if (s is null) return new LumiaUefiInfo { Error = "Couldn't open the phone's USB interface: " + err };
                using (s)
                {
                    var info = s.QueryInfo();
                    if (info.Ok && info.App == LumiaUefiApp.FlashApp) info.FirmwareVersion = s.ReadFirmwareVersion();
                    _log.Info("Phone", info.Ok ? "UEFI info: " + info.Summary : "UEFI info query failed: " + info.Error);
                    if (info.OtherSubblocks.Count > 0)
                        _log.Info("Phone", "Undecoded info subblocks: " + string.Join(", ", info.OtherSubblocks.Select(b => $"0x{b:X2}")));
                    return info;
                }
            }, ct);
        }
        finally { _gate.Release(); }
    }

    // ------------------------------------------------------------------ product type / code

    /// <summary>
    /// Reads product type (RM-xxxx) and product code. In flash mode this switches the phone to its
    /// phone-info app, reads TYPE and CTR, and switches back to the flash app, as WPinternals does.
    /// </summary>
    public async Task<LumiaProductReadout> ReadProductAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (Blocker() is { } why) return new LumiaProductReadout { Error = why };

            var start = await QueryAsync(ct);
            if (!start.Ok) return new LumiaProductReadout { Error = start.Error };
            if (start.App == LumiaUefiApp.BootManager)
                return new LumiaProductReadout { Error = "The phone is in its boot manager. Stop it in flash mode first (Interrupt boot)." };

            bool switched = false;
            var current = start;
            if (start.App == LumiaUefiApp.FlashApp)
            {
                _log.Info("Phone", "Switching to the phone-info app to read product type and code.");
                var (ok, err) = await SwitchAsync(LumiaUefiProtocol.SwitchToPhoneInfoApp, ct);
                if (!ok) return new LumiaProductReadout { Error = err };
                var info = await WaitForAppAsync(LumiaUefiApp.PhoneInfoApp, ct);
                if (info is null)
                    return new LumiaProductReadout { Error = "The phone didn't answer from its phone-info app. Check it's still in flash mode, then try again." };
                current = info;
                switched = true;
            }

            var readout = await Task.Run(() =>
            {
                var (s, err) = Connect();
                if (s is null) return new LumiaProductReadout { Error = err };
                using (s) return s.ReadProduct(current.ProtocolMajor);
            }, ct);

            if (switched)
            {
                var (ok, err) = await SwitchAsync(LumiaUefiProtocol.SwitchToFlashApp, ct);
                var back = ok ? await WaitForAppAsync(LumiaUefiApp.FlashApp, ct) : null;
                if (back is null)
                    readout.Note = "The phone didn't confirm it's back in the flash app" + (err is null ? "." : $": {err}") +
                                   " If it starts booting, let it; otherwise restart it.";
            }

            _log.Info("Phone", readout.Ok
                ? $"Phone-info app: product type {readout.ProductType}, product code {readout.ProductCode ?? "—"}."
                : "Product read failed: " + readout.Error);
            return readout;
        }
        finally { _gate.Release(); }
    }

    // ------------------------------------------------------------------ interrupt boot

    /// <summary>
    /// Waits up to <paramref name="window"/> for the phone's boot manager to appear on USB (it does for a
    /// moment on every boot), then tells it to start the flash app instead of Windows. Done only when the
    /// phone answers from the flash app.
    /// </summary>
    public async Task<LumiaBootActionResult> InterruptBootAsync(TimeSpan window, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (Blocker() is { } why) return new LumiaBootActionResult { Message = why };
            _log.Info("Phone", "Interrupt boot armed: waiting for the boot manager.");
            progress?.Report("Waiting for the phone's boot manager. Restart the phone now.");

            var deadline = DateTime.UtcNow + window;
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (Suspended) return new LumiaBootActionResult { Message = "Stopped: a recovery run started." };

                if (_present())
                {
                    var info = await QueryAsync(ct);
                    if (info.Ok)
                    {
                        switch (info.App)
                        {
                            case LumiaUefiApp.FlashApp:
                                _log.Info("Phone", "Interrupt boot: the phone is already in flash mode.");
                                return new LumiaBootActionResult { Ok = true, Info = info, Message = "The phone is in flash mode." };

                            case LumiaUefiApp.BootManager:
                            case LumiaUefiApp.PhoneInfoApp:
                                progress?.Report($"Caught the {info.AppText.ToLowerInvariant()}. Switching to flash mode…");
                                _log.Info("Phone", $"Interrupt boot: caught the {info.AppText} ({info.VersionText}); sending the switch to the flash app.");
                                var (ok, err) = await SwitchAsync(LumiaUefiProtocol.SwitchToFlashApp, ct);
                                if (!ok) return new LumiaBootActionResult { Info = info, Message = "The phone refused to switch: " + err };
                                var flash = await WaitForAppAsync(LumiaUefiApp.FlashApp, ct);
                                if (flash is null)
                                    return new LumiaBootActionResult { Info = info, Message =
                                        "Sent the switch, but the phone didn't answer from flash mode. It may have carried on booting." };
                                _log.Info("Phone", "Interrupt boot: the phone answered from the flash app.");
                                return new LumiaBootActionResult { Ok = true, Info = flash, Message = "Boot interrupted: the phone is in flash mode." };
                        }
                    }
                    // Present but not answering yet (still enumerating): keep trying until the window closes.
                }
                await Task.Delay(PollInterval, ct);
            }
            return new LumiaBootActionResult { Message = "The boot manager didn't appear. Restart the phone with the USB cable connected and try again." };
        }
        finally { _gate.Release(); }
    }

    // ------------------------------------------------------------------ leave flash mode

    /// <summary>
    /// Lets the phone boot Windows: the boot manager or phone-info app is told to continue booting, the
    /// flash app gets the extended switch to Windows. Done only when the phone has left the interface.
    /// </summary>
    public async Task<LumiaBootActionResult> ContinueToWindowsAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (Blocker() is { } why) return new LumiaBootActionResult { Message = why };
            var info = await QueryAsync(ct);
            if (!info.Ok) return new LumiaBootActionResult { Message = info.Error ?? "The phone didn't answer." };

            if (info.App == LumiaUefiApp.FlashApp)
            {
                if (info.ProtocolMajor < 2)
                    return new LumiaBootActionResult { Info = info, Message =
                        $"This flash app ({info.VersionText}) doesn't take the switch LES uses. Hold Power for 10 seconds to restart the phone." };
                var (ok, err) = await SwitchAsync(LumiaUefiProtocol.SwitchToWindows, ct);
                if (!ok) return new LumiaBootActionResult { Info = info, Message = "The phone refused: " + err };
            }
            else
            {
                await Task.Run(() =>
                {
                    var (s, _) = Connect();
                    if (s is null) return;
                    using (s) { try { s.ContinueBooting(); } catch (UsbTransferException) { } }
                }, ct);
            }

            _log.Info("Phone", $"Asked the {info.AppText} to boot Windows; waiting for it to leave flash mode.");
            var until = DateTime.UtcNow + SwitchSettle;
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(PollInterval * 3, ct);
                if (!_present())
                    return new LumiaBootActionResult { Ok = true, Info = info, Message = "The phone left flash mode and is booting." };
            }
            return new LumiaBootActionResult { Info = info, Message = "The phone is still in flash mode. Hold Power for 10 seconds to restart it." };
        }
        finally { _gate.Release(); }
    }

    // ------------------------------------------------------------------ helpers (called inside the gate)

    private Task<LumiaUefiInfo> QueryAsync(CancellationToken ct) => Task.Run(() =>
    {
        var (s, err) = Connect();
        if (s is null) return new LumiaUefiInfo { Error = "Couldn't open the phone's USB interface: " + err };
        using (s) { s.TimeoutMs = 1500; return s.QueryInfo(); }
    }, ct);

    private Task<(bool Ok, string? Error)> SwitchAsync(string command, CancellationToken ct) => Task.Run(() =>
    {
        var (s, err) = Connect();
        if (s is null) return (false, (string?)("Couldn't open the phone's USB interface: " + err));
        using (s) return s.Switch(command);
    }, ct);

    /// <summary>Polls the info query until the phone answers from <paramref name="app"/>, or the settle time runs out.</summary>
    private async Task<LumiaUefiInfo?> WaitForAppAsync(LumiaUefiApp app, CancellationToken ct)
    {
        var until = DateTime.UtcNow + SwitchSettle;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(PollInterval * 3, ct);
            if (!_present()) continue;
            var info = await QueryAsync(ct);
            if (info.Ok && info.App == app) return info;
        }
        return null;
    }
}
