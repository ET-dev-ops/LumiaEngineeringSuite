using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.Services;

/// <summary>
/// App-wide phone detection, like WPinternals: LES re-scans whenever Windows reports a USB change
/// (WM_DEVICECHANGE), so every page and the sidebar always know which Lumia is connected and in which
/// mode. The model comes from the phone itself where possible: USB name when Windows 10 Mobile runs,
/// product.dat in mass-storage mode, and in flash mode the flash app's info query (read-only, the same
/// query WPinternals sends on every arrival). Mode switches happen only when the user clicks for them.
/// </summary>
public sealed class PhoneMonitor : ObservableObject
{
    private const int WM_DEVICECHANGE = 0x0219;
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(900);

    private readonly AppServices _s;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly DispatcherTimer _debounce;
    private bool _pending;

    // product.dat results per phone disk, kept while the same disk stays connected.
    private readonly Dictionary<string, LumiaProductInfo> _identityCache = new();

    // Flash-mode answers per USB instance, kept while that phone stays in flash mode.
    private readonly Dictionary<string, LumiaUefiInfo> _uefiCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LumiaProductReadout> _productCache = new(StringComparer.OrdinalIgnoreCase);

    public PhoneMonitor(AppServices s)
    {
        _s = s;
        _debounce = new DispatcherTimer { Interval = Debounce };
        _debounce.Tick += (_, _) => { _debounce.Stop(); _ = RefreshAsync(); };
    }

    public ObservableCollection<ConnectedPhone> Phones { get; } = new();

    /// <summary>Phone disks (internal storage in mass-storage mode) from the last scan.</summary>
    public IReadOnlyList<PhysicalDiskInfo> PhoneDisks { get; private set; } = Array.Empty<PhysicalDiskInfo>();

    /// <summary>product.dat identity per phone disk number, from the last scan.</summary>
    public IReadOnlyDictionary<int, LumiaProductInfo> DiskIdentities { get; private set; } = new Dictionary<int, LumiaProductInfo>();

    public DeviceDetectionResult? LastDetection { get; private set; }

    public int Count => Phones.Count;
    public bool HasPhone => Phones.Count > 0;
    public bool HasSeveral => Phones.Count > 1;
    public ConnectedPhone? Primary => Phones.Count == 1 ? Phones[0] : null;
    public bool IsEmergency => Phones.Any(p => p.Mode == LumiaConnectionMode.EmergencyDownload);

    /// <summary>The model of the connected phone when exactly one phone is connected and it named its model.</summary>
    public LumiaModelDescriptor? ConfirmedModel => Primary is { ModelConfirmed: true } p ? p.Model : null;

    public string Headline => Phones.Count switch
    {
        0 => "No phone connected",
        1 => Phones[0].Headline,
        _ => $"{Phones.Count} phones connected"
    };

    public string Subline => Phones.Count switch
    {
        0 => _scanned ? "Connect a Lumia by USB" : "Looking for a phone…",
        1 => Phones[0].ModeText + (Phones[0].DiskNumber is int d ? $" · Disk {d}" : ""),
        _ => string.Join(" · ", Phones.Select(p => p.Model?.FriendlyName.Replace("Microsoft ", "") ?? p.ModeText))
    };

    private bool _scanned;
    private bool _isScanning;
    public bool IsScanning { get => _isScanning; private set => SetProperty(ref _isScanning, value); }

    /// <summary>Raised on the UI thread after every scan that changed what's connected.</summary>
    public event Action? Changed;

