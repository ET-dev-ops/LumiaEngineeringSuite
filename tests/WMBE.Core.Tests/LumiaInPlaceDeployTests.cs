using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>
/// In-place Lumia WOA deployment: keep every firmware partition, replace only Windows 10 Mobile's
/// MainOS/Data. The layouts below are the user's real, WPinternals-unlocked Lumia 950 (RM-1104), read
/// with Get-Partition on 2026-12-07 (offsets and sizes in bytes).
/// </summary>
public class LumiaInPlaceDeployTests
{
    private const long Gb = 1024L * 1024 * 1024;
    private const long DiskBytes = 31268536320;          // 61071360 sectors
    private const ulong LastUsable = 61071360 - 34;

    private static readonly (string Name, long Offset, long Size)[] Firmware =
    {
        ("IS_UNLOCKED", 32768, 512),
        ("DPP", 2097152, 8388608), ("MODEM_FSG", 10485760, 1572864), ("MODEM_FS1", 12582912, 1572864),
        ("MODEM_FS2", 14680064, 1572864), ("MODEM_FSC", 16777216, 16384), ("DDR", 18874368, 1048576),
        ("SEC", 20971520, 131072), ("APDP", 23068672, 262144), ("MSADP", 25165824, 262144), ("DPO", 27262976, 16384),
        ("LogFS", 29360128, 16777216), ("SSD", 46137344, 16384), ("BACKUP_BS_NV", 48234496, 262144),
        ("UEFI_BS_NV", 48496640, 262144), ("UEFI_RT_NV", 50331648, 262144), ("LIMITS", 52428800, 16384),
        ("SBL1", 54525952, 1048576), ("PMIC", 56623104, 524288), ("DBI", 58720256, 49152), ("UEFI", 60817408, 2097152),
        ("RPM", 62914560, 512000), ("TZ", 65011712, 1048576), ("HYP", 67108864, 512000), ("WINSECAPP", 69206016, 524288),
        ("TZAPPS", 71303168, 16777216), ("BACKUP_SBL1", 88080384, 1048576), ("BACKUP_PMIC", 90177536, 524288),
        ("BACKUP_DBI", 92274688, 49152), ("BACKUP_UEFI", 94371840, 2097152), ("BACKUP_RPM", 96468992, 512000),
        ("BACKUP_TZ", 98566144, 1048576), ("BACKUP_HYP", 100663296, 512000), ("BACKUP_WINSECAPP", 102760448, 524288),
        ("BACKUP_TZAPPS", 104857600, 16777216), ("PLAT", 121634816, 8388608), ("EFIESP", 130023424, 33554432),
        ("MMOS", 163577856, 6291456),
    };

    private static GptPartition Part(int i, string name, long offset, long size, Guid? type = null) => new()
    {
        Number = i + 1, EntryIndex = i, Name = name,
        TypeGuid = type ?? GptTypes.BasicData,
        UniqueGuid = new Guid(i + 1, 0x950, 0x1104, 1, 2, 3, 4, 5, 6, 7, 8),
        FirstLba = (ulong)(offset / 512), LastLba = (ulong)((offset + size) / 512) - 1, SizeBytes = size
    };

    private static GptLayout Layout(bool unlocked, params (string Name, long Offset, long Size, Guid Type)[] tail)
    {
        var l = new GptLayout
        {
            IsValid = true, SectorSize = 512, DiskGuid = Guid.Parse("ae420040-13dd-41f2-ae7f-0dc35854c8d7"),
            FirstUsableLba = 34, LastUsableLba = LastUsable
        };
        int i = 0;
        foreach (var (n, o, s) in Firmware)
        {
            if (!unlocked && n == "IS_UNLOCKED") continue;
            l.Partitions.Add(Part(i++, n, o, s));
        }
        foreach (var (n, o, s, t) in tail) l.Partitions.Add(Part(i++, n, o, s, t));
        return l;
    }

    // As flashed: Windows 10 Mobile's MainOS + Data fill the tail.
    private static GptLayout Stock950(bool unlocked = true) => Layout(unlocked,
        ("MainOS", 0x54000L * 512, (0x5D3800L - 0x54000) * 512, GptTypes.BasicData),
        ("Data", 0x5D4000L * 512, ((long)LastUsable + 1 - 0x5D4000) * 512, GptTypes.BasicData));

    // After a WOA Deployer run (what the phone holds right now).
    private static GptLayout WoaDeployed950() => Layout(true,
        ("SYSTEM", 170000384, 104857600, GptTypes.Esp),
        ("MSR", 274989056, 16777216, GptTypes.MicrosoftReserved),
        ("Windows", 291897344, 30976507904, GptTypes.BasicData));

