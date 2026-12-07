namespace Wmbe.Core.Models;

/// <summary>
/// Connection mode of a Lumia / Windows Phone device as inferred from its PnP identity.
/// This is a best-effort classification from USB VID/PID and device-name signatures — it is
/// reported as evidence, never as a guarantee of device state.
/// </summary>
public enum LumiaConnectionMode
{
    Unknown,
    Normal,            // Booted OS, exposed over MTP (Windows Phone / Windows 10 Mobile running).
    MassStorage,       // Mass-storage / MMC storage mode (e.g. "MSFT Phone MMC Stor").
    Flash,             // UEFI flash mode (bootloader-level flashing).
    EmergencyDownload  // Qualcomm HS-USB QDLoader 9008 (EDL) — low-level recovery.
}

/// <summary>USB vendor behind a detected device.</summary>
public enum DeviceVendor { Unknown, Nokia, Microsoft, Qualcomm }

/// <summary>A single detected PnP device that is relevant to Lumia engineering.</summary>
public sealed class DetectedDevice
{
    public string Name { get; set; } = "";
    public string InstanceId { get; set; } = "";
    public string? Vid { get; set; }
    public string? Pid { get; set; }
    public DeviceVendor Vendor { get; set; }
    public LumiaConnectionMode Mode { get; set; }
    public string? Status { get; set; }

    public string VendorText => Vendor switch
    {
        DeviceVendor.Nokia => "Nokia (0x0421)",
        DeviceVendor.Microsoft => "Microsoft (0x045E)",
        DeviceVendor.Qualcomm => "Qualcomm (0x05C6)",
        _ => "Unknown"
    };

    public string ModeText => Mode switch
    {
        LumiaConnectionMode.Normal => "Normal (OS / MTP)",
        LumiaConnectionMode.MassStorage => "Mass storage",
        LumiaConnectionMode.Flash => "Flash (UEFI)",
        LumiaConnectionMode.EmergencyDownload => "Emergency download (9008)",
        _ => "Unknown"
    };

    public string VidPidText =>
        Vid is null && Pid is null ? "—" : $"VID_{Vid ?? "????"} PID_{Pid ?? "????"}";
}

/// <summary>Result of a device-detection pass over the host's PnP tree.</summary>
public sealed class DeviceDetectionResult
{
    public List<DetectedDevice> Devices { get; } = new();
    public List<string> Warnings { get; } = new();
    public string? Guidance { get; set; }

    public int DeviceCount => Devices.Count;
    public bool AnyEdl => Devices.Any(d => d.Mode == LumiaConnectionMode.EmergencyDownload);
    public bool AnyFlash => Devices.Any(d => d.Mode == LumiaConnectionMode.Flash);
}
