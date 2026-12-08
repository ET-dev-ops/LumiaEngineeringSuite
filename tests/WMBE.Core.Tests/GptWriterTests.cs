using System;
using System.IO;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class GptWriterTests
{
    private static GptLayout SampleLayout()
    {
        var l = new GptLayout
        {
            IsValid = true,
            SectorSize = 512,
            Revision = 0x0001_0000,
            FirstUsableLba = 34,
            LastUsableLba = 2000,
            PartitionEntryLba = 2,
            DeclaredEntryCount = 128,
            EntrySize = 128,
            DiskGuid = Guid.NewGuid()
        };
        l.Partitions.Add(new GptPartition { EntryIndex = 0, Number = 1, TypeGuid = GptTypes.Esp, UniqueGuid = Guid.NewGuid(), FirstLba = 34, LastLba = 233, Name = "SYSTEM" });
        l.Partitions.Add(new GptPartition { EntryIndex = 1, Number = 2, TypeGuid = GptTypes.BasicData, UniqueGuid = Guid.NewGuid(), FirstLba = 234, LastLba = 1999, Name = "Windows" });
        return l;
    }

    [Fact]
    public void Primary_round_trips_through_the_reader_with_valid_crcs()
    {
        var layout = SampleLayout();
        var image = new byte[34 * 512];
        using (var ms = new MemoryStream(image)) GptWriter.WritePrimary(ms, layout);

        using var read = new MemoryStream(image);
        var parsed = GptReader.Read(read, 512);

        Assert.True(parsed.IsValid);
        Assert.True(parsed.HeaderCrcValid);
        Assert.True(parsed.EntriesCrcValid);
        Assert.Equal(2, parsed.Partitions.Count);
        Assert.Equal("SYSTEM", parsed.Partitions[0].Name);
        Assert.Equal(GptTypes.Esp, parsed.Partitions[0].TypeGuid);
        Assert.Equal(234UL, parsed.Partitions[1].FirstLba);
        Assert.Equal(1999UL, parsed.Partitions[1].LastLba);
    }

    [Fact]
    public void Editing_a_partition_changes_the_entry_array_crc()
    {
        var layout = SampleLayout();
        var before = GptWriter.BuildEntryArray(layout);
        layout.Partitions[0].Name = "HACK";
        var after = GptWriter.BuildEntryArray(layout);

        Assert.NotEqual(
            GptReader.Crc32(before, 0, before.Length),
            GptReader.Crc32(after, 0, after.Length));
    }

    [Fact]
    public void Entry_array_has_declared_size()
    {
        var layout = SampleLayout();
        var array = GptWriter.BuildEntryArray(layout);
        Assert.Equal(128 * 128, array.Length);
    }
}