    // ---------------- Planner ----------------

    [Fact]
    public void Stock_950_plan_removes_only_MainOS_and_Data()
    {
        var plan = LumiaInPlacePlanner.Build(Stock950(), DiskBytes);

        Assert.True(plan.IsValid, plan.Summary);
        Assert.True(plan.BootloaderUnlocked);
        Assert.Equal(new[] { "MainOS", "Data" }, plan.Remove.Select(r => r.Name));
        Assert.Equal(Firmware.Length, plan.Preserve.Count);
        foreach (var critical in new[] { "SBL1", "UEFI", "TZ", "RPM", "DPP", "MODEM_FSG", "EFIESP", "MMOS", "PLAT", "UEFI_BS_NV", "BACKUP_SBL1" })
            Assert.Contains(plan.Preserve, p => p.Name == critical);
        Assert.Equal("EFIESP", plan.EfiEsp!.Name);
    }

    [Fact]
    public void New_partitions_start_right_after_MMOS_aligned_to_1MiB()
    {
        var plan = LumiaInPlacePlanner.Build(Stock950(), DiskBytes);

        Assert.Equal(new[] { "SYSTEM", "MSR", "Windows" }, plan.Create.Select(c => c.Name));
        Assert.Equal(169869312, plan.Create[0].OffsetBytes);                 // MMOS ends exactly at 162 MiB
        Assert.Equal(GptTypes.Esp, plan.Create[0].TypeGuid);
        Assert.Equal(100L * 1024 * 1024, plan.Create[0].SizeBytes);
        Assert.Equal(GptTypes.MicrosoftReserved, plan.Create[1].TypeGuid);
        Assert.Equal(plan.Create[0].OffsetBytes + plan.Create[0].SizeBytes, plan.Create[1].OffsetBytes);
        Assert.Equal(0, plan.Create[2].SizeBytes);                            // rest of the disk
        Assert.All(plan.Create, c => Assert.Equal(0, c.OffsetBytes % (1024 * 1024)));
        Assert.InRange(plan.WindowsBytes, 28 * Gb, 29 * Gb);
    }

    [Fact]
    public void Redeploy_over_a_WOA_layout_replaces_SYSTEM_MSR_and_Windows()
    {
        var plan = LumiaInPlacePlanner.Build(WoaDeployed950(), DiskBytes);

        Assert.True(plan.IsValid, plan.Summary);
        Assert.Equal(new[] { "SYSTEM", "MSR", "Windows" }, plan.Remove.Select(r => r.Name));
        Assert.Equal(169869312, plan.Create[0].OffsetBytes);
    }

    [Fact]
    public void Locked_bootloader_is_refused()
    {
        var plan = LumiaInPlacePlanner.Build(Stock950(unlocked: false), DiskBytes);
        Assert.False(plan.IsValid);
        Assert.False(plan.BootloaderUnlocked);
        Assert.Contains(plan.Errors, e => e.Contains("WPinternals"));
    }

    [Fact]
    public void Keeping_Windows_10_Mobile_is_refused_for_now()
    {
        var plan = LumiaInPlacePlanner.Build(Stock950(), DiskBytes, SpaceAllocationMode.KeepMobile);
        Assert.False(plan.IsValid);
        Assert.Contains(plan.Errors, e => e.Contains("not supported"));
    }

    [Fact]
    public void Removable_partition_before_firmware_is_refused()
    {
        var l = Stock950();
        // A stray "Windows" partition in the gap between MODEM_FSC and DDR: removing it would leave a
        // hole in the middle of the firmware, so the planner must stop.
        l.Partitions.Add(Part(99, "Windows", 17825792, 1048576));
        var plan = LumiaInPlacePlanner.Build(l, DiskBytes);
        Assert.False(plan.IsValid);
        Assert.Contains(plan.Errors, e => e.Contains("'Windows' lies before"));
    }

    [Fact]
    public void Ordinary_windows_disk_is_not_planned()
    {
        var l = new GptLayout { IsValid = true, SectorSize = 512, FirstUsableLba = 34, LastUsableLba = LastUsable };
        l.Partitions.Add(Part(0, "SYSTEM", 1048576, 104857600, GptTypes.Esp));
        l.Partitions.Add(Part(1, "Windows", 122683392, 20 * Gb));
        var plan = LumiaInPlacePlanner.Build(l, DiskBytes);
        Assert.False(plan.IsValid);
        Assert.Contains(plan.Errors, e => e.Contains("Lumia firmware layout"));
    }

