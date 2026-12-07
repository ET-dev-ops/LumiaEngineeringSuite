using System.Text;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class GptReaderTests
{
    private const int Sector = 512;
    private const int EntryCount = 128;
    private const int EntrySize = 128;

    /// <summary>Builds a minimal well-formed GPT image with the given partitions and correct CRCs.</summary>
    private static byte[] BuildGpt(params (Guid type, string name, ulong first, ulong last)[] parts)
    {
        int arrayBytes = EntryCount * EntrySize;
        long arrayOffset = 2L * Sector;
        int total = (int)arrayOffset + arrayBytes + Sector; // headroom
        var buf = new byte[total];

        // Partition-entry array at LBA 2.
        for (int i = 0; i < parts.Length; i++)
        {
            int b = (int)arrayOffset + i * EntrySize;
            parts[i].type.ToByteArray().CopyTo(buf, b);
            Guid.NewGuid().ToByteArray().CopyTo(buf, b + 16);
            BitConverter.GetBytes(parts[i].first).CopyTo(buf, b + 32);
            BitConverter.GetBytes(parts[i].last).CopyTo(buf, b + 40);
            // attributes left 0
            Encoding.Unicode.GetBytes(parts[i].name).CopyTo(buf, b + 56);
        }
        uint entriesCrc = GptReader.Crc32(buf, (int)arrayOffset, arrayBytes);

        // Primary header at LBA 1.
        int h = Sector;
        Encoding.ASCII.GetBytes("EFI PART").CopyTo(buf, h);
        BitConverter.GetBytes(0x00010000u).CopyTo(buf, h + 8);   // revision
        BitConverter.GetBytes(92u).CopyTo(buf, h + 12);          // header size
        // header CRC (h+16) filled after
        BitConverter.GetBytes(1UL).CopyTo(buf, h + 24);          // my LBA
        BitConverter.GetBytes(33UL).CopyTo(buf, h + 32);         // alternate LBA
        BitConverter.GetBytes(34UL).CopyTo(buf, h + 40);         // first usable
        BitConverter.GetBytes(1_000_000UL).CopyTo(buf, h + 48);  // last usable
        Guid.NewGuid().ToByteArray().CopyTo(buf, h + 56);        // disk GUID
        BitConverter.GetBytes(2UL).CopyTo(buf, h + 72);          // partition entry LBA
        BitConverter.GetBytes((uint)EntryCount).CopyTo(buf, h + 80);
        BitConverter.GetBytes((uint)EntrySize).CopyTo(buf, h + 84);
        BitConverter.GetBytes(entriesCrc).CopyTo(buf, h + 88);

        uint headerCrc = GptReader.Crc32(buf, h, 92);            // CRC field is already zero
        BitConverter.GetBytes(headerCrc).CopyTo(buf, h + 16);
        return buf;
    }

    [Fact]
    public void Reads_two_partitions_with_names_sizes_and_types()
    {
        // ESP: 100 MB = 204800 sectors. Windows: ~512 MB.
        var gpt = BuildGpt(
            (GptTypes.Esp, "SYSTEM", 34, 34 + 204800 - 1),
            (GptTypes.BasicData, "MainOS", 34 + 204800, 34 + 204800 + 1_048_576 - 1));

        var layout = GptReader.Read(new MemoryStream(gpt));

        Assert.True(layout.IsValid);
        Assert.Null(layout.Error);
        Assert.Equal(2, layout.Partitions.Count);

        var esp = layout.Partitions[0];
        Assert.Equal(1, esp.Number);
        Assert.Equal("SYSTEM", esp.Name);
        Assert.Equal(GptTypes.Esp, esp.TypeGuid);
        Assert.Equal("EFI System Partition", esp.TypeName);
        Assert.Equal(204800L * Sector, esp.SizeBytes);

        var os = layout.Partitions[1];
        Assert.Equal(2, os.Number);
        Assert.Equal("MainOS", os.Name);
        Assert.Equal(GptTypes.BasicData, os.TypeGuid);
        Assert.Equal(1_048_576L * Sector, os.SizeBytes);
    }

    [Fact]
    public void Well_formed_table_passes_both_crc_checks()
    {
        var gpt = BuildGpt((GptTypes.Esp, "SYSTEM", 34, 100));
        var layout = GptReader.Read(new MemoryStream(gpt));
        Assert.True(layout.HeaderCrcValid);
        Assert.True(layout.EntriesCrcValid);
        Assert.True(layout.CrcIntact);
    }

    [Fact]
    public void Corrupt_header_is_detected_but_partitions_still_parse()
    {
        var gpt = BuildGpt((GptTypes.Esp, "SYSTEM", 34, 100));
        gpt[Sector + 40] ^= 0xFF; // flip a byte inside the header (FirstUsableLBA) after CRC was set
        var layout = GptReader.Read(new MemoryStream(gpt));

        Assert.True(layout.IsValid);            // signature present, still parseable
        Assert.False(layout.HeaderCrcValid);    // but the CRC no longer matches
        Assert.Single(layout.Partitions);
    }

    [Fact]
    public void Corrupt_entry_array_fails_entries_crc()
    {
        var gpt = BuildGpt((GptTypes.Esp, "SYSTEM", 34, 100));
        gpt[2 * Sector + 60] ^= 0xFF; // flip a byte in the entry array (part of the name)
        var layout = GptReader.Read(new MemoryStream(gpt));
        Assert.False(layout.EntriesCrcValid);
    }

    [Fact]
    public void Empty_slots_are_skipped()
    {
        var gpt = BuildGpt((GptTypes.Esp, "SYSTEM", 34, 100)); // only slot 0 used, 127 empty
        var layout = GptReader.Read(new MemoryStream(gpt));
        Assert.Single(layout.Partitions);
        Assert.Equal(0, layout.Partitions[0].EntryIndex);
    }

    [Fact]
    public void Non_gpt_data_returns_an_error()
    {
        var junk = new byte[4096]; // all zeros → no "EFI PART" at LBA 1
        var layout = GptReader.Read(new MemoryStream(junk));
        Assert.False(layout.IsValid);
        Assert.NotNull(layout.Error);
        Assert.Contains("EFI PART", layout.Error!);
    }

    [Fact]
    public void Too_small_stream_is_reported()
    {
        var layout = GptReader.Read(new MemoryStream(new byte[100]));
        Assert.False(layout.IsValid);
        Assert.NotNull(layout.Error);
    }

    [Fact]
    public void Missing_file_reports_not_found()
    {
        var layout = GptReader.Read(@"Z:\no\such.img");
        Assert.False(layout.IsValid);
        Assert.Equal("File not found.", layout.Error);
    }

    [Theory]
    [InlineData("c12a7328-f81f-11d2-ba4b-00a0c93ec93b", "EFI System Partition")]
    [InlineData("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", "Basic data")]
    [InlineData("e3c9e316-0b5c-4db8-817d-f92df00215ae", "Microsoft Reserved")]
    public void Friendly_type_names_map_known_guids(string guid, string expected)
        => Assert.Equal(expected, GptTypes.FriendlyType(Guid.Parse(guid)));
}
