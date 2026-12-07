using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Pure logic for the "Relock with WPinternals" flow on the Bootloader &amp; Unlock page. It turns what LES
/// read from the phone (the flash app's info query) into an honest assessment and the steps to relock, and
/// it judges the result afterwards.
///
/// <para>LES does <b>not</b> relock the phone itself. WPinternals' relock writes partitions through its
/// Spec B custom-flash exploit — the same vulnerability it uses to unlock — which LES does not reproduce
/// (<c>docs/features/LUMIA_RELOCK.md</c>). LES launches WPinternals' own relock, then verifies the result
/// on the device: the phone must boot back to Windows, and, when still readable in flash mode, report the
/// bootloader locked again.</para>
/// </summary>
public static class RelockPlanner
{
    /// <summary>Processes that must be closed before a relock because they hold the phone. WPinternals is
    /// deliberately excluded — the relock needs it.</summary>
    private static readonly string[] ConflictingProcesses = { "thor2", "WindowsDeviceRecoveryTool" };

    /// <summary>Classifies the phone from LES's live flash-app read and whether any phone is connected.</summary>
    public static RelockPhoneState Classify(LumiaUefiInfo? info, bool anyPhoneConnected)
    {
        if (info is { Ok: true })
        {
            switch (info.App)
            {
                case LumiaUefiApp.BootManager: return RelockPhoneState.BootManager;
                case LumiaUefiApp.FlashApp:
                    if (info.Security is null) return RelockPhoneState.FlashUnknownSecurity;
                    return info.Security.BootloaderSecure ? RelockPhoneState.FlashLocked : RelockPhoneState.FlashUnlocked;
                case LumiaUefiApp.PhoneInfoApp: return RelockPhoneState.FlashUnknownSecurity;
            }
        }
        return anyPhoneConnected ? RelockPhoneState.ConnectedNotFlash : RelockPhoneState.NoPhone;
    }

    /// <summary>Builds the full assessment shown on the page.</summary>
    public static RelockAssessment Assess(
        LumiaUefiInfo? info,
        bool anyPhoneConnected,
        WpinternalsInstall wpinternals,
        IEnumerable<string> runningProcessNames,
        string? ffuPath)
    {
        var state = Classify(info, anyPhoneConnected);

        var blockers = new List<string>();
        if (!wpinternals.Found)
            blockers.Add(wpinternals.Error ?? "WPinternals wasn't found.");

        var running = runningProcessNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (running.Contains("thor2"))
            blockers.Add("thor2 is running — close it before relocking (it holds the phone).");
        if (running.Contains("WindowsDeviceRecoveryTool"))
            blockers.Add("Windows Device Recovery Tool is running — close it before relocking.");

        var ffuExists = !string.IsNullOrWhiteSpace(ffuPath) && File.Exists(ffuPath);

        var (headline, detail) = Describe(state, info);
        var steps = BuildSteps(state, ffuExists, ffuPath);

        return new RelockAssessment
        {
            State = state,
            Headline = headline,
            Detail = detail,
            Steps = steps,
            Blockers = blockers,
            FfuPath = ffuPath,
            FfuExists = ffuExists,
            Wpinternals = wpinternals
        };
    }