    [Fact]
    public void Too_little_space_is_refused()
    {
        var l = Stock950();
        l.LastUsableLba = (ulong)(12 * Gb / 512);
        l.Partitions.Single(p => p.Name == "Data").LastLba = l.LastUsableLba;
        var plan = LumiaInPlacePlanner.Build(l, 12 * Gb + 1024 * 1024);
        Assert.False(plan.IsValid);
        Assert.Contains(plan.Errors, e => e.Contains("minimum"));
    }

    [Fact]
    public void Unreadable_table_is_refused()
    {
        Assert.False(LumiaInPlacePlanner.Build(null, DiskBytes).IsValid);
        Assert.False(LumiaInPlacePlanner.Build(new GptLayout { IsValid = false, Error = "bad CRC" }, DiskBytes).IsValid);
    }

    [Fact]
    public void Fingerprint_detects_any_change()
    {
        var a = LumiaInPlacePlanner.Fingerprint(Stock950());
        Assert.Equal(a, LumiaInPlacePlanner.Fingerprint(Stock950()));

        var moved = Stock950();
        moved.Partitions.Single(p => p.Name == "Data").LastLba--;
        Assert.NotEqual(a, LumiaInPlacePlanner.Fingerprint(moved));

        var attr = Stock950();
        attr.Partitions.Single(p => p.Name == "EFIESP").Attributes = 1;
        Assert.NotEqual(a, LumiaInPlacePlanner.Fingerprint(attr));
    }

    // ---------------- Post-repartition verification ----------------

    private static GptLayout AfterRepartition(LumiaDeployPlan plan, Action<GptLayout>? tamper = null)
    {
        var l = Stock950();
        l.Partitions.RemoveAll(p => plan.Remove.Any(r => r.UniqueGuid == p.UniqueGuid));
        int i = 200;
        foreach (var c in plan.Create)
        {
            long size = c.SizeBytes > 0 ? c.SizeBytes : ((long)LastUsable + 1) * 512 - c.OffsetBytes;
            l.Partitions.Add(new GptPartition
            {
                Number = i, EntryIndex = i, Name = "", TypeGuid = c.TypeGuid, UniqueGuid = Guid.NewGuid(),
                FirstLba = (ulong)(c.OffsetBytes / 512), LastLba = (ulong)((c.OffsetBytes + size) / 512) - 1, SizeBytes = size
            });
            i++;
        }
        tamper?.Invoke(l);
        return l;
    }

    [Fact]
    public void Verify_accepts_the_planned_result()
    {
        var plan = LumiaInPlacePlanner.Build(Stock950(), DiskBytes);
        Assert.True(LumiaInPlacePlanner.VerifyAfterRepartition(plan, AfterRepartition(plan), out var problems),
            string.Join(" ", problems));
    }

    [Fact]
    public void Verify_rejects_a_changed_firmware_partition()
    {
        var plan = LumiaInPlacePlanner.Build(Stock950(), DiskBytes);
        var after = AfterRepartition(plan, l => l.Partitions.Single(p => p.Name == "SBL1").FirstLba++);
        Assert.False(LumiaInPlacePlanner.VerifyAfterRepartition(plan, after, out var problems));
        Assert.Contains(problems, p => p.Contains("SBL1"));
    }

    [Fact]
    public void Verify_rejects_a_missing_firmware_partition_or_leftover_data()
    {
        var plan = LumiaInPlacePlanner.Build(Stock950(), DiskBytes);
        var missing = AfterRepartition(plan, l => l.Partitions.RemoveAll(p => p.Name == "EFIESP"));
        Assert.False(LumiaInPlacePlanner.VerifyAfterRepartition(plan, missing, out var p1));
        Assert.Contains(p1, p => p.Contains("EFIESP"));

        var leftover = AfterRepartition(plan, l => l.Partitions.Add(Stock950().Partitions.Single(p => p.Name == "Data")));
        Assert.False(LumiaInPlacePlanner.VerifyAfterRepartition(plan, leftover, out var p2));
        Assert.Contains(p2, p => p.Contains("Data"));
    }

    // ---------------- Partition scripts ----------------

