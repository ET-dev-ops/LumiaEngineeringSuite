using System;
using System.IO;
using System.Linq;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>
/// The "Unlock with WPinternals" logic (sibling of <see cref="RelockTests"/>): the honest assessment /
/// steps for driving WPinternals' unlock, and the on-device verdict. LES never performs the unlock write
/// itself (that's WPinternals' flash-app exploit), so nothing here writes to a phone — only pure logic.
/// </summary>
public class UnlockLaunchTests
{
    private static LumiaUefiInfo FlashApp(bool? secure) => new()
    {
        Ok = true,
        App = LumiaUefiApp.FlashApp,
        ProtocolMajor = 2,
        Security = secure is null ? null : new LumiaSecurityState
        {
            SecureFfu = secure.Value,
            Authenticated = !secure.Value
        }
    };

    private static WpinternalsInstall FoundWp() => new() { Found = true, Path = @"C:\x\WPinternals.exe", Version = "2.8" };
    private static WpinternalsInstall MissingWp() => new() { Found = false, Error = "WPinternals.exe wasn't found." };

    private static UnlockLaunchAssessment Assess(LumiaUefiInfo? info, WpinternalsInstall wp, string[] procs,
        string? profile = null, string? donor = null)
        => UnlockLaunchPlanner.Assess(info, anyPhoneConnected: true, wp, procs, profile, donor);

    // --------------------------------------------------------------- Assess

    [Fact]
    public void Locked_phone_with_wpinternals_can_launch()
    {
        var a = Assess(FlashApp(secure: true), FoundWp(), Array.Empty<string>());
        Assert.Equal(RelockPhoneState.FlashLocked, a.State);
        Assert.True(a.CanLaunch);
        Assert.Empty(a.Blockers);
        Assert.NotEmpty(a.Steps);
        Assert.Contains("LOCKED", a.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Without_wpinternals_launch_is_blocked()
    {
        var a = Assess(FlashApp(secure: true), MissingWp(), Array.Empty<string>());
        Assert.False(a.CanLaunch);
        Assert.Contains(a.Blockers, b => b.Contains("WPinternals", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Already_unlocked_phone_is_blocked_with_an_honest_reason()
    {
        var a = Assess(FlashApp(secure: false), FoundWp(), Array.Empty<string>());
        Assert.Equal(RelockPhoneState.FlashUnlocked, a.State);
        Assert.False(a.CanLaunch);
        Assert.Contains(a.Blockers, b => b.Contains("already", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Thor2_or_wdrt_holding_the_phone_blocks_launch()
    {
        var a = Assess(FlashApp(secure: true), FoundWp(), new[] { "thor2", "WindowsDeviceRecoveryTool" });
        Assert.False(a.CanLaunch);
        Assert.Equal(2, a.Blockers.Count);
    }

    [Fact]
    public void Wpinternals_already_running_is_not_a_blocker()
    {
        var a = Assess(FlashApp(secure: true), FoundWp(), new[] { "WPinternals" });
        Assert.True(a.CanLaunch);
    }

    [Fact]
    public void Reports_profile_and_donor_ffu_presence()
    {
        var profile = Path.Combine(Path.GetTempPath(), "unlock-prof-" + Guid.NewGuid().ToString("N") + ".ffu");
        var donor = Path.Combine(Path.GetTempPath(), "unlock-donor-" + Guid.NewGuid().ToString("N") + ".ffu");
        File.WriteAllText(profile, "x"); File.WriteAllText(donor, "x");
        try
        {
            var a = Assess(FlashApp(secure: true), FoundWp(), Array.Empty<string>(), profile, donor);
            Assert.True(a.ProfileFfuExists);
            Assert.True(a.DonorFfuExists);
            Assert.Contains(a.Steps, s => s.Contains(profile, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(a.Steps, s => s.Contains(donor, StringComparison.OrdinalIgnoreCase));

            var b = Assess(FlashApp(secure: true), FoundWp(), Array.Empty<string>(), profile + ".nope", donor + ".nope");
            Assert.False(b.ProfileFfuExists);
            Assert.False(b.DonorFfuExists);
        }
        finally { File.Delete(profile); File.Delete(donor); }
    }

    // --------------------------------------------------------------- Verify

    [Fact]
    public void Verify_flash_reports_unlocked_is_success()
    {
        var v = UnlockLaunchPlanner.Verify(FlashApp(secure: false), runningWindows: false, stillInFlash: true);
        Assert.True(v.Ok);
        Assert.Contains("Unlocked", v.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Verify_flash_still_locked_is_failure()
    {
        var v = UnlockLaunchPlanner.Verify(FlashApp(secure: true), runningWindows: false, stillInFlash: true);
        Assert.False(v.Ok);
        Assert.Contains("LOCKED", v.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Verify_only_booted_windows_is_not_confirmation()
    {
        // Booting Windows alone doesn't prove an unlock — a locked phone boots Windows too.
        var v = UnlockLaunchPlanner.Verify(flashAfter: null, runningWindows: true, stillInFlash: false);
        Assert.False(v.Ok);
        Assert.Contains("flash mode", v.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Verify_nothing_visible_is_inconclusive()
    {
        var v = UnlockLaunchPlanner.Verify(flashAfter: null, runningWindows: false, stillInFlash: false);
        Assert.False(v.Ok);
    }
}
