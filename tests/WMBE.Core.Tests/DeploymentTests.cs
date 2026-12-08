using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class DeploymentTests
{
    private const long Gb = 1024L * 1024 * 1024;

    // ---------------- PartitionPlanner ----------------

    [Fact]
    public void Plan_for_32gb_disk_is_valid_with_esp_and_windows()
    {
        var plan = PartitionPlanner.Build(2, 32 * Gb);
        Assert.True(plan.IsValid);
        Assert.Equal(2, plan.Partitions.Count); // MSR is reserved by "convert gpt", not created explicitly.

        Assert.Equal("SYSTEM", plan.Partitions[0].Name);
        Assert.Equal(PartitionPlanner.EspBytes, plan.Partitions[0].SizeBytes);
        Assert.Equal("FAT32", plan.Partitions[0].FileSystem);

        Assert.Equal("Windows", plan.Partitions[1].Name);
        Assert.Equal(32 * Gb - PartitionPlanner.EspBytes - PartitionPlanner.MsrBytes, plan.Partitions[1].SizeBytes);
        Assert.Equal("NTFS", plan.Partitions[1].FileSystem);
    }

    [Fact]
    public void Plan_script_targets_selected_disk_and_cleans()
    {
        var plan = PartitionPlanner.Build(3, 32 * Gb);
        Assert.Contains("select disk 3", plan.DiskPartScript);
        Assert.Contains("clean", plan.DiskPartScript);
        Assert.Contains("convert gpt", plan.DiskPartScript);
        Assert.Contains("create partition efi size=100", plan.DiskPartScript);
        Assert.Contains("fs=fat32", plan.DiskPartScript);
        Assert.Contains("fs=ntfs", plan.DiskPartScript);
    }

    [Fact]
    public void Plan_script_does_not_create_a_duplicate_msr_or_letter_the_esp_inline()
    {
        var plan = PartitionPlanner.Build(2, 32 * Gb);
        Assert.DoesNotContain("create partition msr", plan.DiskPartScript);
        Assert.DoesNotContain("assign letter=S", plan.DiskPartScript);
    }

    [Fact]
    public void Plan_rejects_a_disk_below_minimum()
    {
        var plan = PartitionPlanner.Build(4, 2 * Gb);
        Assert.False(plan.IsValid);
        Assert.Empty(plan.Partitions);
        Assert.NotEmpty(plan.Warnings);
    }

    // ---------------- DiskSafetyClassifier ----------------

    private static PhysicalDiskInfo Disk(long size, string bus = "USB", bool boot = false, bool sys = false, bool ro = false)
        => new() { Number = 2, FriendlyName = "Test", SizeBytes = size, BusType = bus, IsBoot = boot, IsSystem = sys, IsReadOnly = ro };

    [Fact]
    public void SystemDisk_is_blocked()
        => Assert.Equal(DiskSafety.Blocked, DiskSafetyClassifier.Classify(Disk(256 * Gb, "NVMe", sys: true), out _));

    [Fact]
    public void BootDisk_is_blocked()
        => Assert.Equal(DiskSafety.Blocked, DiskSafetyClassifier.Classify(Disk(256 * Gb, "NVMe", boot: true), out _));

    [Fact]
    public void ReadOnly_disk_is_blocked()
        => Assert.Equal(DiskSafety.Blocked, DiskSafetyClassifier.Classify(Disk(32 * Gb, ro: true), out _));

    [Fact]
    public void Small_disk_is_too_small()
        => Assert.Equal(DiskSafety.TooSmall, DiskSafetyClassifier.Classify(Disk(4 * Gb), out _));

    [Fact]
    public void Generic_usb_disk_of_plausible_size_is_eligible()
        => Assert.Equal(DiskSafety.EligibleTarget, DiskSafetyClassifier.Classify(Disk(29 * Gb), out _));

    [Fact]
    public void Non_usb_eligible_disk_warns()
        => Assert.Equal(DiskSafety.EligibleWithWarning, DiskSafetyClassifier.Classify(Disk(29 * Gb, "SATA"), out _));

    [Fact]
    public void Huge_usb_disk_warns()
        => Assert.Equal(DiskSafety.EligibleWithWarning, DiskSafetyClassifier.Classify(Disk(1024 * Gb), out _));

    // ---------------- BootConfigAnalyzer (the diagnosed-bug fix) ----------------

    [Theory]
    [InlineData(0, BootConfigResult.Ok)]
    [InlineData(193, BootConfigResult.FailedBadExeFormat)]
    [InlineData(1, BootConfigResult.FailedOther)]
    public void Bcdboot_exit_codes_map_correctly(int exit, BootConfigResult expected)
        => Assert.Equal(expected, BootConfigAnalyzer.InterpretExitCode(exit));

    [Fact]
    public void Esp_with_bcd_and_bootmgfw_is_valid()
    {
        var (ok, missing) = BootConfigAnalyzer.ValidateEsp(new[]
        {
            @"EFI\Microsoft\Boot\BCD",
            @"EFI\Microsoft\Boot\bootmgfw.efi"
        });
        Assert.True(ok);
        Assert.Empty(missing);
    }

    [Fact]
    public void Esp_with_bcd_and_fallback_loader_is_valid()
    {
        var (ok, _) = BootConfigAnalyzer.ValidateEsp(new[]
        {
            @"EFI/Microsoft/Boot/BCD",     // forward slashes normalised
            @"\EFI\Boot\bootaa64.efi"      // leading backslash trimmed
        });
        Assert.True(ok);
    }

    [Fact]
    public void Esp_missing_bcd_is_invalid()
    {
        var (ok, missing) = BootConfigAnalyzer.ValidateEsp(new[] { @"EFI\Microsoft\Boot\bootmgfw.efi" });
        Assert.False(ok);
        Assert.Contains(missing, m => m.Contains("BCD"));
    }

    [Fact]
    public void Empty_esp_reports_both_missing()
    {
        var (ok, missing) = BootConfigAnalyzer.ValidateEsp(Array.Empty<string>());
        Assert.False(ok);
        Assert.Equal(2, missing.Count);
    }

    // ---------------- Confirmation token ----------------

    [Fact]
    public void Confirmation_token_names_the_disk_number()
        => Assert.Equal("ERASE DISK 2", DeploymentEngine.RequiredConfirmationToken(Disk(29 * Gb)));
}