    [Fact]
    public void Scripts_never_clear_initialise_or_convert_the_disk()
    {
        var plan = LumiaInPlacePlanner.Build(Stock950(), DiskBytes);
        var scripts = plan.Remove.Select(r => LumiaPartitionScripts.Remove(2, plan.DiskGuid, r, 512))
            .Concat(plan.Create.Select(c => LumiaPartitionScripts.Create(2, plan.DiskGuid, c, 'S')))
            .Append(LumiaPartitionScripts.Mount(2, plan.DiskGuid, plan.EfiEsp!.UniqueGuid, 'E'))
            .ToList();
        foreach (var s in scripts)
        {
            Assert.DoesNotContain("Clear-Disk", s, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Initialize-Disk", s, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("diskpart", s, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("clean", s, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Set-Disk", s, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("{ae420040-13dd-41f2-ae7f-0dc35854c8d7}", s);   // disk GUID guard
            Assert.Contains($"exit {LumiaPartitionScripts.ExitDiskChanged}", s);
        }
    }

    [Fact]
    public void Remove_script_matches_guid_offset_and_size()
    {
        var plan = LumiaInPlacePlanner.Build(Stock950(), DiskBytes);
        var data = plan.Remove.Single(r => r.Name == "Data");
        var s = LumiaPartitionScripts.Remove(2, plan.DiskGuid, data, 512);
        Assert.Contains(data.UniqueGuid.ToString("B"), s);
        Assert.Contains($"$p.Offset -ne {0x5D4000L * 512}", s);
        Assert.Contains($"$p.Size -ne {((long)LastUsable + 1 - 0x5D4000) * 512}", s);
        Assert.Contains("Remove-Partition -DiskNumber $d -PartitionNumber $p.PartitionNumber -Confirm:$false", s);
    }

    [Fact]
    public void Create_script_uses_exact_offset_type_and_format()
    {
        var plan = LumiaInPlacePlanner.Build(Stock950(), DiskBytes);
        var esp = LumiaPartitionScripts.Create(2, plan.DiskGuid, plan.Create[0], 'S');
        Assert.Contains("New-Partition -DiskNumber $d -Offset 169869312 -Size 104857600 -GptType '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'", esp);
        Assert.Contains("-AccessPath 'S:\\'", esp);
        Assert.Contains("-FileSystem FAT32", esp);

        var msr = LumiaPartitionScripts.Create(2, plan.DiskGuid, plan.Create[1], null);
        Assert.DoesNotContain("Format-Volume", msr);
        Assert.DoesNotContain("AccessPath", msr);

        var win = LumiaPartitionScripts.Create(2, plan.DiskGuid, plan.Create[2], 'W');
        Assert.Contains("-UseMaximumSize", win);
        Assert.Contains("-FileSystem NTFS", win);
    }

    [Fact]
    public void Created_output_is_parsed()
    {
        Assert.True(LumiaPartitionScripts.TryParseCreated("noise\r\nCREATED 37 {3513621c-1667-4019-9035-f40927335a43}\r\n", out var n, out var g));
        Assert.Equal(37, n);
        Assert.Equal(Guid.Parse("3513621c-1667-4019-9035-f40927335a43"), g);
        Assert.False(LumiaPartitionScripts.TryParseCreated("REMOVED #41", out _, out _));
    }

    [Fact]
    public void Drive_letters_skip_used_and_system_letters()
    {
        Assert.Equal(new[] { 'S', 'W', 'E' }, LumiaPartitionScripts.PickLetters(new[] { 'C', 'D' }, 3));
        var picked = LumiaPartitionScripts.PickLetters(new[] { 'S', 'W', 'E', 'Z' }, 2);
        Assert.Equal(new[] { 'Y', 'X' }, picked);
        Assert.DoesNotContain('C', LumiaPartitionScripts.PickLetters("DEFGHIJKLMNOPQRSTUVWXYZ".ToCharArray(), 0));
        Assert.Throws<InvalidOperationException>(() => LumiaPartitionScripts.PickLetters("DEFGHIJKLMNOPQRSTUVWXYZ".ToCharArray(), 1));
    }

    // ---------------- BCD commands ----------------

    private static string Join(BcdStep s) => string.Join(" ", s.Args);

    [Fact]
    public void EfiEsp_commands_mirror_WOA_Deployer()
    {
        var steps = LumiaBootCommands.EfiEspCommands(@"F:\EFI\Microsoft\Boot\BCD", "f", installDeveloperMenu: true);
        var all = steps.Select(Join).ToList();
        Assert.All(steps, s => Assert.Equal(new[] { "/store", @"F:\EFI\Microsoft\Boot\BCD" }, s.Args.Take(2)));
        Assert.Contains(all, a => a.EndsWith("{7619dcca-fafe-11d9-b411-000476eba25f} path \\EFI\\boot\\BootShim.efi"));
        Assert.Contains(all, a => a.EndsWith("{7619dcca-fafe-11d9-b411-000476eba25f} device partition=F:"));
        Assert.Contains(all, a => a.EndsWith("{bootmgr} default {7619dcca-fafe-11d9-b411-000476eba25f}"));
        Assert.Contains(all, a => a.EndsWith("{7619dccc-fafe-11d9-b411-000476eba25f} path \\Windows\\System32\\BOOT\\developermenu.efi"));
        Assert.NotNull(steps[0].SkipIfProbeSucceeds);                         // create only when missing
        Assert.True(steps.Single(s => Join(s).Contains("customactions") && !Join(s).Contains("first")).MayFail);
    }

    [Fact]
    public void EfiEsp_commands_without_developer_menu()
    {
        var all = LumiaBootCommands.EfiEspCommands(@"F:\BCD", "F:", installDeveloperMenu: false).Select(Join);
        Assert.DoesNotContain(all, a => a.Contains("7619dccc"));
    }

    [Fact]
    public void Windows_store_commands_build_a_complete_store()
    {
        var steps = LumiaBootCommands.WindowsStoreCommands(@"S:\EFI\Microsoft\Boot\BCD", "S:", @"W:\");
        var all = steps.Select(Join).ToList();
        Assert.Equal(@"/createstore S:\EFI\Microsoft\Boot\BCD", all[0]);
        Assert.Contains(all, a => a.EndsWith("{bootmgr} device partition=S:"));
        Assert.Contains(all, a => a.EndsWith($"/create {LumiaBootCommands.WindowsLoaderEntry} /d Windows /application osloader"));
        Assert.Contains(all, a => a.EndsWith($"{LumiaBootCommands.WindowsLoaderEntry} osdevice partition=W:"));
        Assert.Contains(all, a => a.EndsWith($"{LumiaBootCommands.WindowsLoaderEntry} path \\Windows\\system32\\winload.efi"));
        Assert.Contains(all, a => a.EndsWith($"{{bootmgr}} default {LumiaBootCommands.WindowsLoaderEntry}"));
        Assert.All(steps, s => Assert.False(s.MayFail));

        var opts = LumiaBootCommands.WoaLoaderOptions(@"S:\EFI\Microsoft\Boot\BCD").Select(Join).ToList();
        Assert.Contains(opts, a => a.EndsWith("{default} testsigning on"));
        Assert.Contains(opts, a => a.EndsWith("{default} nointegritychecks on"));
    }

    [Theory]
    [InlineData("e", "E:")]
    [InlineData("E:", "E:")]
    [InlineData(@"e:\", "E:")]
    public void Drive_normalisation(string input, string expected) => Assert.Equal(expected, LumiaBootCommands.NormalizeDrive(input));

    [Theory]
    [InlineData("")]
    [InlineData("EF")]
    [InlineData(@"\\server\share")]
    [InlineData("1:")]
    public void Bad_drive_is_rejected(string input) => Assert.Throws<ArgumentException>(() => LumiaBootCommands.NormalizeDrive(input));

    // ---------------- WOA file validation ----------------

    private sealed class TempDir : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "les-woa-" + Guid.NewGuid().ToString("N"));
        public string Downloaded => Path.Combine(Root, "Downloaded");
        public TempDir() => Directory.CreateDirectory(Downloaded);
        public void File(string rel) { var p = Path.Combine(Downloaded, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); System.IO.File.WriteAllText(p, "x"); }
        public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
    }

    private static void FullPackage(TempDir t, LumiaModelDescriptor m)
    {
        t.File(LumiaWoaPackageValidator.UefiElfRelative(m));
        t.File(LumiaWoaPackageValidator.BootShimRelative);
        foreach (var d in LumiaWoaPackageValidator.DriverPackagesFor(m)) t.File(Path.Combine(d, "sub", "driver.inf"));
    }

    [Fact]
    public void Complete_950_package_is_accepted_and_finds_the_developer_menu()
    {
        using var t = new TempDir();
        FullPackage(t, LumiaModelCatalog.Lumia950);
        var dev = Path.Combine(t.Root, "Core", "Developer Menu");
        Directory.CreateDirectory(dev);
        System.IO.File.WriteAllText(Path.Combine(dev, "developermenu.efi"), "x");

        var pkg = LumiaWoaPackageValidator.Validate(t.Downloaded, LumiaModelCatalog.Lumia950);
        Assert.True(pkg.Ok, string.Join("; ", pkg.Missing));
        Assert.Equal(dev, pkg.DeveloperMenuFolder);
        Assert.Equal(LumiaWoaPackageValidator.DriverPackagesFor(LumiaModelCatalog.Lumia950).Count, pkg.DriverFolders.Count);
        Assert.EndsWith(@"MSM8992.UEFI.Lumia.950\ELF\UEFI.elf", pkg.UefiElfPath);
    }

    [Fact]
    public void XL_files_are_rejected_for_a_950()
    {
        using var t = new TempDir();
        FullPackage(t, LumiaModelCatalog.Lumia950Xl);
        var pkg = LumiaWoaPackageValidator.Validate(t.Downloaded, LumiaModelCatalog.Lumia950);
        Assert.False(pkg.Ok);
        Assert.Contains(pkg.Missing, m => m.Contains("950 XL") && m.Contains("will not boot"));
        Assert.Contains(pkg.Missing, m => m.Contains("DEVICE.SOC_QC899X.TALKMAN"));
    }

    [Fact]
    public void Driver_folder_without_inf_files_counts_as_missing()
    {
        using var t = new TempDir();
        FullPackage(t, LumiaModelCatalog.Lumia950);
        var dir = Path.Combine(t.Downloaded, "HARDWARE.CAMERA.MMO_8992");
        Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var pkg = LumiaWoaPackageValidator.Validate(t.Downloaded, LumiaModelCatalog.Lumia950);
        Assert.False(pkg.Ok);
        Assert.Contains(pkg.Missing, m => m.Contains("HARDWARE.CAMERA.MMO_8992"));
        Assert.Contains(pkg.Warnings, w => w.Contains("Developer Menu"));
    }

    [Fact]
    public void Driver_package_names_follow_the_model()
    {
        var talkman = LumiaWoaPackageValidator.DriverPackagesFor(LumiaModelCatalog.Lumia950);
        Assert.Contains("DEVICE.SOC_QC899X.TALKMAN_DESKTOP", talkman);
        Assert.Contains("PLATFORM.SOC_QC899X.8992_MINIMAL", talkman);
        Assert.DoesNotContain(talkman, n => n.Contains("CITYMAN") || n.Contains("8994"));
        var cityman = LumiaWoaPackageValidator.DriverPackagesFor(LumiaModelCatalog.Lumia950Xl);
        Assert.Contains("HARDWARE.CAMERA.MMO_8994", cityman);
    }

    [Fact]
    public void No_model_or_folder_is_reported()
    {
        Assert.False(LumiaWoaPackageValidator.Validate(@"C:\", null).Ok);
        Assert.False(LumiaWoaPackageValidator.Validate(null, LumiaModelCatalog.Lumia950).Ok);
    }

    // ---------------- Continue an interrupted deployment ----------------

    // What LES left on the phone on 2026-12-07 when it stopped at "Install drivers": Windows' default GPT
    // names, SYSTEM right after MMOS (162 MiB), MSR, then Windows to the end of the disk.
    private static GptLayout LesDeployed950() => Layout(true,
        ("EFI system partition", 169869312, 104857600, GptTypes.Esp),
        ("Microsoft reserved partition", 274726912, 16777216, GptTypes.MicrosoftReserved),
        ("Basic data partition", 291504128, ((long)LastUsable + 1) * 512 - 291504128 - 1048576, GptTypes.BasicData));

    [Fact]
    public void Continue_recognises_the_layout_LES_left_after_a_failed_driver_step()
    {
        var s = LumiaInPlacePlanner.AssessResume(LesDeployed950(), DiskBytes);

        Assert.True(s.IsValid, s.Summary);
        Assert.Equal(GptTypes.Esp, s.System!.TypeGuid);
        Assert.Equal(169869312UL / 512, s.System.FirstLba);
        Assert.Equal(GptTypes.MicrosoftReserved, s.Msr!.TypeGuid);
        Assert.Equal("Basic data partition", s.Windows!.Name);
        Assert.Equal("EFIESP", s.EfiEsp!.Name);
        Assert.Equal(Firmware.Length, s.FirmwarePartitionCount);
        Assert.Equal(Guid.Parse("ae420040-13dd-41f2-ae7f-0dc35854c8d7"), s.DiskGuid);
        Assert.Contains("will not be changed", s.Summary);
    }

    [Fact]
    public void Continue_accepts_a_phone_WOA_Deployer_repartitioned()
    {
        var s = LumiaInPlacePlanner.AssessResume(WoaDeployed950(), DiskBytes);
        Assert.True(s.IsValid, s.Summary);
        Assert.Equal("SYSTEM", s.System!.Name);
        Assert.Equal("Windows", s.Windows!.Name);
    }

    [Fact]
    public void Continue_refuses_a_phone_that_still_has_Windows_10_Mobile()
    {
        var s = LumiaInPlacePlanner.AssessResume(Stock950(), DiskBytes);
        Assert.False(s.IsValid);
        Assert.Contains("Windows 10 Mobile", s.Summary);
    }

    [Fact]
    public void Continue_refuses_a_locked_phone()
    {
        var l = LesDeployed950();
        l.Partitions.RemoveAll(p => p.Name == "IS_UNLOCKED");
        Assert.False(LumiaInPlacePlanner.AssessResume(l, DiskBytes).IsValid);
    }

    [Fact]
    public void Continue_refuses_a_tail_without_an_MSR()
    {
        var l = Layout(true,
            ("SYSTEM", 169869312, 104857600, GptTypes.Esp),
            ("Windows", 291504128, 30000000000, GptTypes.BasicData));
        var s = LumiaInPlacePlanner.AssessResume(l, DiskBytes);
        Assert.False(s.IsValid);
        Assert.Contains("exactly one", s.Summary);
    }

    [Fact]
    public void Continue_refuses_two_Windows_partitions()
    {
        var l = Layout(true,
            ("SYSTEM", 169869312, 104857600, GptTypes.Esp),
            ("MSR", 274726912, 16777216, GptTypes.MicrosoftReserved),
            ("Windows", 291504128, 20L * Gb, GptTypes.BasicData),
            ("Basic data partition", 291504128 + 20L * Gb, 5L * Gb, GptTypes.BasicData));
        Assert.False(LumiaInPlacePlanner.AssessResume(l, DiskBytes).IsValid);
    }

    [Fact]
    public void Continue_refuses_an_unreadable_partition_table()
    {
        Assert.False(LumiaInPlacePlanner.AssessResume(null, DiskBytes).IsValid);
        Assert.False(LumiaInPlacePlanner.AssessResume(new GptLayout { IsValid = false, Error = "bad CRC" }, DiskBytes).IsValid);
    }

    [Fact]
    public void Continue_token_differs_from_the_deploy_token()
    {
        Assert.Equal("CONTINUE ON LUMIA DISK 2", LumiaDeploymentEngine.RequiredContinueToken(2));
        Assert.NotEqual(LumiaDeploymentEngine.RequiredConfirmationToken(2), LumiaDeploymentEngine.RequiredContinueToken(2));
    }

    [Theory]
    [InlineData("LETTER W EXISTING\r\n", 'W', true)]
    [InlineData("noise\nLETTER s ADDED\n", 'S', false)]
    public void Mount_output_is_parsed(string output, char letter, bool existing)
    {
        Assert.True(LumiaPartitionScripts.TryParseMounted(output, out var l, out var e));
        Assert.Equal(letter, l);
        Assert.Equal(existing, e);
    }

    [Theory]
    [InlineData("NOT FOUND")]
    [InlineData("LETTER  EXISTING")]
    [InlineData("LETTER WW ADDED")]
    [InlineData("")]
    public void Bad_mount_output_is_rejected(string output) =>
        Assert.False(LumiaPartitionScripts.TryParseMounted(output, out _, out _));

    // ---------------- Driver injection ----------------

    private const string WoaRoot = @"C:\Users\USER\Desktop\Lumia\Lumia 950\WOA.Deployer";
    private static string Bundled(string arch) => Path.Combine(WoaRoot, "Core", "Tools", arch, "DISM", "dism.exe");

    [Fact]
    public void Drivers_use_WOA_Deployers_bundled_DISM_first_on_an_x64_PC()
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Bundled("x86"), Bundled("amd64"), Bundled("arm64") };
        var c = LumiaDriverTools.DismCandidates(WoaRoot + @"\Downloaded", System.Runtime.InteropServices.Architecture.X64, present.Contains);
        Assert.Equal(new[] { Bundled("x86"), Bundled("amd64"), LumiaDriverTools.SystemDism }, c);
    }

    [Fact]
    public void Drivers_prefer_the_arm64_DISM_on_an_ARM64_PC()
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Bundled("x86"), Bundled("arm64") };
        var c = LumiaDriverTools.DismCandidates(WoaRoot + @"\Downloaded\", System.Runtime.InteropServices.Architecture.Arm64, present.Contains);
        Assert.Equal(new[] { Bundled("arm64"), Bundled("x86"), LumiaDriverTools.SystemDism }, c);
    }

    [Fact]
    public void Drivers_find_the_bundled_DISM_when_the_WOA_root_itself_is_selected()
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Bundled("x86") };
        var c = LumiaDriverTools.DismCandidates(WoaRoot, System.Runtime.InteropServices.Architecture.X64, present.Contains);
        Assert.Equal(new[] { Bundled("x86"), LumiaDriverTools.SystemDism }, c);
    }

    [Fact]
    public void Drivers_fall_back_to_Windows_DISM_without_WOA_tools()
    {
        Assert.Equal(new[] { "dism.exe" }, LumiaDriverTools.DismCandidates(@"D:\drivers", System.Runtime.InteropServices.Architecture.X64, _ => false));
        Assert.Equal(new[] { "dism.exe" }, LumiaDriverTools.DismCandidates(null, System.Runtime.InteropServices.Architecture.X64, _ => true));
    }

    [Fact]
    public void Add_driver_arguments_put_global_options_before_the_command()
    {
        var a = LumiaDriverTools.AddDriverArguments('w', @"C:\WOA\Downloaded\HARDWARE.INPUT.SYNAPTICS_RMI4_F12_WIN10", @"C:\B\dism-drivers.log");
        Assert.Equal(new[]
        {
            @"/Image:W:\", @"/LogPath:C:\B\dism-drivers.log", "/Add-Driver",
            @"/Driver:C:\WOA\Downloaded\HARDWARE.INPUT.SYNAPTICS_RMI4_F12_WIN10", "/Recurse"
        }, a);
        Assert.DoesNotContain(LumiaDriverTools.AddDriverArguments('W', @"C:\d", null), x => x.StartsWith("/LogPath"));
    }

    [Fact]
    public void DISM_log_errors_are_extracted_from_the_real_failure()
    {
        // From C:\Windows\Logs\DISM\dism.log, 2026-12-07, host DISM 10.0.26100 on the ARM64 22000 image.
        const string log =
            "2026-12-07 17:51:55, Info                  DISM   DISM OS Provider: PID=11912 TID=23364 Setting SystemPath to W:\\ - CDISMOSServiceManager::SetSystemPath\r\n" +
            "2026-12-07 17:51:55, Error                 DISM   DISM OS Provider: PID=11912 TID=23364 Failed trying to determine the OS Version. HRESULT=0x80070057 - CDISMOSServiceManager::get_OSVersion\r\n" +
            "2026-12-07 17:51:55, Info                  DISM   DISM.EXE: <----- Ending Dism.exe session ----->\r\n" +
            "2026-12-07 17:51:55, Warning               DISM   something minor\r\n";
        var e = LumiaDriverTools.DismLogErrors(log);
        var only = Assert.Single(e);
        Assert.StartsWith("DISM OS Provider:", only);
        Assert.Contains("HRESULT=0x80070057", only);
        Assert.Empty(LumiaDriverTools.DismLogErrors(null));
        Assert.Empty(LumiaDriverTools.DismLogErrors("no errors here\nError at start of line without timestamp"));
    }

    [Fact]
    public void OS_version_failure_tells_the_user_to_start_LES_themselves()
    {
        var hint = LumiaDriverTools.ExplainDismFailure(new[]
        {
            "DISM OS Provider: PID=11912 TID=23364 Failed trying to determine the OS Version. HRESULT=0x80070057 - CDISMOSServiceManager::get_OSVersion"
        });
        Assert.NotNull(hint);
        Assert.Contains("Run as administrator", hint);
        Assert.Null(LumiaDriverTools.ExplainDismFailure(new[] { "something else failed" }));
        Assert.Null(LumiaDriverTools.ExplainDismFailure(Array.Empty<string>()));
    }

    [Fact]
    public void DISM_log_errors_keep_only_the_last_few()
    {
        var log = string.Join("\n", Enumerable.Range(1, 9).Select(i => $"2026-12-07 17:51:5{i}, Error                 DISM   failure {i}"));
        Assert.Equal(new[] { "failure 7", "failure 8", "failure 9" }, LumiaDriverTools.DismLogErrors(log, 3));
    }

    [Fact]
    public void Driver_store_check_finds_INFs_DISM_did_not_stage()
    {
        var infs = new[]
        {
            @"C:\WOA\Downloaded\HARDWARE.INPUT.SYNAPTICS_RMI4_F12_WIN10\SynapticsTouch.inf",
            @"C:\WOA\Downloaded\HARDWARE.INPUT.SYNAPTICS_RMI4_F12_WIN10\SynapticsHid01.inf",
            @"C:\WOA\Downloaded\DEVICE.SOC_QC899X.TALKMAN\Settings\oled.inf",
        };
        var repo = new[] { "synaptictouch.inf_arm64_1", "synapticstouch.inf_arm64_5f3c2a1b0e9d8c7b", "oled.inf2_arm64_x", "OLED.INF_ARM64_ABC" };

        Assert.Equal(new[] { "SynapticsHid01.inf" }, LumiaDriverTools.MissingFromDriverStore(infs, repo));
        Assert.Empty(LumiaDriverTools.MissingFromDriverStore(infs.Take(1), repo));
        Assert.Equal(3, LumiaDriverTools.MissingFromDriverStore(infs, Array.Empty<string>()).Count);
    }

    [Fact]
    public void Driver_store_path_is_on_the_phone()
    {
        Assert.Equal(@"W:\Windows\System32\DriverStore\FileRepository", LumiaDriverTools.DriverStorePath('w'));
    }
}
