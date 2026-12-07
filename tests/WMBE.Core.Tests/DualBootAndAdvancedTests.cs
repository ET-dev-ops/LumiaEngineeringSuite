using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class DualBootAndAdvancedTests
{
    private const long Gb = 1024L * 1024 * 1024;

    // ---------------- Dual boot status ----------------

    [Fact]
    public void Status_both_present_can_dualboot()
    {
        var s = DualBootPlanner.EvaluateStatus(OsPresence.Present, OsPresence.Present, OsPresence.Absent);
        Assert.True(s.CanDualBoot);
        Assert.False(s.IsDualBootActive);
        Assert.True(s.Checked);
    }

    [Fact]
    public void Status_both_present_with_mobile_entry_is_active()
    {
        var s = DualBootPlanner.EvaluateStatus(OsPresence.Present, OsPresence.Present, OsPresence.Present);
        Assert.True(s.CanDualBoot);
        Assert.True(s.IsDualBootActive);
    }

    [Fact]
    public void Status_no_woa_cannot_dualboot()
    {
        var s = DualBootPlanner.EvaluateStatus(OsPresence.Absent, OsPresence.Present, OsPresence.Absent);
        Assert.False(s.CanDualBoot);
        Assert.Contains("Windows-on-ARM is not installed", s.Reason);
    }

    [Fact]
    public void Status_no_mobile_cannot_dualboot()
    {
        var s = DualBootPlanner.EvaluateStatus(OsPresence.Present, OsPresence.Absent, OsPresence.Absent);
        Assert.False(s.CanDualBoot);
        Assert.Contains("Windows 10 Mobile is not present", s.Reason);
    }

    // ---------------- Dual boot plans ----------------

    [Fact]
    public void PlanEnable_applicable_includes_backup_and_update_warnings()
    {
        var s = DualBootPlanner.EvaluateStatus(OsPresence.Present, OsPresence.Present, OsPresence.Absent);
        var p = DualBootPlanner.PlanEnable(s);
        Assert.True(p.IsApplicable);
        Assert.True(p.RequiresBackupFirst);
        Assert.NotEmpty(p.Steps);
        Assert.Contains(p.Warnings, w => w.Contains("backup"));
        Assert.Contains(p.Warnings, w => w.Contains("Windows Update"));
    }

    [Fact]
    public void PlanEnable_not_applicable_when_cannot_dualboot()
    {
        var s = DualBootPlanner.EvaluateStatus(OsPresence.Absent, OsPresence.Present, OsPresence.Absent);
        var p = DualBootPlanner.PlanEnable(s);
        Assert.False(p.IsApplicable);
        Assert.Empty(p.Steps);
    }

    [Fact]
    public void PlanEnable_not_applicable_when_already_active()
    {
        var s = DualBootPlanner.EvaluateStatus(OsPresence.Present, OsPresence.Present, OsPresence.Present);
        var p = DualBootPlanner.PlanEnable(s);
        Assert.False(p.IsApplicable);
        Assert.Contains("already enabled", p.Rationale);
    }

    [Fact]
    public void PlanDisable_applicable_when_active()
    {
        var s = DualBootPlanner.EvaluateStatus(OsPresence.Present, OsPresence.Present, OsPresence.Present);
        var p = DualBootPlanner.PlanDisable(s);
        Assert.True(p.IsApplicable);
        Assert.NotEmpty(p.Steps);
        Assert.False(p.RequiresBackupFirst);
    }

    [Fact]
    public void PlanDisable_not_applicable_when_not_active()
    {
        var s = DualBootPlanner.EvaluateStatus(OsPresence.Present, OsPresence.Absent, OsPresence.Absent);
        var p = DualBootPlanner.PlanDisable(s);
        Assert.False(p.IsApplicable);
    }

    // ---------------- Space allocation ----------------

    [Fact]
    public void Wipe_reclaims_mobile_region_when_large_enough()
    {
        var opts = new AdvancedDeploymentOptions { SpaceAllocation = SpaceAllocationMode.WipeMobile };
        var plan = SpaceAllocationPlanner.Plan(opts, totalDiskBytes: 32 * Gb, mobilePartitionBytes: 28 * Gb);
        Assert.True(plan.Feasible);
        Assert.Equal(28 * Gb, plan.AllocatedBytes);
    }

    [Fact]
    public void Wipe_infeasible_when_region_below_minimum()
    {
        var opts = new AdvancedDeploymentOptions { SpaceAllocation = SpaceAllocationMode.WipeMobile };
        var plan = SpaceAllocationPlanner.Plan(opts, totalDiskBytes: 32 * Gb, mobilePartitionBytes: 10 * Gb);
        Assert.False(plan.Feasible);
    }

    [Fact]
    public void Keep_reserves_requested_size_when_it_fits()
    {
        var opts = new AdvancedDeploymentOptions { SpaceAllocation = SpaceAllocationMode.KeepMobile, SizeReservedForWindowsGb = 20 };
        var plan = SpaceAllocationPlanner.Plan(opts, totalDiskBytes: 32 * Gb, mobilePartitionBytes: 30 * Gb);
        Assert.True(plan.Feasible);
        Assert.Equal(20 * Gb, plan.AllocatedBytes);
    }

    [Fact]
    public void Keep_infeasible_when_reserve_would_starve_mobile()
    {
        // 30 GB mobile region, floor 8 GB → only 22 GB free; asking 25 GB must fail.
        var opts = new AdvancedDeploymentOptions { SpaceAllocation = SpaceAllocationMode.KeepMobile, SizeReservedForWindowsGb = 25 };
        var plan = SpaceAllocationPlanner.Plan(opts, totalDiskBytes: 32 * Gb, mobilePartitionBytes: 30 * Gb);
        Assert.False(plan.Feasible);
    }

    [Fact]
    public void Keep_infeasible_below_minimum_windows_size()
    {
        var opts = new AdvancedDeploymentOptions { SpaceAllocation = SpaceAllocationMode.KeepMobile, SizeReservedForWindowsGb = 10 };
        var plan = SpaceAllocationPlanner.Plan(opts, totalDiskBytes: 32 * Gb, mobilePartitionBytes: 30 * Gb);
        Assert.False(plan.Feasible);
    }

    [Fact]
    public void Plan_unknown_disk_is_infeasible()
    {
        var opts = new AdvancedDeploymentOptions();
        var plan = SpaceAllocationPlanner.Plan(opts, totalDiskBytes: 0, mobilePartitionBytes: 0);
        Assert.False(plan.Feasible);
    }

    // ---------------- Action gates ----------------

    [Fact]
    public void Gates_disabled_without_device_with_real_reasons()
    {
        var ctx = new DeviceActionContext { PhoneInMassStorage = false, OnDeviceTransportReady = false, DownloadedFolderExists = false };
        var gates = DeviceActionGateEngine.EvaluateAll(ctx);

        // Every on-device action disabled, each with a non-empty reason (no fake buttons).
        foreach (var g in gates.Where(g => g.Kind != DeviceActionKind.DeleteDownloadedFolder))
        {
            Assert.False(g.Enabled);
            Assert.False(string.IsNullOrWhiteSpace(g.DisabledReason));
        }
    }

    [Fact]
    public void CheckStatus_and_collectlogs_enabled_with_phone_but_no_write_transport()
    {
        var ctx = new DeviceActionContext { PhoneInMassStorage = true, OnDeviceTransportReady = false };
        Assert.True(DeviceActionGateEngine.Evaluate(DeviceActionKind.DualBootCheckStatus, ctx).Enabled);
        Assert.True(DeviceActionGateEngine.Evaluate(DeviceActionKind.CollectPhoneLogs, ctx).Enabled);
        // But a write action still needs the transport.
        Assert.False(DeviceActionGateEngine.Evaluate(DeviceActionKind.DualBootEnable, ctx).Enabled);
    }

    [Fact]
    public void Write_actions_enabled_only_with_phone_and_transport()
    {
        var ctx = new DeviceActionContext { PhoneInMassStorage = true, OnDeviceTransportReady = true };
        Assert.True(DeviceActionGateEngine.Evaluate(DeviceActionKind.DualBootEnable, ctx).Enabled);
        Assert.True(DeviceActionGateEngine.Evaluate(DeviceActionKind.WoaRestore, ctx).Enabled);
        Assert.True(DeviceActionGateEngine.Evaluate(DeviceActionKind.ForceSingleBoot, ctx).Enabled);
    }

    [Fact]
    public void DeleteDownloaded_depends_only_on_folder_presence()
    {
        var with = new DeviceActionContext { DownloadedFolderExists = true };
        var without = new DeviceActionContext { DownloadedFolderExists = false };
        Assert.True(DeviceActionGateEngine.Evaluate(DeviceActionKind.DeleteDownloadedFolder, with).Enabled);
        Assert.False(DeviceActionGateEngine.Evaluate(DeviceActionKind.DeleteDownloadedFolder, without).Enabled);
    }

    [Fact]
    public void Destructive_flags_are_marked()
    {
        var ctx = new DeviceActionContext();
        Assert.True(DeviceActionGateEngine.Evaluate(DeviceActionKind.WoaRestore, ctx).IsDestructive);
        Assert.True(DeviceActionGateEngine.Evaluate(DeviceActionKind.DualBootEnable, ctx).IsDestructive);
        Assert.False(DeviceActionGateEngine.Evaluate(DeviceActionKind.WoaBackup, ctx).IsDestructive);
        Assert.False(DeviceActionGateEngine.Evaluate(DeviceActionKind.CollectPhoneLogs, ctx).IsDestructive);
    }
}
