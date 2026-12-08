using System.Text.RegularExpressions;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Detects connected Lumia / Windows Phone / Qualcomm-EDL devices by enumerating the host's PnP
/// tree (Win32_PnPEntity) and classifying each candidate's vendor and connection mode from its
/// USB VID/PID and device-name signatures. Strictly read-only: it observes device identity only
/// and never flashes, erases or changes any device. Classification is heuristic evidence, not a
/// guarantee of device state, and that uncertainty is surfaced to the user.
/// </summary>
public sealed class DeviceDetectionEngine
{
    private readonly PowerShellRunner _ps;
    private readonly IActivityLog _log;

    public DeviceDetectionEngine(PowerShellRunner ps, IActivityLog log)
    {
        _ps = ps;
        _log = log;
    }

    private sealed class PnpDto
    {
        public string? Name { get; set; }
        public string? DeviceID { get; set; }
        public string? Manufacturer { get; set; }
        public string? Status { get; set; }
    }

    /// <summary>Enumerates PnP devices and returns only those relevant to Lumia engineering.</summary>
    public async Task<DeviceDetectionResult> DetectAsync(CancellationToken ct = default, bool quiet = false)
    {
        var result = new DeviceDetectionResult();
        if (!quiet) _log.Info("Devices", "Enumerating PnP devices…");

        // Fast path: SetupAPI (tens of ms). Fallback: CIM through PowerShell (seconds).
        List<PnpDto>? dtos = null;
        var native = await Task.Run(Devices.PnpEnumerator.EnumeratePresent, ct).ConfigureAwait(false);
        if (native is not null)
            dtos = native.Select(e => new PnpDto { Name = e.Name, DeviceID = e.InstanceId, Status = "OK" }).ToList();

        if (dtos is null)
        {
            try
            {
                dtos = await _ps.QueryListAsync<PnpDto>(
                    "Get-CimInstance Win32_PnPEntity | Select-Object Name,DeviceID,Manufacturer,Status",
                    depth: 2, timeout: TimeSpan.FromMinutes(2), ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result.Warnings.Add("Device enumeration failed: " + ex.Message);
                _log.Error("Devices", ex.Message);
                return result;
            }
        }

        foreach (var d in dtos)
        {
            ct.ThrowIfCancellationRequested();
            var id = d.DeviceID ?? "";
            var name = d.Name ?? "";
            if (!IsLumiaRelated(id, name)) continue;

            var (vid, pid) = ParseVidPid(id);
            result.Devices.Add(new DetectedDevice
            {
                Name = string.IsNullOrWhiteSpace(name) ? "(unnamed device)" : name,
                InstanceId = id,
                Vid = vid,
                Pid = pid,
                Vendor = ClassifyVendor(id),
                Mode = ClassifyMode(id, name),
                Status = d.Status
            });
        }

        result.Guidance = BuildGuidance(result);
        if (!quiet) _log.Info("Devices", $"{result.DeviceCount} Lumia-related device(s); EDL={result.AnyEdl}; flash={result.AnyFlash}.");
        return result;
    }

    private static string BuildGuidance(DeviceDetectionResult r)
    {
        if (r.DeviceCount == 0)
            return "No Lumia / Windows Phone / Qualcomm-EDL device detected. Connect the phone by USB. "
                 + "If it is powered off, hold Volume-Down while plugging in to enter flash mode.";
        if (r.AnyEdl)
            return "A Qualcomm 9008 (emergency download) device is present. Confirm it is your Lumia before any "
                 + "recovery action — a 9008 device is low-level and not self-identifying.";
        if (r.AnyFlash)
            return "A device is in UEFI flash mode — ready for bootloader-level operations.";
        return "Device detected in a normal/booted state. For flashing or deployment, boot it into flash mode first.";
    }

    // ----------------------------------------------------------------------------------
    // Pure classification (no I/O) — unit-testable.
    // ----------------------------------------------------------------------------------

    private static readonly Regex VidRx = new(@"VID_([0-9A-Fa-f]{4})", RegexOptions.Compiled);
    private static readonly Regex PidRx = new(@"PID_([0-9A-Fa-f]{4})", RegexOptions.Compiled);

    /// <summary>Extracts the 4-hex VID and PID (upper-case) from a USB device instance id, if present.</summary>
    public static (string? Vid, string? Pid) ParseVidPid(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return (null, null);
        var vid = VidRx.Match(deviceId);
        var pid = PidRx.Match(deviceId);
        return (vid.Success ? vid.Groups[1].Value.ToUpperInvariant() : null,
                pid.Success ? pid.Groups[1].Value.ToUpperInvariant() : null);
    }

    /// <summary>Maps the USB VID to a known phone vendor.</summary>
    public static DeviceVendor ClassifyVendor(string deviceId)
    {
        var (vid, _) = ParseVidPid(deviceId);
        return vid switch
        {
            "0421" => DeviceVendor.Nokia,
            "045E" => DeviceVendor.Microsoft,
            "05C6" => DeviceVendor.Qualcomm,
            _ => DeviceVendor.Unknown
        };
    }

    /// <summary>
    /// Returns true when a PnP entry looks like a Lumia / Windows Phone or a Qualcomm EDL target.
    /// The Microsoft VID (0x045E) covers much non-phone hardware, so it alone is not enough — a
    /// phone name or an EDL/flash signature is required.
    /// </summary>
    public static bool IsLumiaRelated(string deviceId, string name)
    {
        var n = (name ?? "").ToLowerInvariant();
        var id = (deviceId ?? "").ToUpperInvariant();

        if (n.Contains("lumia") || n.Contains("windows phone")) return true;
        if (n.Contains("qdloader") || id.Contains("VID_05C6")) return true;      // Qualcomm EDL
        if (id.Contains("VID_045E&PID_0A02") || id.Contains("VID_045E&PID_0A00")) return true; // Lumia flash / normal
        if (id.Contains("VID_0421")) return true;                                 // Nokia
        if (n.Contains("msft phone") || n.Contains("mtp") && n.Contains("phone")) return true;
        return false;
    }

    /// <summary>
    /// Best-effort connection-mode classification from device id + name. Returns <see cref="LumiaConnectionMode.Unknown"/>
    /// when nothing matches, rather than guessing.
    /// </summary>
    public static LumiaConnectionMode ClassifyMode(string deviceId, string name)
    {
        var n = (name ?? "").ToLowerInvariant();
        var id = (deviceId ?? "").ToUpperInvariant();

        // Emergency download (EDL): Qualcomm HS-USB QDLoader 9008.
        if (n.Contains("qdloader") || n.Contains("9008") || id.Contains("PID_9008") || id.Contains("VID_05C6"))
            return LumiaConnectionMode.EmergencyDownload;

        // Mass-storage mode (deployment working surface).
        if (n.Contains("mmc stor") || n.Contains("mass storage") || id.StartsWith("USBSTOR"))
            return LumiaConnectionMode.MassStorage;

        // Lumia USB product IDs are more reliable than names: 0A02 = UEFI flash mode ("Lumia BootMgr"),
        // 0A00 = booted Windows 10 Mobile (MTP). Verified on a Lumia 950 on 2026-12-07.
        if (id.Contains("VID_045E&PID_0A02")) return LumiaConnectionMode.Flash;
        if (id.Contains("VID_045E&PID_0A00")) return LumiaConnectionMode.Normal;

        // UEFI flash mode.
        if (n.Contains("uefi") || n.Contains("flash") || n.Contains("bootmgr"))
            return LumiaConnectionMode.Flash;

        // Booted OS exposed over MTP.
        if (n.Contains("lumia") || n.Contains("windows phone") || n.Contains("mtp"))
            return LumiaConnectionMode.Normal;

        return LumiaConnectionMode.Unknown;
    }
}
