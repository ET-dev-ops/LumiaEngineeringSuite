namespace Wmbe.Core.Models;

/// <summary>Live status of a single hardware component on the target device (Section 5).</summary>
public sealed class HardwareComponentStatus
{
    public int Priority { get; set; }
    public string Component { get; set; } = "";
    public HardwareState State { get; set; } = HardwareState.Unknown;
    public string Notes { get; set; } = "";
    /// <summary>Driver package(s) believed to back this component, once associated.</summary>
    public List<string> RelatedDrivers { get; set; } = new();
}

/// <summary>
/// A target-device hardware profile. The first target is the Lumia 950 XL, but the model is
/// generic so other Windows-on-ARM devices can be added later.
/// </summary>
public sealed class DeviceProfile
{
    public string Id { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public TargetArchitecture Architecture { get; set; } = TargetArchitecture.Arm64;
    public string Soc { get; set; } = "";
    public double RamGb { get; set; }
    public double StorageGb { get; set; }
    public string Display { get; set; } = "";
    public string Notes { get; set; } = "";

    /// <summary>Ordered hardware bring-up checklist (boot first, cellular last).</summary>
    public List<HardwareComponentStatus> HardwareChecklist { get; set; } = new();
}

/// <summary>Built-in device profiles.</summary>
public static class DeviceProfiles
{
    /// <summary>
    /// Microsoft Lumia 950 XL (RM-1085/RM-1116). Values from the project brief.
    /// Hardware states default to Unknown — WMBE tracks the real state as it is established;
    /// nothing is assumed working.
    /// </summary>
    public static DeviceProfile Lumia950Xl() => new()
    {
        Id = "lumia-950-xl",
        DeviceName = "Microsoft Lumia 950 XL",
        Architecture = TargetArchitecture.Arm64,
        Soc = "Qualcomm Snapdragon 810 (MSM8994)",
        RamGb = 3,
        StorageGb = 32,
        Display = "5.7\" AMOLED, 2560×1440 (QHD)",
        Notes = "First WMBE target. WOA hardware support is incomplete; each component's real state is tracked, not assumed.",
        HardwareChecklist = new()
        {
            new() { Priority = 1,  Component = "Boot",                  State = HardwareState.Unknown },
            new() { Priority = 2,  Component = "Display",               State = HardwareState.Unknown },
            new() { Priority = 3,  Component = "Touchscreen",           State = HardwareState.Unknown },
            new() { Priority = 4,  Component = "GPU (Adreno 430)",      State = HardwareState.Unknown },
            new() { Priority = 5,  Component = "Power management",      State = HardwareState.Unknown },
            new() { Priority = 6,  Component = "Battery",               State = HardwareState.Unknown },
            new() { Priority = 7,  Component = "Wi-Fi",                 State = HardwareState.Unknown },
            new() { Priority = 8,  Component = "Bluetooth",             State = HardwareState.Unknown },
            new() { Priority = 9,  Component = "Audio",                 State = HardwareState.Unknown },
            new() { Priority = 10, Component = "USB",                   State = HardwareState.Unknown },
            new() { Priority = 11, Component = "Camera",                State = HardwareState.Unknown },
            new() { Priority = 12, Component = "Sensors",               State = HardwareState.Unknown },
            new() { Priority = 13, Component = "Cellular modem",        State = HardwareState.Unknown },
        }
    };

    /// <summary>Microsoft Lumia 950 (RM-1104/RM-1105/RM-1118). Same checklist; nothing assumed working.</summary>
    public static DeviceProfile Lumia950() => new()
    {
        Id = "lumia-950",
        DeviceName = "Microsoft Lumia 950",
        Architecture = TargetArchitecture.Arm64,
        Soc = "Qualcomm Snapdragon 808 (MSM8992)",
        RamGb = 3,
        StorageGb = 32,
        Display = "5.2\" AMOLED, 2560×1440 (QHD)",
        Notes = "WOA hardware support is incomplete; each component's real state is tracked, not assumed.",
        HardwareChecklist = Lumia950Xl().HardwareChecklist
            .Select(h => new HardwareComponentStatus
            {
                Priority = h.Priority,
                Component = h.Component == "GPU (Adreno 430)" ? "GPU (Adreno 418)" : h.Component,
                State = HardwareState.Unknown
            }).ToList()
    };

    /// <summary>The profile for a catalogued model.</summary>
    public static DeviceProfile For(LumiaModelId id) => id == LumiaModelId.Lumia950 ? Lumia950() : Lumia950Xl();
}