    private static (string Headline, string Detail) Describe(RelockPhoneState state, LumiaUefiInfo? info) => state switch
    {
        RelockPhoneState.NoPhone => (
            "No phone detected",
            "Connect the Lumia by USB. For a relock it should be in flash mode (the flash app) or running Windows so WPinternals can take it from there."),

        RelockPhoneState.ConnectedNotFlash => (
            "Phone connected (not in flash mode)",
            "A phone is connected but not in flash mode. WPinternals can still relock from here — it switches modes itself — but if you want LES to read the lock state first, boot the phone into flash mode."),

        RelockPhoneState.BootManager => (
            "Caught mid-boot (boot manager)",
            "The phone answered from its boot manager, not the flash app. Use Interrupt boot on the Phone Info page to settle it in flash mode, or just let WPinternals drive the relock."),

        RelockPhoneState.FlashLocked => (
            "Phone already reports LOCKED",
            "The flash app reports bootloader security enabled — by its own flags the phone is already locked. " +
            "If it keeps coming back to flash mode after a reboot, that is a stuck flash state (a flashing flag left set), not an unlock. " +
            "WPinternals' relock restores the stock boot chain and clears that flag in one pass; running it is still the fix."),

        RelockPhoneState.FlashUnlocked => (
            "Phone reports UNLOCKED",
            "The flash app reports bootloader security disabled — the bootloader is unlocked. Run WPinternals' relock to restore the stock, locked boot chain. " +
            "LES does not relock the phone itself (that is WPinternals' exploit); it launches WPinternals and then verifies the result on the phone."),

        RelockPhoneState.FlashUnknownSecurity => (
            "Flash mode (lock state not reported)",
            "The phone is in flash mode but didn't report its security flags, so LES can't say locked or unlocked. WPinternals can read and relock it; LES will verify the phone afterwards."),

        _ => ("Unknown", "")
    };

    private static List<string> BuildSteps(RelockPhoneState state, bool ffuExists, string? ffuPath)
    {
        var steps = new List<string>
        {
            "Click \"Launch WPinternals\" below. LES stops talking to the phone while WPinternals runs.",
            "In WPinternals, open its bootloader section and choose its Relock / restore-to-original option. (The exact wording depends on your WPinternals version.)",
            ffuExists
                ? $"If WPinternals asks for the phone's FFU, point it at:\n{ffuPath}"
                : "If WPinternals asks for the phone's profile/stock FFU, point it at the matching FFU for this phone (e.g. the RM-1104 retail FFU).",
            "Let WPinternals finish and reboot the phone. Do not unplug it mid-run.",
            "Close WPinternals, then click \"Verify on phone\" here. LES re-reads the phone and tells you whether it booted back to Windows and reports locked."
        };
        return steps;
    }

    /// <summary>
    /// Judges a relock from the phone's state afterwards. Success follows WPinternals' own criterion — the
    /// phone boots back to Windows (Normal) — and, when the phone is still readable in flash mode, that it
    /// now reports locked.
    /// </summary>
    /// <param name="flashAfter">A fresh flash-app read if the phone is still in flash mode, else null.</param>
    /// <param name="runningWindows">True if the phone is now running Windows 10 Mobile.</param>
    /// <param name="stillInFlash">True if the phone is still sitting in flash mode.</param>
    public static RelockVerdict Verify(LumiaUefiInfo? flashAfter, bool runningWindows, bool stillInFlash)
    {
        if (runningWindows)
            return new RelockVerdict
            {
                Ok = true,
                Headline = "Relocked — the phone booted Windows",
                Detail = "The phone is running Windows 10 Mobile again, which is WPinternals' own success check for a relock. " +
                         "To read the bootloader flags directly, boot it back into flash mode and use Phone Info."
            };

        if (stillInFlash && flashAfter is { Ok: true, Security: { } sec })
        {
            if (sec.BootloaderSecure)
                return new RelockVerdict
                {
                    Ok = false,
                    Headline = "Reports locked, but still in flash mode",
                    Detail = "The flash app now reports the bootloader locked, but the phone hasn't booted Windows — it's still in flash mode. " +
                             "Let it reboot (hold Power for ~10 s), then check that it reaches Windows. If it keeps returning to flash mode, the relock didn't clear the boot state; re-run WPinternals' relock."
                };

            return new RelockVerdict
            {
                Ok = false,
                Headline = "Still UNLOCKED",
                Detail = "The flash app still reports the bootloader unlocked. The relock didn't take — re-run WPinternals' relock and watch for errors."
            };
        }

        if (stillInFlash)
            return new RelockVerdict
            {
                Ok = false,
                Headline = "Still in flash mode",
                Detail = "The phone is still in flash mode and didn't report its security flags, so LES can't confirm the relock. Let it reboot and check it reaches Windows."
            };

        return new RelockVerdict
        {
            Ok = false,
            Headline = "Can't tell yet",
            Detail = "LES doesn't see the phone running Windows or in flash mode. Reconnect it (or let it finish booting) and verify again."
        };
    }
}
