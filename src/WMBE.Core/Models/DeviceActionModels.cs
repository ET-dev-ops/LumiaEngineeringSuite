namespace Wmbe.Core.Models;

/// <summary>
/// An on-device or host-side action exposed by the Dual Boot / Advanced tabs. Several of these are
/// destructive and need a connected, unlocked phone in mass-storage mode plus LES's (not-yet-built)
/// on-device transport — those are surfaced as clearly disabled with a stated reason, never as fake
/// buttons that do nothing.
/// </summary>
public enum DeviceActionKind
{
    // Dual boot (need both OSes present on a connected phone)
    DualBootEnable,
    DualBootDisable,
    DualBootCheckStatus,
    // Advanced · misc (force variants skip the capability check)
    ForceDualBoot,
    ForceSingleBoot,
    CollectPhoneLogs,
    // Advanced · WOA partition maintenance
    WoaBackup,
    WoaRestore,
    // Advanced · host-side housekeeping
    DeleteDownloadedFolder
}

/// <summary>Whether an action is available right now, and if not, the plain-language reason.</summary>
public sealed class DeviceActionGate
{
    public DeviceActionKind Kind { get; init; }
    public string Label { get; init; } = "";
    public bool Enabled { get; init; }

    /// <summary>Why the action is disabled (empty when enabled). Always a real reason, never a stub.</summary>
    public string DisabledReason { get; init; } = "";

    /// <summary>True when the action, once available, erases or rewrites data on the device.</summary>
    public bool IsDestructive { get; init; }
}

/// <summary>The connection facts the gate needs to decide availability. Supplied by the caller/UI.</summary>
public sealed class DeviceActionContext
{
    /// <summary>A Lumia phone is connected and exposed as mass storage (its disk is readable/writable).</summary>
    public bool PhoneInMassStorage { get; init; }

    /// <summary>LES's on-device write transport is implemented and available (currently false — read-before-write staging).</summary>
    public bool OnDeviceTransportReady { get; init; }

    /// <summary>A local 'Downloaded' resources folder exists in the active workspace (host-side housekeeping).</summary>
    public bool DownloadedFolderExists { get; init; }
}