    /// <summary>Hooks USB arrival/removal for the window and runs the first scan.</summary>
    public void Attach(Window window)
    {
        void Hook()
        {
            var src = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
            src?.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg == WM_DEVICECHANGE) RequestRefresh();
                return IntPtr.Zero;
            });
        }
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Hook();
        else window.SourceInitialized += (_, _) => Hook();
        if (string.IsNullOrEmpty(_s.Config.LastPhoneRm) && RmSeenByWindows() is { } rm) _s.Config.LastPhoneRm = rm;
        _ = RefreshAsync();
    }

    /// <summary>
    /// The RM code Windows recorded for a Lumia that ran Windows 10 Mobile on this PC before (its USB
    /// device names, e.g. "Lumia 950 (RM-1104)", stay in the registry). Only used when there's exactly one.
    /// </summary>
    private static string? RmSeenByWindows()
    {
        try
        {
            using var usb = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (usb is null) return null;
            var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dev in usb.GetSubKeyNames().Where(n => n.StartsWith("VID_045E&PID_0A00", StringComparison.OrdinalIgnoreCase)))
            {
                using var dk = usb.OpenSubKey(dev);
                if (dk is null) continue;
                foreach (var inst in dk.GetSubKeyNames())
                {
                    using var ik = dk.OpenSubKey(inst);
                    if (LumiaPhoneIdentity.FindRmCode(ik?.GetValue("FriendlyName") as string) is { } rm
                        && LumiaModelCatalog.ByProductCode(rm) is not null) codes.Add(rm);
                }
            }
            return codes.Count == 1 ? codes.First() : null;
        }
        catch { return null; }
    }

    /// <summary>Schedules a re-scan (USB events arrive in bursts, so they're coalesced).</summary>
    public void RequestRefresh()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    public async Task RefreshAsync()
    {
        if (!await _gate.WaitAsync(0)) { _pending = true; return; }
        try
        {
            do
            {
                _pending = false;
                IsScanning = true;
                await ScanOnceAsync();
            } while (_pending);
        }
        catch (Exception ex)
        {
            _s.Log.Warn("Phone", "Phone scan failed: " + ex.Message);
        }
        finally
        {
            IsScanning = false;
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ flash-mode actions

    /// <summary>The single phone in flash mode (or its boot manager), if exactly one is connected.</summary>
    public ConnectedPhone? FlashPhone => Phones.Count(p => p.Mode == LumiaConnectionMode.Flash) == 1
        ? Phones.First(p => p.Mode == LumiaConnectionMode.Flash) : null;

    /// <summary>Waits for the boot manager and stops the boot in flash mode (WPinternals' "interrupt boot").</summary>
    public async Task<LumiaBootActionResult> InterruptBootAsync(IProgress<string>? progress, CancellationToken ct)
    {
        try { return await _s.LumiaUefi.InterruptBootAsync(TimeSpan.FromMinutes(3), progress, ct); }
        finally { await ForgetFlashAnswersAndRescanAsync(); }
    }

    /// <summary>Reads product type and code through the phone-info app, and keeps them for this connection.</summary>
    public async Task<LumiaProductReadout> ReadProductAsync(CancellationToken ct = default)
    {
        var instance = FlashPhone?.InstanceId;
        var readout = await _s.LumiaUefi.ReadProductAsync(ct);
        _uefiCache.Clear(); // the app may have changed
        if (readout.Ok && instance is not null) _productCache[instance] = readout;
        await RefreshAsync();
        return readout;
    }

    public async Task<LumiaBootActionResult> ContinueToWindowsAsync(CancellationToken ct = default)
    {
        try { return await _s.LumiaUefi.ContinueToWindowsAsync(ct); }
        finally { await ForgetFlashAnswersAndRescanAsync(); }
    }

    private Task ForgetFlashAnswersAndRescanAsync()
    {
        _uefiCache.Clear();
        _productCache.Clear();
        _lastSignature = "";
        return RefreshAsync();
    }

    private string _lastSignature = "";

    private async Task ScanOnceAsync()
    {
        var detection = await _s.DeviceDetection.DetectAsync(quiet: true);
        var phones = LumiaPhoneIdentity.BuildPhones(detection.Devices);

        // Mass-storage phones: find their disks and read product.dat (needs admin for a raw read).
        var disks = new List<PhysicalDiskInfo>();
        var identities = new Dictionary<int, LumiaProductInfo>();
        var storagePhones = phones.Where(p => p.Mode == LumiaConnectionMode.MassStorage).ToList();
        if (storagePhones.Count > 0)
        {
            if (!_s.IsElevated)
            {
                foreach (var p in storagePhones)
                    p.ModelNote = "Run LES as administrator so it can read the phone's model from its storage.";
            }
            else
            {
                try
                {
                    disks = (await _s.Deployment.EnumerateDisksAsync())
                        .Where(d => d.Safety == DiskSafety.PhoneInternalStorage).OrderBy(d => d.Number).ToList();
                }
                catch (Exception ex) { _s.Log.Warn("Phone", "Couldn't list disks: " + ex.Message); }

                foreach (var d in disks)
                {
                    var key = $"{d.Number}:{d.SizeBytes}";
                    if (!_identityCache.TryGetValue(key, out var info))
                    {
                        info = await Task.Run(() => LumiaPhoneIdentity.ReadFromDisk(d.Number));
                        if (info.Ok) _identityCache[key] = info; // only cache successes; retry failures next scan
                        _s.Log.Info("Phone", info.Ok
                            ? $"Disk {d.Number}: product.dat says {info.RmCode} ({info.Model!.FriendlyName})."
                            : $"Disk {d.Number}: couldn't identify the phone — {info.Error}");
                    }
                    identities[d.Number] = info;
                }

                // Pair phones with disks. With one of each the pairing is certain; with several, by order.
                for (int i = 0; i < storagePhones.Count && i < disks.Count; i++)
                {
                    var p = storagePhones[i];
                    p.DiskNumber = disks[i].Number;
                    var info = identities[disks[i].Number];
                    if (info.Ok)
                    {
                        p.Model = info.Model; p.RmCode = info.RmCode; p.ProductCode = info.ProductCode;
                        p.DualSim = info.DualSim; p.ModelSource = PhoneModelSource.ProductDat;
                    }
                    else p.ModelNote = info.Error;
                }
            }
        }

        // Flash-mode phones: ask the UEFI app what it is (info query + firmware version; read-only).
        // The interface is opened by GUID, so with two flash-mode phones LES can't tell which answered.
        var flashPhones = phones.Where(p => p.Mode == LumiaConnectionMode.Flash).ToList();
        foreach (var gone in _uefiCache.Keys.Concat(_productCache.Keys)
                     .Where(k => !flashPhones.Any(p => p.InstanceId.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            _uefiCache.Remove(gone);
            _productCache.Remove(gone);
        }
        if (flashPhones.Count == 1)
        {
            var p = flashPhones[0];
            if (!_uefiCache.TryGetValue(p.InstanceId, out var info))
            {
                info = await _s.LumiaUefi.ReadInfoAsync(skipIfBusy: true);
                if (info is { Ok: true }) _uefiCache[p.InstanceId] = info;
            }
            _productCache.TryGetValue(p.InstanceId, out var product);
            LumiaPhoneIdentity.ApplyUefi(p, info, product);
        }
        else if (flashPhones.Count > 1)
            foreach (var p in flashPhones) p.ModelNote = "Two phones are in flash mode. Connect one at a time to read either.";

        // Remember a confirmed model; offer it as a hint where the mode can't name one.
        var confirmed = phones.Where(p => p.ModelConfirmed).Select(p => p.RmCode).Distinct().ToList();
        if (confirmed.Count == 1 && confirmed[0] is { } rm && rm != _s.Config.LastPhoneRm) _s.Config.LastPhoneRm = rm;
        LumiaPhoneIdentity.ApplyLastSeen(phones, _s.Config.LastPhoneRm);

        var signature = string.Join("|", phones.Select(p => $"{p.InstanceId}/{p.Mode}/{p.RmCode}/{p.ModelSource}/{p.DiskNumber}/{p.Uefi?.App}/{p.ProductCode}"));
        _scanned = true;
        LastDetection = detection;
        PhoneDisks = disks;
        DiskIdentities = identities;

        if (signature == _lastSignature) { OnPropertyChanged(nameof(Subline)); return; }
        if (_lastSignature.Length > 0 || phones.Count > 0)
            _s.Log.Info("Phone", phones.Count == 0 ? "No phone connected."
                : string.Join("; ", phones.Select(p => $"{p.Headline} — {p.ModeText}")));
        _lastSignature = signature;

        Phones.Clear();
        foreach (var p in phones) Phones.Add(p);
        foreach (var n in new[] { nameof(Count), nameof(HasPhone), nameof(HasSeveral), nameof(Primary), nameof(IsEmergency),
                                  nameof(ConfirmedModel), nameof(Headline), nameof(Subline) })
            OnPropertyChanged(n);
        Changed?.Invoke();
    }
}
