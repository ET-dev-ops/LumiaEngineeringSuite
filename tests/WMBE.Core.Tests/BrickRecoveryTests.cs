using System;
using System.IO;
using System.Linq;
using System.Text;
using Wmbe.Core.Engines;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>Brick recovery (thor2) — spec docs/features/LUMIA_BRICK_RECOVERY.md §9.</summary>
public class BrickRecoveryTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "thor2", name));

    // =============================== Thor2OutputParser ===============================

    [Fact]
    public void Parser_emergency_success_log()
    {
        var o = Thor2OutputParser.Parse(Fixture("emergency-success.log"));
        Assert.True(o.EmergencyStarted);
        Assert.True(o.SaharaDone);
        Assert.True(o.FirehoseConfigured);
        Assert.True(o.EmergencyEnded);
        Assert.True(o.ExitedWithSuccess);
        Assert.Equal(61071360, o.EmmcSectors);
        Assert.Empty(o.Errors);
        Assert.True(Thor2OutputParser.Succeeded(RecoveryStage.Emergency, o, 0));
    }

    [Fact]
    public void Parser_uefiflash_success_log()
    {
        var o = Thor2OutputParser.Parse(Fixture("uefiflash-success.log"));
        Assert.True(o.RkhMatched);
        Assert.False(o.RkhMismatch);
        Assert.StartsWith("9CFA9ADB", o.DeviceRkh);
        Assert.True(o.FlashCompleted);
        Assert.True(o.BackupToRam);
        Assert.True(o.RestoreFromRam);
        Assert.Equal(0, o.NviUpdateResult);
        Assert.Equal(61071360, o.EmmcSectors);
        Assert.Equal("Microsoft.MSM8992.P6218.1.0", o.PlatformId);
        Assert.Equal("Executing Full NVI Update", o.StateLine);
        Assert.True(o.ExitedWithSuccess);
        Assert.True(Thor2OutputParser.Succeeded(RecoveryStage.FfuFlash, o, 0));
    }

    [Fact]
    public void Parser_known_D_ERR_line_is_not_fatal()
    {
        var log = Fixture("uefiflash-success.log");
        Assert.Contains("D_ERR : Requested write param 0x43485247", log);
        var o = Thor2OutputParser.Parse(log);
        Assert.Empty(o.Errors);
        Assert.True(Thor2OutputParser.Succeeded(RecoveryStage.FfuFlash, o, 0));
    }

    [Fact]
    public void Parser_console_transcript_reports_percent_and_platform()
    {
        var o = Thor2OutputParser.Parse(Fixture("uefiflash-success-console.txt"));
        Assert.Equal(100, o.Percent);
        Assert.Equal("Microsoft.MSM8992.P6218.1.0", o.PlatformId);
        Assert.Equal(61071360, o.EmmcSectors);
        Assert.True(Thor2OutputParser.Succeeded(RecoveryStage.FfuFlash, o, 0));
    }

    [Fact]
    public void Parser_live_lines_track_state_and_percent()
    {
        var o = new Thor2Outcome();
        Thor2OutputParser.Apply(o, "[THOR2_flash_state] Device programming started");
        Thor2OutputParser.Apply(o, "Percents: 42\r");
        Assert.Equal("Device programming started", o.StateLine);
        Assert.Equal(42, o.Percent);
    }

    [Fact]
    public void Parser_missing_exited_with_success_fails()
    {
        var log = Fixture("uefiflash-success.log").Replace("Exited with success", "Exited");
        var o = Thor2OutputParser.Parse(log);
        Assert.False(Thor2OutputParser.Succeeded(RecoveryStage.FfuFlash, o, 0));
        Assert.Contains("Exited with success", Thor2OutputParser.ExplainFailure(RecoveryStage.FfuFlash, o, 0));
    }

    [Fact]
    public void Parser_missing_rkh_match_is_a_mismatch_and_fails()
    {
        var log = Fixture("uefiflash-success.log").Replace("RKH match between device and FFU file!", "RKH check done");
        var o = Thor2OutputParser.Parse(log);
        Assert.True(o.RkhMismatch);
        Assert.False(Thor2OutputParser.Succeeded(RecoveryStage.FfuFlash, o, 0));
        Assert.Contains("root key hash", Thor2OutputParser.ExplainFailure(RecoveryStage.FfuFlash, o, 0));
    }

    [Fact]
    public void Parser_truncated_log_fails()
    {
        var log = Fixture("emergency-success.log");
        var o = Thor2OutputParser.Parse(log[..(log.Length / 2)]);
        Assert.False(Thor2OutputParser.Succeeded(RecoveryStage.Emergency, o, 0));
    }

    [Fact]
    public void Parser_nonzero_exit_fails_even_with_a_good_log()
    {
        var o = Thor2OutputParser.Parse(Fixture("emergency-success.log"));
        Assert.False(Thor2OutputParser.Succeeded(RecoveryStage.Emergency, o, 1));
    }

    [Fact]
    public void Parser_records_unknown_D_ERR_lines()
    {
        var o = Thor2OutputParser.Parse("[10:00:00.000] D_ERR : Sahara protocol error\n[10:00:00.001] D_MSG : Exited with success");
        Assert.Single(o.Errors);
        Assert.False(Thor2OutputParser.Succeeded(RecoveryStage.Emergency, o, 0)); // markers missing
    }

    // ================================= Thor2Commands =================================

    private static RecoveryPackage Package950(string? folder = null)
    {
        folder ??= @"H:\RM-1104";
        return new RecoveryPackage
        {
            Folder = folder,
            Ffu = new RecoveryFile { Path = Path.Combine(folder, "RM1104_1078.ffu"), Size = 2_797_731_840 },
            Programmer = new RecoveryFile { Path = Path.Combine(folder, "MPRG8992_fh.ede"), Size = 266_592 },
            Payload = new RecoveryFile { Path = Path.Combine(folder, "RM1104_fh.edp"), Size = 4_978_176 },
            FfuRmCode = "RM-1104", PayloadRmCode = "RM-1104", FfuSoc = "MSM8992", ProgrammerSoc = "MSM8992",
            Model = LumiaModelId.Lumia950
        };
    }

    [Fact]
    public void Commands_emergency_matches_the_verified_recipe()
    {
        var s = Thor2Commands.Emergency(Package950(), @"C:\logs\e.log");
        Assert.Equal(new[]
        {
            "-mode", "emergency",
            "-hexfile", @"H:\RM-1104\MPRG8992_fh.ede",
            "-edfile", @"H:\RM-1104\RM1104_fh.edp",
            "-ffufile", @"H:\RM-1104\RM1104_1078.ffu",
            "-skipffuflash",
            "-logfile", @"C:\logs\e.log"
        }, s.Arguments);
    }

    [Fact]
    public void Commands_uefiflash_and_reboot_match_the_verified_recipe()
    {
        Assert.Equal(new[] { "-mode", "uefiflash", "-ffufile", @"H:\RM-1104\RM1104_1078.ffu", "-do_full_nvi_update", "-logfile", @"C:\l\f.log" },
            Thor2Commands.UefiFlash(Package950(), @"C:\l\f.log").Arguments);
        Assert.Equal(new[] { "-mode", "rnd", "-reboot", "-logfile", @"C:\l\r.log" },
            Thor2Commands.Reboot(@"C:\l\r.log").Arguments);
    }

    [Fact]
    public void Commands_flash_estimate_follows_ffu_size()
    {
        // 2.6 GB at ~40 MB/s ≈ 67 s (+5 s setup); the real run took 68 s.
        var t = Thor2Commands.ExpectedFlashTime(2_797_731_840);
        Assert.InRange(t.TotalSeconds, 65, 80);
        Assert.Equal(30, Thor2Commands.ExpectedFlashTime(0).TotalSeconds);
    }

    // ============================ DeviceDetectionEngine ==============================

    [Theory]
    [InlineData(@"USB\VID_045E&PID_0A02\0123456789", "Lumia BootMgr", LumiaConnectionMode.Flash)]
    [InlineData(@"USB\VID_045E&PID_0A02\0123456789", "USB Composite Device", LumiaConnectionMode.Flash)]
    [InlineData(@"USB\VID_045E&PID_0A00\0123456789", "Lumia 950 (RM-1104)", LumiaConnectionMode.Normal)]
    [InlineData(@"USB\VID_045E&PID_0A00\0123456789", "USB Composite Device", LumiaConnectionMode.Normal)]
    [InlineData(@"USB\VID_05C6&PID_9008\5&1A2B3C", "Care Suite Emergency Connectivity", LumiaConnectionMode.EmergencyDownload)]
    public void Detection_classifies_by_usb_pid(string id, string name, LumiaConnectionMode expected)
    {
        Assert.Equal(expected, DeviceDetectionEngine.ClassifyMode(id, name));
        Assert.True(DeviceDetectionEngine.IsLumiaRelated(id, name));
    }

    // =========================== RecoveryPackageValidator ============================

    [Theory]
    [InlineData("MPRG8992_fh.ede", "MSM8992")]
    [InlineData("mprg8994_fh.ede", "MSM8994")]
    [InlineData("programmer.ede", null)]
    public void Validator_parses_programmer_soc(string name, string? soc) =>
        Assert.Equal(soc, RecoveryPackageValidator.ParseProgrammerSoc(name));

    [Theory]
    [InlineData("RM1104_fh.edp", "RM-1104")]
    [InlineData("RM1104_1078.0017.10586.13053.15482.02FAFD_retail_prod_signed.ffu", "RM-1104")]
    [InlineData("rm-1085_fh.edp", "RM-1085")]
    [InlineData("firmware.ffu", null)]
    public void Validator_parses_rm_code(string name, string? rm) =>
        Assert.Equal(rm, RecoveryPackageValidator.ParseRmCode(name));

    private static byte[] FakeFfu(string platformId)
    {
        const uint chunkKb = 128; const long chunk = chunkKb * 1024;
        var man = Encoding.ASCII.GetBytes($"[Store]\r\nSectorSize = 512\r\nPlatformID = {platformId}\r\n");
        var buf = new byte[(int)(((chunk + 24 + man.Length + chunk - 1) / chunk) * chunk)];
        BitConverter.GetBytes(32u).CopyTo(buf, 0);
        Encoding.ASCII.GetBytes("SignedImage ").CopyTo(buf, 4);
        BitConverter.GetBytes(chunkKb).CopyTo(buf, 16);
        BitConverter.GetBytes(0x0000800Eu).CopyTo(buf, 20);
        BitConverter.GetBytes(16u).CopyTo(buf, 24);
        BitConverter.GetBytes(16u).CopyTo(buf, 28);
        int ih = (int)chunk;
        BitConverter.GetBytes(24u).CopyTo(buf, ih);
        Encoding.ASCII.GetBytes("ImageFlash  ").CopyTo(buf, ih + 4);
        BitConverter.GetBytes((uint)man.Length).CopyTo(buf, ih + 16);
        BitConverter.GetBytes(chunkKb).CopyTo(buf, ih + 20);
        man.CopyTo(buf, ih + 24);
        return buf;
    }

    /// <summary>Makes a temp folder with the given files; null content = a small dummy file.</summary>
    private static string Folder(params (string Name, byte[]? Content)[] files)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"les-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        foreach (var (name, content) in files)
            File.WriteAllBytes(Path.Combine(dir, name), content ?? new byte[] { 1, 2, 3, 4 });
        return dir;
    }

    private static (string, byte[]?) Ffu950 => ("RM1104_1078.0017_retail_prod_signed.ffu", FakeFfu("Microsoft.MSM8992.P6218"));

    [Fact]
    public void Validator_accepts_a_good_950_set_and_hashes_it()
    {
        var dir = Folder(Ffu950, ("MPRG8992_fh.ede", null), ("RM1104_fh.edp", null));
        try
        {
            var pkg = RecoveryPackageValidator.Inspect(dir, LumiaModelCatalog.Lumia950);
            Assert.True(pkg.IsValid, string.Join(" | ", pkg.Problems));
            Assert.Equal("RM-1104", pkg.RmCode);
            Assert.Equal("MSM8992", pkg.FfuSoc);
            Assert.Equal("Microsoft.MSM8992.P6218", pkg.FfuPlatformId);

            RecoveryPackageValidator.HashAll(pkg);
            Assert.All(pkg.Files, f => Assert.Equal(64, f.Sha256!.Length));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Validator_rejects_950XL_programmer_with_950_ffu()
    {
        var dir = Folder(Ffu950, ("MPRG8994_fh.ede", null), ("RM1104_fh.edp", null));
        try
        {
            var pkg = RecoveryPackageValidator.Inspect(dir, LumiaModelCatalog.Lumia950);
            Assert.False(pkg.IsValid);
            Assert.Contains(pkg.Problems, p => p.Contains("MSM8994"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Validator_rejects_payload_for_another_product_code()
    {
        var dir = Folder(Ffu950, ("MPRG8992_fh.ede", null), ("RM1085_fh.edp", null));
        try
        {
            var pkg = RecoveryPackageValidator.Inspect(dir, LumiaModelCatalog.Lumia950);
            Assert.False(pkg.IsValid);
            Assert.Contains(pkg.Problems, p => p.Contains("RM-1085") && p.Contains("RM-1104"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Validator_rejects_the_wrong_model_choice()
    {
        var dir = Folder(Ffu950, ("MPRG8992_fh.ede", null), ("RM1104_fh.edp", null));
        try
        {
            var pkg = RecoveryPackageValidator.Inspect(dir, LumiaModelCatalog.Lumia950Xl);
            Assert.False(pkg.IsValid);
            Assert.Contains(pkg.Problems, p => p.Contains("not a Microsoft Lumia 950 XL product code"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Validator_rejects_two_ffus()
    {
        var dir = Folder(Ffu950, ("RM1104_other.ffu", FakeFfu("Microsoft.MSM8992.P6218")), ("MPRG8992_fh.ede", null), ("RM1104_fh.edp", null));
        try
        {
            var pkg = RecoveryPackageValidator.Inspect(dir, LumiaModelCatalog.Lumia950);
            Assert.False(pkg.IsValid);
            Assert.Contains(pkg.Problems, p => p.Contains("Found 2"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Validator_rejects_missing_programmer()
    {
        var dir = Folder(Ffu950, ("RM1104_fh.edp", null));
        try
        {
            var pkg = RecoveryPackageValidator.Inspect(dir, LumiaModelCatalog.Lumia950);
            Assert.False(pkg.IsValid);
            Assert.Contains(pkg.Problems, p => p.Contains("No emergency programmer"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Validator_rejects_an_empty_file()
    {
        var dir = Folder(Ffu950, ("MPRG8992_fh.ede", null), ("RM1104_fh.edp", Array.Empty<byte>()));
        try
        {
            var pkg = RecoveryPackageValidator.Inspect(dir, LumiaModelCatalog.Lumia950);
            Assert.False(pkg.IsValid);
            Assert.Contains(pkg.Problems, p => p.Contains("empty"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Validator_requires_a_model_choice()
    {
        var dir = Folder(Ffu950, ("MPRG8992_fh.ede", null), ("RM1104_fh.edp", null));
        try { Assert.False(RecoveryPackageValidator.Inspect(dir, null).IsValid); }
        finally { Directory.Delete(dir, true); }
    }

    // ================================ RecoveryPlanner ================================

    private static DetectedDevice Dev(string id, string name) => new()
    {
        InstanceId = id, Name = name, Mode = DeviceDetectionEngine.ClassifyMode(id, name)
    };

    private static readonly DetectedDevice Edl = Dev(@"USB\VID_05C6&PID_9008\5&1A2B3C&0&1", "Care Suite Emergency Connectivity");
    private static readonly DetectedDevice FlashPhone = Dev(@"USB\VID_045E&PID_0A02\SERIAL1", "Lumia BootMgr");
    private static readonly DetectedDevice NormalPhone = Dev(@"USB\VID_045E&PID_0A00\SERIAL2", "Lumia 950 (RM-1104)");
    private static readonly RecoveryBlocker[] NoBlockers = Array.Empty<RecoveryBlocker>();

    [Fact]
    public void Planner_edl_phone_starts_at_emergency()
    {
        var plan = RecoveryPlanner.Plan(new[] { Edl }, Package950(), NoBlockers, @"C:\logs");
        Assert.True(plan.CanRun, plan.Refusal);
        Assert.Equal(RecoveryStage.Emergency, plan.StartStage);
        Assert.Equal(new[] { RecoveryStage.Emergency, RecoveryStage.FfuFlash, RecoveryStage.Reboot }, plan.Steps.Select(s => s.Stage));
        Assert.Equal("RECOVER RM-1104", plan.RequiredToken);
        Assert.All(plan.Steps, s => Assert.Contains("-logfile", s.Arguments));
        Assert.Contains(plan.Warnings, w => w.Contains("locked again"));
    }

    [Fact]
    public void Planner_flash_phone_starts_at_ffu_flash()
    {
        var plan = RecoveryPlanner.Plan(new[] { FlashPhone }, Package950(), NoBlockers, @"C:\logs");
        Assert.True(plan.CanRun);
        Assert.Equal(RecoveryStage.FfuFlash, plan.StartStage);
        Assert.Equal(2, plan.Steps.Count);
    }

    [Fact]
    public void Planner_booted_phone_gets_a_manual_step()
    {
        var plan = RecoveryPlanner.Plan(new[] { NormalPhone }, Package950(), NoBlockers, @"C:\logs");
        Assert.False(plan.CanRun);
        Assert.Contains("Volume Up", plan.ManualStep);
        Assert.Empty(plan.Steps);
    }

    [Fact]
    public void Planner_mass_storage_phone_gets_a_manual_step()
    {
        var storage = Dev(@"USBSTOR\DISK&VEN_MSFT&PROD_PHONE_MMC_STOR\1", "MSFT Phone MMC Stor USB Device");
        var plan = RecoveryPlanner.Plan(new[] { storage }, Package950(), NoBlockers, @"C:\logs");
        Assert.False(plan.CanRun);
        Assert.NotNull(plan.ManualStep);
    }

    [Fact]
    public void Planner_refuses_with_no_phone()
    {
        var plan = RecoveryPlanner.Plan(Array.Empty<DetectedDevice>(), Package950(), NoBlockers, @"C:\logs");
        Assert.False(plan.CanRun);
        Assert.Contains("No Lumia", plan.Refusal);
    }

    [Fact]
    public void Planner_refuses_two_edl_devices()
    {
        var second = Dev(@"USB\VID_05C6&PID_9008\5&9Z9Z9Z&0&2", "Care Suite Emergency Connectivity");
        var plan = RecoveryPlanner.Plan(new[] { Edl, second }, Package950(), NoBlockers, @"C:\logs");
        Assert.False(plan.CanRun);
        Assert.Contains("exactly one phone", plan.Refusal);
    }

    [Fact]
    public void Planner_refuses_edl_phone_plus_another_phone()
    {
        var plan = RecoveryPlanner.Plan(new[] { Edl, NormalPhone }, Package950(), NoBlockers, @"C:\logs");
        Assert.False(plan.CanRun);
    }

    [Fact]
    public void Planner_counts_a_composite_phone_once()
    {
        var iface = Dev(@"USB\VID_045E&PID_0A02&MI_00\6&ABC&0&0000", "Lumia BootMgr");
        var plan = RecoveryPlanner.Plan(new[] { FlashPhone, iface }, Package950(), NoBlockers, @"C:\logs");
        Assert.True(plan.CanRun, plan.Refusal);
    }

    [Fact]
    public void Planner_blockers_refuse_but_still_show_the_commands()
    {
        var blockers = RecoveryPlanner.FindBlockers(new[] { "explorer", "WPinternals" }, new Thor2Install { Found = true, EmergencyDriverInstalled = true });
        var plan = RecoveryPlanner.Plan(new[] { Edl }, Package950(), blockers, @"C:\logs");
        Assert.False(plan.CanRun);
        Assert.Contains("WPinternals", plan.Refusal);
        Assert.Equal(3, plan.Steps.Count);
    }

    [Fact]
    public void Planner_refuses_an_invalid_package()
    {
        var pkg = Package950();
        pkg.Problems.Add("bad");
        var plan = RecoveryPlanner.Plan(new[] { Edl }, pkg, NoBlockers, @"C:\logs");
        Assert.False(plan.CanRun);
        Assert.Contains("did not pass", plan.Refusal);
    }

    [Fact]
    public void Blockers_cover_missing_thor2_driver_and_com_port()
    {
        var com = Dev(@"USB\VID_05C6&PID_9008\5&1", "Qualcomm HS-USB QDLoader 9008 (COM5)");
        var b = RecoveryPlanner.FindBlockers(new[] { "WindowsDeviceRecoveryTool", "thor2" },
            new Thor2Install { Found = false, EmergencyDriverInstalled = false }, new[] { com });
        Assert.Contains(b, x => x.Problem.Contains("Windows Device Recovery Tool is running"));
        Assert.Contains(b, x => x.Problem.Contains("Another thor2"));
        Assert.Contains(b, x => x.Problem.Contains("thor2.exe was not found"));
        Assert.Contains(b, x => x.Problem.Contains("emergencydownload.inf"));
        Assert.Contains(b, x => x.Problem.Contains("COM port"));
    }

    [Fact]
    public void Blockers_none_when_everything_is_ready()
    {
        var b = RecoveryPlanner.FindBlockers(new[] { "explorer", "WMBE" }, new Thor2Install { Found = true, EmergencyDriverInstalled = true }, new[] { Edl });
        Assert.Empty(b);
    }

    // ================================= Thor2Locator ==================================

    [Fact]
    public void Locator_detects_the_emergency_driver_in_pnputil_output()
    {
        Assert.True(Thor2Locator.DriverListContainsEmergencyDriver("Published Name: oem61.inf\r\nOriginal Name:      emergencydownload.inf\r\n"));
        Assert.False(Thor2Locator.DriverListContainsEmergencyDriver("Original Name: caresuiteconnectivity.inf"));
        Assert.False(Thor2Locator.DriverListContainsEmergencyDriver(null));
    }

    [Fact]
    public void Locator_rejects_missing_and_non_thor2_files()
    {
        Assert.False(Thor2Locator.Inspect(@"C:\does\not\exist\thor2.exe").Found);
        var notThor2 = Thor2Locator.Inspect(typeof(object).Assembly.Location);
        Assert.False(notThor2.Found);
        Assert.Contains("is not thor2", notThor2.Error);
    }

    [Fact]
    public void Locator_override_is_used_and_flagged()
    {
        var r = Thor2Locator.Locate(@"C:\does\not\exist\thor2.exe");
        Assert.True(r.FromOverride);
        Assert.False(r.Found);
    }

    // ============================== BrickRecoveryEngine ==============================

    [Fact]
    public async System.Threading.Tasks.Task Engine_refuses_an_invalid_package_before_touching_anything()
    {
        var log = new ActivityLog();
        var runner = new ProcessRunner(log);
        var engine = new BrickRecoveryEngine(runner, new DeviceDetectionEngine(new PowerShellRunner(runner, log), log), log);
        var pkg = Package950();
        pkg.Problems.Add("bad");
        var r = await engine.RunAsync(pkg, new Thor2Install { Found = true, Path = "thor2.exe" }, "RECOVER RM-1104");
        Assert.False(r.Succeeded);
        Assert.Null(r.LogFolder);
        Assert.Empty(r.Stages);
    }

    [Fact]
    public void Token_names_the_product_code() =>
        Assert.Equal("RECOVER RM-1104", RecoveryPlanner.RequiredToken("rm-1104"));
}
