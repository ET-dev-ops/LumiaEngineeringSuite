using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class GptAnalyzerTests
{
    private const long Mb = 1024L * 1024;

    private static GptPartition P(string name, Guid? type = null, long sizeMb = 32)
        => new()
        {
            Name = name,
            TypeGuid = type ?? GptTypes.BasicData,
            SizeBytes = sizeMb * Mb
        };

    private static GptLayout Layout(params GptPartition[] parts)
    {
        var l = new GptLayout { IsValid = true, SectorSize = 512 };
        int n = 0;
        foreach (var p in parts) { p.Number = ++n; l.Partitions.Add(p); }
        return l;
    }

    [Fact]
    public void Classifies_a_lumia_layout_and_flags_boot_critical()
    {
        var layout = Layout(
            P("EFIESP", GptTypes.Esp, 100),
            P("MainOS", sizeMb: 4096),
            P("Data", sizeMb: 20000),
            P("SBL1"), P("TZ"), P("RPM"), P("MODEM_FS1"),
            P("BACKUP_SBL1"),
            P("DPP"));

        var r = GptAnalyzer.Analyze(layout);

        Assert.Equal(DiskLayoutKind.LumiaPhone, r.LayoutKind);
        Assert.True(r.HasEfiSystem);
        Assert.True(r.HasWindowsOs);

        // Boot-critical set = bootloader + security + modem.
        Assert.Equal(new[] { "SBL1", "TZ", "RPM", "MODEM_FS1" }, r.BootCriticalNames);

        ClassifiedPartition By(string name) => r.Partitions.First(c => c.Partition.Name == name);
        Assert.Equal(PartitionRole.EfiSystem, By("EFIESP").Role);
        Assert.Equal(PartitionRole.WindowsOs, By("MainOS").Role);
        Assert.Equal(PartitionRole.UserData, By("Data").Role);
        Assert.Equal(PartitionRole.Bootloader, By("SBL1").Role);
        Assert.Equal(PartitionRole.Security, By("TZ").Role);
        Assert.Equal(PartitionRole.Modem, By("MODEM_FS1").Role);
        Assert.Equal(PartitionRole.Configuration, By("DPP").Role);
        Assert.Equal(PartitionRole.FactoryBackup, By("BACKUP_SBL1").Role);

        Assert.True(By("SBL1").IsBootCritical);
        Assert.False(By("BACKUP_SBL1").IsBootCritical); // a backup copy is not itself boot-critical
        Assert.False(By("MainOS").IsBootCritical);
        Assert.False(r.HasUnexpectedPartitions);
    }

    [Fact]
    public void Classifies_a_plain_windows_disk()
    {
        var layout = Layout(
            P("SYSTEM", GptTypes.Esp, 100),
            P("", GptTypes.MicrosoftReserved, 16),
            P("", GptTypes.BasicData, 60000));

        var r = GptAnalyzer.Analyze(layout);

        Assert.Equal(DiskLayoutKind.WindowsDisk, r.LayoutKind);
        Assert.True(r.HasEfiSystem);
        Assert.Empty(r.BootCriticalNames);
        Assert.Equal(PartitionRole.MicrosoftReserved, r.Partitions[1].Role);
    }

    [Fact]
    public void Flags_unexpected_partitions_on_a_lumia_layout()
    {
        var layout = Layout(
            P("EFIESP", GptTypes.Esp, 100),
            P("MainOS", sizeMb: 4096),
            P("HACK"),          // not in the known factory set
            P("SBL1"), P("TZ"), P("RPM"));

        var r = GptAnalyzer.Analyze(layout);

        Assert.Equal(DiskLayoutKind.LumiaPhone, r.LayoutKind);
        Assert.True(r.HasUnexpectedPartitions);
        Assert.Equal(PartitionRole.Unknown, r.Partitions.First(c => c.Partition.Name == "HACK").Role);
        Assert.Contains("review before modifying", r.Summary);
    }

    [Fact]
    public void Three_firmware_partitions_alone_infer_a_lumia_layout()
    {
        var r = GptAnalyzer.Analyze(Layout(P("SBL1"), P("TZ"), P("MODEM_FS1")));
        Assert.Equal(DiskLayoutKind.LumiaPhone, r.LayoutKind);
        Assert.Equal(3, r.BootCriticalNames.Count);
    }

    [Fact]
    public void Unrecognised_disk_is_unknown()
    {
        var r = GptAnalyzer.Analyze(Layout(P("foo"), P("bar")));
        Assert.Equal(DiskLayoutKind.Unknown, r.LayoutKind);
    }

    [Fact]
    public void Summary_reports_counts_and_boot_critical()
    {
        var r = GptAnalyzer.Analyze(Layout(P("EFIESP", GptTypes.Esp, 100), P("MainOS"), P("SBL1"), P("TZ"), P("RPM")));
        Assert.Contains("Lumia phone layout", r.Summary);
        Assert.Contains("boot-critical", r.Summary);
    }

    [Fact]
    public void Null_layout_is_handled()
    {
        var r = GptAnalyzer.Analyze(null!);
        Assert.Equal(DiskLayoutKind.Unknown, r.LayoutKind);
        Assert.Empty(r.Partitions);
    }
}
