using System;
using System.IO;
using System.Linq;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>
/// The "Relock with WPinternals" logic: locating WPinternals, classifying the phone's lock state from a
/// flash-app read, the honest assessment/steps, and the on-device verdict. LES never performs the relock
/// itself, so there is nothing here that writes to a phone — only the pure decision logic.
/// </summary>
public class RelockTests
{
    private static LumiaUefiInfo FlashApp(bool? secure) => new()
    {
        Ok = true,
        App = LumiaUefiApp.FlashApp,
        ProtocolMajor = 2,
        Security = secure is null ? null : new LumiaSecurityState
        {
            // BootloaderSecure = !(Authenticated || Rdc || !SecureFfu). Secure ⇒ none of those.
            SecureFfu = secure.Value,
            Authenticated = !secure.Value
        }
    };

    private static WpinternalsInstall FoundWp() => new() { Found = true, Path = @"C:\x\WPinternals.exe", Version = "2.8" };
    private static WpinternalsInstall MissingWp() => new() { Found = false, Error = "WPinternals.exe wasn't found." };

    // --------------------------------------------------------------- Classify

    [Fact]
    public void Classify_no_read_no_phone_is_NoPhone() =>
        Assert.Equal(RelockPhoneState.NoPhone, RelockPlanner.Classify(null, anyPhoneConnected: false));

    [Fact]
    public void Classify_connected_but_unreadable_is_ConnectedNotFlash() =>
        Assert.Equal(RelockPhoneState.ConnectedNotFlash, RelockPlanner.Classify(null, anyPhoneConnected: true));

    [Fact]
    public void Classify_flash_app_secure_is_FlashLocked() =>
        Assert.Equal(RelockPhoneState.FlashLocked, RelockPlanner.Classify(FlashApp(secure: true), true));

    [Fact]
    public void Classify_flash_app_insecure_is_FlashUnlocked() =>
        Assert.Equal(RelockPhoneState.FlashUnlocked, RelockPlanner.Classify(FlashApp(secure: false), true));

    [Fact]
    public void Classify_flash_app_no_security_block_is_Unknown() =>
        Assert.Equal(RelockPhoneState.FlashUnknownSecurity, RelockPlanner.Classify(FlashApp(secure: null), true));

    [Fact]
    public void Classify_boot_manager_is_BootManager() =>
        Assert.Equal(RelockPhoneState.BootManager,
            RelockPlanner.Classify(new LumiaUefiInfo { Ok = true, App = LumiaUefiApp.BootManager }, true));

    // --------------------------------------------------------------- Assess

    [Fact]
    public void Assess_without_wpinternals_blocks_launch()
    {
        var a = RelockPlanner.Assess(FlashApp(secure: false), true, MissingWp(), Array.Empty<string>(), null);
        Assert.False(a.CanLaunch);
        Assert.Contains(a.Blockers, b => b.Contains("WPinternals", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Assess_with_wpinternals_and_no_conflicts_can_launch()
    {
        var a = RelockPlanner.Assess(FlashApp(secure: false), true, FoundWp(), Array.Empty<string>(), null);
        Assert.True(a.CanLaunch);
        Assert.Empty(a.Blockers);
        Assert.NotEmpty(a.Steps);
    }

    [Fact]
    public void Assess_blocks_when_thor2_or_wdrt_hold_the_phone()
    {
        var a = RelockPlanner.Assess(FlashApp(secure: false), true, FoundWp(),
            new[] { "thor2", "WindowsDeviceRecoveryTool" }, null);
        Assert.False(a.CanLaunch);
        Assert.Equal(2, a.Blockers.Count);
    }

    [Fact]
    public void Assess_does_not_block_when_wpinternals_is_already_running()
    {
        // WPinternals holding the phone is expected during a relock — it must not be a blocker.
        var a = RelockPlanner.Assess(FlashApp(secure: false), true, FoundWp(), new[] { "WPinternals" }, null);
        Assert.True(a.CanLaunch);
    }

    [Fact]
    public void Assess_locked_phone_is_described_honestly_as_already_locked()
    {
        var a = RelockPlanner.Assess(FlashApp(secure: true), true, FoundWp(), Array.Empty<string>(), null);
        Assert.Equal(RelockPhoneState.FlashLocked, a.State);
        Assert.Contains("LOCKED", a.Headline, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stuck flash", a.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Assess_reports_ffu_presence()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "relock-test-" + Guid.NewGuid().ToString("N") + ".ffu");
        File.WriteAllText(tmp, "x");
        try
        {
            var present = RelockPlanner.Assess(FlashApp(secure: false), true, FoundWp(), Array.Empty<string>(), tmp);
            Assert.True(present.FfuExists);
            Assert.Contains(present.Steps, s => s.Contains(tmp, StringComparison.OrdinalIgnoreCase));

            var missing = RelockPlanner.Assess(FlashApp(secure: false), true, FoundWp(), Array.Empty<string>(), tmp + ".nope");
            Assert.False(missing.FfuExists);
        }
        finally { File.Delete(tmp); }
    }

    // --------------------------------------------------------------- Verify

    [Fact]
    public void Verify_booted_to_windows_is_success()
    {
        var v = RelockPlanner.Verify(flashAfter: null, runningWindows: true, stillInFlash: false);
        Assert.True(v.Ok);
        Assert.Contains("booted Windows", v.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Verify_still_unlocked_in_flash_is_failure()
    {
        var v = RelockPlanner.Verify(FlashApp(secure: false), runningWindows: false, stillInFlash: true);
        Assert.False(v.Ok);
        Assert.Contains("UNLOCKED", v.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Verify_locked_but_still_in_flash_is_not_yet_success()
    {
        var v = RelockPlanner.Verify(FlashApp(secure: true), runningWindows: false, stillInFlash: true);
        Assert.False(v.Ok);
        Assert.Contains("still in flash", v.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Verify_nothing_visible_is_inconclusive()
    {
        var v = RelockPlanner.Verify(flashAfter: null, runningWindows: false, stillInFlash: false);
        Assert.False(v.Ok);
    }

    // --------------------------------------------------------------- Locator

    [Fact]
    public void Locator_missing_override_reports_not_found()
    {
        var r = WpinternalsLocator.Locate(Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N") + ".exe"));
        Assert.False(r.Found);
        Assert.True(r.FromOverride);
        Assert.NotNull(r.Error);
    }

    [Fact]
    public void Locator_default_candidates_include_desktop_and_downloads()
    {
        var candidates = WpinternalsLocator.DefaultCandidates().ToList();
        Assert.Contains(candidates, c => c.EndsWith("WPinternals.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(candidates, c => c.Contains("Downloads", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Locator_IsRunning_matches_case_insensitively()
    {
        Assert.True(WpinternalsLocator.IsRunning(new[] { "foo", "wpinternals" }));
        Assert.False(WpinternalsLocator.IsRunning(new[] { "foo", "bar" }));
    }
}
