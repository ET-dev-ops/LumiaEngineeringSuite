namespace Wmbe.Core.Models;

/// <summary>Whether a particular operating system is present on the phone's storage. Evidence, not assumption.</summary>
public enum OsPresence
{
    Unknown = 0,
    Present,
    Absent
}

/// <summary>
/// Result of a dual-boot capability check — the LES equivalent of WOA Deployer's
/// <c>Phone.GetDualBootStatus()</c> → <c>DualBootStatus { CanDualBoot }</c>. Dual boot switches the
/// phone between Windows 10 Mobile and Windows-on-ARM; it needs <b>both</b> OSes installed. All fields
/// reflect observed evidence; <see cref="OsPresence.Unknown"/> means "not checked", never "absent".
/// </summary>
public sealed class DualBootStatus
{
    public OsPresence WindowsOnArm { get; init; } = OsPresence.Unknown;
    public OsPresence WindowsPhone { get; init; } = OsPresence.Unknown;

    /// <summary>Whether a Windows 10 Mobile boot entry exists in the BCD (part of an active dual-boot setup).</summary>
    public OsPresence MobileBootEntry { get; init; } = OsPresence.Unknown;

    /// <summary>True when both OSes are present, so dual boot can be set up or torn down.</summary>
    public bool CanDualBoot { get; init; }

    /// <summary>True when a dual-boot configuration appears to be active right now.</summary>
    public bool IsDualBootActive { get; init; }

    /// <summary>True once an actual status check has run (vs. the initial "not checked" state).</summary>
    public bool Checked { get; init; }

    public string Reason { get; init; } = "";

    public static DualBootStatus NotChecked() => new()
    {
        Reason = "Status not checked yet. Connect the phone in mass-storage mode and check status."
    };
}

/// <summary>The dual-boot change a plan describes.</summary>
public enum DualBootAction
{
    Enable,   // set up dual boot between Windows 10 Mobile and Windows-on-ARM
    Disable   // tear down dual boot, returning to single-boot (Windows-on-ARM only)
}

/// <summary>
/// A described, reviewable dual-boot plan: the ordered steps and the warnings the user must see before
/// anything touches the device. The plan is produced by pure logic and shown for review; execution is a
/// separate, device-gated step (not performed without a connected, unlocked phone).
/// </summary>
public sealed class DualBootPlan
{
    public DualBootAction Action { get; init; }
    public bool IsApplicable { get; init; }

    /// <summary>Why the plan can/can't be applied (e.g. which OS is missing).</summary>
    public string Rationale { get; init; } = "";

    public IReadOnlyList<string> Steps { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    /// <summary>True when the user should take a full backup before proceeding (always for enable).</summary>
    public bool RequiresBackupFirst { get; init; }
}
