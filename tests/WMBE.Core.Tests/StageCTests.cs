using System.Collections.Generic;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class StageCTests
{
    // ---------- C1: partition restore validation ----------

    private static GptLayout DeviceWithData(long dataBytes, int sectorSize = 512)
    {
        var sectors = dataBytes / sectorSize;
        var l = new GptLayout { IsValid = true, SectorSize = sectorSize };
        l.Partitions.Add(new GptPartition
        {
            Number = 1, EntryIndex = 0, Name = "Data", TypeGuid = GptTypes.BasicData,
            FirstLba = 2048, LastLba = (ulong)(2048 + sectors - 1), SizeBytes = dataBytes
        });
        return l;
    }

    private static PhysicalDiskInfo Target(int n = 2, DiskSafety safety = DiskSafety.EligibleTarget)
        => new() { Number = n, FriendlyName = "MSFT Phone MMC Stor", SizeBytes = 29_000_000_000, Safety = safety, SafetyReason = "ok" };

    [Fact]
    public void Restore_validate_ok_when_image_fits_named_partition()
    {
        var gpt = DeviceWithData(64L * 1024 * 1024);
        var plan = PartitionRestoreEngine.Validate(gpt, Target(), "Data", 10L * 1024 * 1024, 512);
        Assert.True(plan.Ok);
        Assert.Equal(2048L * 512, plan.ByteOffset);
    }

    [Fact]
    public void Restore_validate_rejects_image_larger_than_partition()
    {
        var gpt = DeviceWithData(8L * 1024 * 1024);
        var plan = PartitionRestoreEngine.Validate(gpt, Target(), "Data", 16L * 1024 * 1024, 512);
        Assert.False(plan.Ok);
        Assert.Contains("larger", plan.Message);
    }

    [Fact]
    public void Restore_validate_rejects_missing_partition()
    {
        var gpt = DeviceWithData(64L * 1024 * 1024);
        var plan = PartitionRestoreEngine.Validate(gpt, Target(), "MainOS", 1024, 512);
        Assert.False(plan.Ok);
    }

    [Fact]
    public void Restore_validate_refuses_blocked_disk()
    {
        var gpt = DeviceWithData(64L * 1024 * 1024);
        var plan = PartitionRestoreEngine.Validate(gpt, Target(0, DiskSafety.Blocked), "Data", 1024, 512);
        Assert.False(plan.Ok);
    }

    [Fact]
    public void Restore_token_names_partition_and_disk()
        => Assert.Equal("RESTORE Data ON DISK 2",
            PartitionRestoreEngine.RequiredConfirmationToken(Target(), "Data"));

    // ---------- C2: FFU flash pre-flight ----------

    private static FfuInfo Ffu(string platform)
        => new() { IsFfu = true, PlatformIds = new List<string> { platform } };

    [Fact]
    public void FfuFlash_plan_ok_for_matching_model()
    {
        var device = new FlashDeviceInfo { Ok = true, ProductCode = "RM-1085", GuessedModel = LumiaModelId.Lumia950Xl };
        var plan = FfuFlashEngine.BuildPlan(Ffu("Microsoft.MSM8994.P6211"), device);
        Assert.True(plan.Ok);
        Assert.Equal(FfuCompatibility.Compatible, plan.Compatibility);
    }

    [Fact]
    public void FfuFlash_plan_blocks_incompatible_model()
    {
        var device = new FlashDeviceInfo { Ok = true, ProductCode = "RM-1104", GuessedModel = LumiaModelId.Lumia950 };
        var plan = FfuFlashEngine.BuildPlan(Ffu("Microsoft.MSM8994.P6211"), device); // 8994 = 950 XL, not 950
        Assert.False(plan.Ok);
        Assert.Equal(FfuCompatibility.Incompatible, plan.Compatibility);
    }

    [Fact]
    public void FfuFlash_plan_blocks_unidentified_device()
    {
        var device = new FlashDeviceInfo { Ok = true, GuessedModel = LumiaModelId.Unknown };
        var plan = FfuFlashEngine.BuildPlan(Ffu("Microsoft.MSM8994.P6211"), device);
        Assert.False(plan.Ok);
    }

    [Fact]
    public void FfuFlash_plan_blocks_when_device_unreadable()
    {
        var plan = FfuFlashEngine.BuildPlan(Ffu("Microsoft.MSM8994.P6211"), new FlashDeviceInfo { Ok = false, Error = "no device" });
        Assert.False(plan.Ok);
    }

    // ---------- C3: mode switch planning ----------

    [Fact]
    public void ModeSwitch_flash_to_massstorage_is_automatable()
    {
        var plan = ModeSwitchEngine.Plan(LumiaConnectionMode.Flash, LumiaConnectionMode.MassStorage);
        Assert.True(plan.Automatable);
        Assert.Equal(LumiaFlashProtocol.Signatures.MassStorage, plan.CommandSignature);
    }

    [Fact]
    public void ModeSwitch_to_flash_from_normal_is_manual()
    {
        var plan = ModeSwitchEngine.Plan(LumiaConnectionMode.Normal, LumiaConnectionMode.Flash);
        Assert.False(plan.Automatable);
        Assert.NotEmpty(plan.Steps);
    }

    [Fact]
    public void ModeSwitch_same_mode_is_noop()
    {
        var plan = ModeSwitchEngine.Plan(LumiaConnectionMode.Flash, LumiaConnectionMode.Flash);
        Assert.False(plan.Automatable);
        Assert.Contains("Already", plan.Message);
    }
}
