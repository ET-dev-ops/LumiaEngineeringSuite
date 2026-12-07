using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Plans the reversible "root" workflow (roadmap Stage D4, Module 2) — enabling or disabling
/// mass-storage/root access on a phone whose bootloader is already unlocked, with an undo path. This is
/// the lighter-weight counterpart to a full unlock (WPinternals' LumiaUnlockRoot / LumiaUndoRoot). Pure
/// planning logic, unit-tested; it refuses to plan an enable when the bootloader is not unlocked rather
/// than implying it can grant root on a locked device.
/// </summary>
public static class RootAccessEngine
{
    public static RootAccessPlan PlanEnable(bool bootloaderUnlocked)
    {
        if (!bootloaderUnlocked)
            return new RootAccessPlan
            {
                IsEnable = true, Ok = false,
                Message = "Root/mass-storage access requires the bootloader to be unlocked first.",
                Warnings = new[] { "Unlock the bootloader (Module 2) before enabling root." }
            };

        return new RootAccessPlan
        {
            IsEnable = true, Ok = true,
            Message = "Enable root/mass-storage access on the unlocked phone.",
            Steps = new[]
            {
                "Boot the phone into flash mode.",
                "Apply the root patch set to the boot path (reversible).",
                "Switch the phone into mass-storage mode to expose its partitions.",
                "Verify the phone re-appears as a mass-storage device."
            },
            Warnings = new[] { "Keep a current backup — root changes the boot path. Use 'Disable root' to revert." }
        };
    }

    public static RootAccessPlan PlanDisable(bool rootEnabled)
    {
        if (!rootEnabled)
            return new RootAccessPlan
            {
                IsEnable = false, Ok = false,
                Message = "Root/mass-storage access does not appear to be enabled — nothing to undo."
            };

        return new RootAccessPlan
        {
            IsEnable = false, Ok = true,
            Message = "Revert root/mass-storage access, restoring the original boot path.",
            Steps = new[]
            {
                "Boot the phone into flash mode.",
                "Restore the original boot path from the backup taken when root was enabled.",
                "Reboot the phone normally and verify it boots the original OS."
            }
        };
    }
}
