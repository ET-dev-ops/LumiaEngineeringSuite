using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Pure logic for the "Unlock with WPinternals" flow on the Bootloader &amp; Unlock page — the sibling of
/// <see cref="RelockPlanner"/>. It turns what LES read from the phone (the flash app's info query) into an
/// honest assessment and the steps to unlock, and it judges the result afterwards.
///
/// <para>LES drives the surrounding flow natively but does <b>not</b> perform the unlock write itself. On a
/// locked Spec B phone that write is WPinternals' UEFI flash-app memory-corruption exploit — a device-
/// specific, unreliable firmware exploit that crashes the phone into EDL between attempts — which LES does
/// not reproduce (<c>docs/features/LUMIA_UNLOCK.md</c>, layer 3). LES launches WPinternals' own unlock for
/// that one step, then verifies the result on the device: the bootloader is unlocked only when the flash
/// app reports its security disabled.</para>
/// </summary>
public static class UnlockLaunchPlanner
{
    /// <summary>Reuses <see cref="RelockPlanner.Classify"/> — the phone-state read is the same for both flows.</summary>
    public static RelockPhoneState Classify(LumiaUefiInfo? info, bool anyPhoneConnected)
        => RelockPlanner.Classify(info, anyPhoneConnected);

    /// <summary>Builds the full assessment shown on the page.</summary>
    public static UnlockLaunchAssessment Assess(
        LumiaUefiInfo? info,
        bool anyPhoneConnected,
        WpinternalsInstall wpinternals,
        IEnumerable<string> runningProcessNames,
        string? profileFfuPath,
        string? donorFfuPath)
    {
        var state = Classify(info, anyPhoneConnected);

        var blockers = new List<string>();
        if (!wpinternals.Found)
            blockers.Add(wpinternals.Error ?? "WPinternals wasn't found.");

        var running = runningProcessNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (running.Contains("thor2"))
            blockers.Add("thor2 is running — close it before unlocking (it holds the phone).");
        if (running.Contains("WindowsDeviceRecoveryTool"))
            blockers.Add("Windows Device Recovery Tool is running — close it before unlocking.");

        // Already unlocked is not an error, but there is nothing to launch for.
        if (state == RelockPhoneState.FlashUnlocked)
            blockers.Add("The phone already reports its bootloader unlocked — there's nothing to unlock. (Use Root Access to enable root, or the Relock card to lock it again.)");

        var profileExists = !string.IsNullOrWhiteSpace(profileFfuPath) && File.Exists(profileFfuPath);
        var donorExists = !string.IsNullOrWhiteSpace(donorFfuPath) && File.Exists(donorFfuPath);

        var (headline, detail) = Describe(state);
        var steps = BuildSteps(profileExists, profileFfuPath, donorExists, donorFfuPath);

        return new UnlockLaunchAssessment
        {
            State = state,
            Headline = headline,
            Detail = detail,
            Steps = steps,
            Blockers = blockers,
            ProfileFfuPath = profileFfuPath,
            ProfileFfuExists = profileExists,
            DonorFfuPath = donorFfuPath,
            DonorFfuExists = donorExists,
            Wpinternals = wpinternals
        };
    }

    private static (string Headline, string Detail) Describe(RelockPhoneState state) => state switch
    {
        RelockPhoneState.NoPhone => (
            "No phone detected",
            "Connect the Lumia by USB. For an unlock it should be in flash mode (the flash app) so LES can read its lock state; WPinternals can also switch it into flash mode itself."),

        RelockPhoneState.ConnectedNotFlash => (
            "Phone connected (not in flash mode)",
            "A phone is connected but not in flash mode. WPinternals can still unlock from here — it switches modes itself — but boot it into flash mode if you want LES to read the lock state first."),

        RelockPhoneState.BootManager => (
            "Caught mid-boot (boot manager)",
            "The phone answered from its boot manager, not the flash app. Use Interrupt boot on the Phone Info page to settle it in flash mode, or let WPinternals drive the unlock."),

        RelockPhoneState.FlashLocked => (
            "Phone reports LOCKED — can be unlocked",
            "The flash app reports bootloader security enabled (locked). WPinternals' unlock applies the GPT edits, the secure-boot-disabled NV image and the EFIESP patches, using its flash-app exploit to get them past the signature check. " +
            "LES does not reproduce that exploit (it's device-specific and crashes the phone into EDL between attempts); it launches WPinternals for that step and then verifies the result here."),

        RelockPhoneState.FlashUnlocked => (
            "Phone already reports UNLOCKED",
            "The flash app reports bootloader security disabled — the bootloader is already unlocked. There's nothing to unlock. Use Root Access to enable root, or the Relock card to restore the locked boot chain."),

        RelockPhoneState.FlashUnknownSecurity => (
            "Flash mode (lock state not reported)",
            "The phone is in flash mode but didn't report its security flags, so LES can't say locked or unlocked. WPinternals can read and unlock it; LES will verify the phone afterwards."),

        _ => ("Unknown", "")
    };

