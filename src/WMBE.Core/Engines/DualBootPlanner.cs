using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Pure decision logic for the Dual Boot feature (LES equivalent of WOA Deployer's
/// <c>DualBootViewModel</c> + <c>Phone.GetDualBootStatus/EnableDualBoot/DisableDualBoot</c>). It
/// evaluates whether a phone can dual-boot Windows 10 Mobile and Windows-on-ARM, and produces a
/// reviewable enable/disable plan with the same safety warnings WOA Deployer surfaces (back up first;
/// Windows Update must not run while dual boot is enabled). No device I/O — fully unit-testable.
/// </summary>
public static class DualBootPlanner
{
    /// <summary>
    /// Evaluates dual-boot capability from the two OS-presence signals and the mobile BCD entry.
    /// Dual boot needs both OSes present. An existing Windows 10 Mobile boot entry means dual boot is
    /// already active.
    /// </summary>
    public static DualBootStatus EvaluateStatus(OsPresence woa, OsPresence mobile, OsPresence mobileBootEntry)
    {
        var can = woa == OsPresence.Present && mobile == OsPresence.Present;
        var active = can && mobileBootEntry == OsPresence.Present;

        string reason;
        if (woa == OsPresence.Absent)
            reason = "Windows-on-ARM is not installed. Deploy Windows-on-ARM before configuring dual boot.";
        else if (mobile == OsPresence.Absent)
            reason = "Windows 10 Mobile is not present. Dual boot requires both Windows 10 Mobile and Windows-on-ARM.";
        else if (can && active)
            reason = "Both OSes are present and a Windows 10 Mobile boot entry exists — dual boot is active.";
        else if (can)
            reason = "Both OSes are present — dual boot can be enabled.";
        else
            reason = "Presence of one or both OSes is unknown — check status with the phone connected.";

        return new DualBootStatus
        {
            WindowsOnArm = woa,
            WindowsPhone = mobile,
            MobileBootEntry = mobileBootEntry,
            CanDualBoot = can,
            IsDualBootActive = active,
            Checked = true,
            Reason = reason
        };
    }

    /// <summary>Builds the plan for enabling dual boot (adds the Windows 10 Mobile boot path back).</summary>
    public static DualBootPlan PlanEnable(DualBootStatus status)
    {
        if (!status.CanDualBoot)
            return new DualBootPlan
            {
                Action = DualBootAction.Enable,
                IsApplicable = false,
                Rationale = status.Reason,
                RequiresBackupFirst = true
            };

        if (status.IsDualBootActive)
            return new DualBootPlan
            {
                Action = DualBootAction.Enable,
                IsApplicable = false,
                Rationale = "Dual boot is already enabled.",
                RequiresBackupFirst = true
            };

        return new DualBootPlan
        {
            Action = DualBootAction.Enable,
            IsApplicable = true,
            Rationale = "Both OSes present — add the Windows 10 Mobile boot entry and boot-shim so the phone can boot either OS.",
            RequiresBackupFirst = true,
            Steps = new[]
            {
                "Mount the phone's EFI System Partition (EFIESP).",
                "Ensure the UEFI boot-shim and bootloader are present on the ESP.",
                "Add a Windows 10 Mobile boot entry to the BCD (bootmgr) alongside the Windows-on-ARM entry.",
                "Set the boot menu time-out and default so both OSes are selectable.",
                "Verify both boot entries resolve before disconnecting."
            },
            Warnings = new[]
            {
                "Create a full backup of the phone first — some partitions (e.g. DPP) are unique to your device and unrecoverable if lost.",
                "While dual boot is enabled, Windows Update on Windows-on-ARM will not work correctly — disable dual boot before running Windows Update."
            }
        };
    }

    /// <summary>Builds the plan for disabling dual boot (returns to single-boot Windows-on-ARM).</summary>
    public static DualBootPlan PlanDisable(DualBootStatus status)
    {
        if (status.WindowsOnArm == OsPresence.Absent)
            return new DualBootPlan
            {
                Action = DualBootAction.Disable,
                IsApplicable = false,
                Rationale = "Windows-on-ARM is not installed, so there is no single-boot target to return to."
            };

        if (status.Checked && !status.IsDualBootActive)
            return new DualBootPlan
            {
                Action = DualBootAction.Disable,
                IsApplicable = false,
                Rationale = "Dual boot does not appear to be active; nothing to disable."
            };

        return new DualBootPlan
        {
            Action = DualBootAction.Disable,
            IsApplicable = true,
            Rationale = "Remove the Windows 10 Mobile boot entry so the phone boots straight into Windows-on-ARM.",
            RequiresBackupFirst = false,
            Steps = new[]
            {
                "Mount the phone's EFI System Partition (EFIESP).",
                "Remove the Windows 10 Mobile boot entry from the BCD.",
                "Set Windows-on-ARM as the sole default boot entry.",
                "Verify the phone boots directly into Windows-on-ARM before disconnecting."
            },
            Warnings = new[]
            {
                "Windows 10 Mobile will no longer be selectable at boot until dual boot is re-enabled (the OS partitions are not deleted)."
            }
        };
    }
}
