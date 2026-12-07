using Wmbe.Core.Engines;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>Tests for the storage estimator, drive assessment and classification (Workspace feature).</summary>
public class StorageTests
{
    private static StorageEngine Engine() => new(new ActivityLog());

    private const long OneGb = 1024L * 1024 * 1024;

    [Fact]
    public void Estimate_scales_with_source_size()
    {
        var e = Engine();
        var small = e.EstimateRequiredGb(ImageOperation.ExportImage, 4 * OneGb);
        var big = e.EstimateRequiredGb(ImageOperation.ExportImage, 8 * OneGb);
        Assert.True(big > small);
    }

    [Fact]
    public void Estimate_full_build_needs_more_than_a_single_op()
    {
        var e = Engine();
        var full = e.EstimateRequiredGb(ImageOperation.FullBuild, 5 * OneGb);
        var export = e.EstimateRequiredGb(ImageOperation.ExportImage, 5 * OneGb);
        var drivers = e.EstimateRequiredGb(ImageOperation.IntegrateDrivers, 5 * OneGb);
        Assert.True(full > export);
        Assert.True(export > drivers);
    }

    [Fact]
    public void Estimate_applies_safety_margin()
    {
        var e = Engine();
        var none = e.EstimateRequiredGb(ImageOperation.ExportImage, 10 * OneGb, safetyMargin: 0.0);
        var padded = e.EstimateRequiredGb(ImageOperation.ExportImage, 10 * OneGb, safetyMargin: 0.25);
        Assert.True(padded > none);
    }

    [Fact]
    public void Classify_maps_drive_types()
    {
        Assert.Equal(WorkspaceStorageKind.Internal, StorageEngine.Classify(DriveType.Fixed));
        Assert.Equal(WorkspaceStorageKind.Removable, StorageEngine.Classify(DriveType.Removable));
        Assert.Equal(WorkspaceStorageKind.Network, StorageEngine.Classify(DriveType.Network));
        Assert.Equal(WorkspaceStorageKind.Optical, StorageEngine.Classify(DriveType.CDRom));
    }

    [Fact]
    public void EnumerateDrives_finds_at_least_one_ready_drive()
    {
        var drives = Engine().EnumerateDrives();
        Assert.NotEmpty(drives);
        Assert.Contains(drives, d => d.IsReady && d.TotalGb > 0);
    }

    [Fact]
    public void Assess_ready_when_space_is_ample()
    {
        var a = Engine().Assess(Path.GetTempPath(), requiredGb: 0, minFreeGb: 0);
        Assert.Equal(StorageHealth.Ready, a.Status);
        Assert.True(a.CanProceed);
        Assert.True(a.TotalGb > 0);
    }

    [Fact]
    public void Assess_insufficient_when_requirement_is_huge()
    {
        var a = Engine().Assess(Path.GetTempPath(), requiredGb: 1_000_000, minFreeGb: 15);
        Assert.Equal(StorageHealth.Insufficient, a.Status);
        Assert.False(a.CanProceed);
        Assert.True(a.AdditionalNeededGb > 0);
    }

    [Fact]
    public void Assess_low_when_headroom_drops_below_minimum()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!;
        var freeGb = new DriveInfo(root).AvailableFreeSpace / (1024.0 * 1024 * 1024);
        // Require almost everything so (free - required) is tiny but still positive.
        var required = Math.Max(0, freeGb - 1);
        var a = Engine().Assess(Path.GetTempPath(), requiredGb: required, minFreeGb: 1_000_000);
        Assert.Equal(StorageHealth.Low, a.Status);
        Assert.True(a.CanProceed); // Low still allows proceeding
    }

    [Fact]
    public void Assess_unavailable_for_missing_drive()
    {
        // Find a drive letter that does not exist to simulate a disconnected drive.
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        char? free = "ZYXWVU".FirstOrDefault(c => !used.Contains(c));
        if (free is null) return; // extremely unlikely; skip
        var a = Engine().Assess($"{free}:\\Workspace", requiredGb: 1, minFreeGb: 1);
        Assert.Equal(StorageHealth.Unavailable, a.Status);
        Assert.False(a.CanProceed);
    }

    [Fact]
    public void Validate_accepts_a_writable_temp_folder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wmbe-val-" + Guid.NewGuid().ToString("N"));
        try
        {
            var v = Engine().Validate(dir);
            Assert.True(v.IsValid);
            Assert.True(v.IsWritable);
            Assert.False(string.IsNullOrWhiteSpace(v.FileSystem));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void WorkspaceLayout_creates_all_subfolders()
    {
        var root = Path.Combine(Path.GetTempPath(), "wmbe-layout-" + Guid.NewGuid().ToString("N"));
        try
        {
            var layout = new WorkspaceLayout(root);
            layout.EnsureAll();
            foreach (var name in WorkspaceLayout.SubfolderNames)
                Assert.True(Directory.Exists(Path.Combine(root, name)), $"missing {name}");
            Assert.True(Directory.Exists(layout.Scratch));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