    private static List<string> BuildSteps(bool profileExists, string? profilePath, bool donorExists, string? donorPath)
    {
        var steps = new List<string>
        {
            "Click \"Launch WPinternals\" below. LES stops talking to the phone while WPinternals runs.",
            "In WPinternals, open its bootloader section and choose \"Unlock bootloader\". (The exact wording depends on your WPinternals version.)",
            profileExists
                ? $"When WPinternals asks for the phone's own (profile) FFU, point it at:\n{profilePath}"
                : "When WPinternals asks for the phone's own (profile) FFU, point it at the matching stock FFU for this phone (e.g. the RM-1104 retail FFU).",
            donorExists
                ? $"If WPinternals says the phone's OS build isn't supported, give it the donor FFU (a supported build):\n{donorPath}"
                : "If WPinternals says the phone's OS build isn't supported, give it a donor FFU with a supported OS build.",
            "Let WPinternals finish. Its unlock can crash the phone into EDL and retry several times — don't unplug it; let it run and reboot.",
            "When it finishes and the phone boots Windows, close WPinternals, then click \"Verify on phone\". LES re-reads the phone and tells you whether the flash app now reports the bootloader unlocked."
        };
        return steps;
    }

    /// <summary>
    /// Judges an unlock from the phone's state afterwards. The bootloader is unlocked only when the flash
    /// app reports its security disabled — booting Windows alone is not proof (a locked phone boots Windows
    /// too), so when the phone is in Windows LES asks the user to boot it into flash mode to confirm.
    /// </summary>
    /// <param name="flashAfter">A fresh flash-app read if the phone is still in flash mode, else null.</param>
    /// <param name="runningWindows">True if the phone is now running Windows 10 Mobile.</param>
    /// <param name="stillInFlash">True if the phone is still sitting in flash mode.</param>
    public static UnlockVerdict Verify(LumiaUefiInfo? flashAfter, bool runningWindows, bool stillInFlash)
    {
        if (stillInFlash && flashAfter is { Ok: true, Security: { } sec })
        {
            if (!sec.BootloaderSecure)
                return new UnlockVerdict
                {
                    Ok = true,
                    Headline = "Unlocked — the flash app reports security disabled",
                    Detail = "The flash app now reports the bootloader unlocked (secure boot off). That's the on-device confirmation. " +
                             "Let the phone boot Windows; you can now enable root (Root Access) or deploy Windows on ARM."
                };

            return new UnlockVerdict
            {
                Ok = false,
                Headline = "Still LOCKED",
                Detail = "The flash app still reports the bootloader locked — the unlock didn't take. Re-run WPinternals' unlock and watch for errors (its exploit often needs several attempts)."
            };
        }

        if (runningWindows)
            return new UnlockVerdict
            {
                Ok = false,
                Headline = "Phone is running Windows — confirm the flag in flash mode",
                Detail = "The phone booted Windows, but that alone doesn't prove the unlock (a locked phone boots Windows too). " +
                         "Boot it back into flash mode and click Verify again so LES can read the bootloader security flag."
            };

        if (stillInFlash)
            return new UnlockVerdict
            {
                Ok = false,
                Headline = "Still in flash mode",
                Detail = "The phone is still in flash mode and didn't report its security flags, so LES can't confirm the unlock. Let it settle, then verify again."
            };

        return new UnlockVerdict
        {
            Ok = false,
            Headline = "Can't tell yet",
            Detail = "LES doesn't see the phone running Windows or in flash mode. Reconnect it (or let it finish booting), then verify again."
        };
    }
}
