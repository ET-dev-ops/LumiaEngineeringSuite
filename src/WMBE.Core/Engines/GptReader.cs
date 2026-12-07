using System.Text;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Reads and parses a GUID Partition Table from a seekable stream — a full-disk image, a partition
/// dump, or (later, via a device handle) a live phone in Mass Storage mode. Strictly read-only:
/// it parses the primary GPT header and partition-entry array and validates both CRC32s, but it
/// never writes. This is the Stage-A foundation for the Partition Manager and Backup/Restore
/// modules; it is equivalent in purpose to WPinternals' <c>GPT.ReadPartitions</c>, implemented
/// independently from the ECMA/UEFI specification (no proprietary code reproduced).
///
/// On-disk layout (little-endian, sector-relative): the protective MBR is LBA 0; the primary GPT
/// header is at LBA 1 (signature "EFI PART"); the partition-entry array starts at the header's
/// PartitionEntryLBA (usually LBA 2). GUIDs use the EFI mixed-endian encoding, which is exactly
/// what <see cref="Guid(byte[])"/> decodes.
/// </summary>
public static class GptReader
{
    public const int DefaultSectorSize = 512;

    private const int HeaderSignatureLen = 8;                       // "EFI PART"
    private static readonly byte[] HeaderSignature = Encoding.ASCII.GetBytes("EFI PART");

    // Guard rails against corrupt/hostile headers so a bad table can't drive huge allocations.
    private const uint MaxEntries = 4096;
    private const uint MaxEntrySize = 4096;
    private const uint MinEntrySize = 128;

    public static GptLayout Read(string path, int sectorSize = DefaultSectorSize)
    {
        try
        {
            if (!File.Exists(path)) return Fail("File not found.");
            using var fs = File.OpenRead(path);
            return Read(fs, sectorSize);
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    public static GptLayout Read(Stream stream, int sectorSize = DefaultSectorSize)
    {
        if (stream is null) return Fail("Stream is null.");
        if (!stream.CanSeek) return Fail("A seekable stream is required to read a GPT.");
        if (sectorSize < 512 || (sectorSize & (sectorSize - 1)) != 0)
            return Fail($"Sector size {sectorSize} is not a power of two ≥ 512.");

        var layout = new GptLayout { SectorSize = sectorSize };

        try
        {
            long headerOffset = (long)sectorSize * 1; // LBA 1
            var header = new byte[sectorSize];
            stream.Seek(headerOffset, SeekOrigin.Begin);
            if (!TryReadExactly(stream, header, sectorSize))
                return Fail("Stream too small to contain a primary GPT header.");

            for (int i = 0; i < HeaderSignatureLen; i++)
                if (header[i] != HeaderSignature[i])
                    return Fail("No GPT signature at LBA 1 (\"EFI PART\" missing). Not a GPT disk, or an MBR disk.");

            layout.Revision = BitConverter.ToUInt32(header, 8);
            uint headerSize = BitConverter.ToUInt32(header, 12);
            uint storedHeaderCrc = BitConverter.ToUInt32(header, 16);
            layout.FirstUsableLba = BitConverter.ToUInt64(header, 40);
            layout.LastUsableLba = BitConverter.ToUInt64(header, 48);
            layout.DiskGuid = new Guid(header.AsSpan(56, 16).ToArray());
            layout.PartitionEntryLba = BitConverter.ToUInt64(header, 72);
            layout.DeclaredEntryCount = BitConverter.ToUInt32(header, 80);
            layout.EntrySize = BitConverter.ToUInt32(header, 84);
            uint storedEntriesCrc = BitConverter.ToUInt32(header, 88);

            // Header CRC32 is computed over `headerSize` bytes with the CRC field (offset 16) zeroed.
            if (headerSize >= 92 && headerSize <= sectorSize)
            {
                var headerForCrc = new byte[headerSize];
                Array.Copy(header, headerForCrc, (int)headerSize);
                headerForCrc[16] = headerForCrc[17] = headerForCrc[18] = headerForCrc[19] = 0;
                layout.HeaderCrcValid = Crc32(headerForCrc, 0, (int)headerSize) == storedHeaderCrc;
            }

            if (layout.EntrySize is < MinEntrySize or > MaxEntrySize)
                return Fail($"GPT entry size {layout.EntrySize} is out of range.");
            if (layout.DeclaredEntryCount == 0 || layout.DeclaredEntryCount > MaxEntries)
                return Fail($"GPT entry count {layout.DeclaredEntryCount} is out of range.");

            long arrayOffset = (long)layout.PartitionEntryLba * sectorSize;
            long arrayBytes = (long)layout.DeclaredEntryCount * layout.EntrySize;
            var array = new byte[arrayBytes];
            stream.Seek(arrayOffset, SeekOrigin.Begin);
            if (!TryReadExactly(stream, array, (int)arrayBytes))
                return Fail("Stream too small to contain the partition-entry array.");

            layout.EntriesCrcValid = Crc32(array, 0, (int)arrayBytes) == storedEntriesCrc;

            int number = 0;
            for (int slot = 0; slot < layout.DeclaredEntryCount; slot++)
            {
                int baseOff = slot * (int)layout.EntrySize;
                var typeGuid = new Guid(array.AsSpan(baseOff, 16).ToArray());
                if (typeGuid == Guid.Empty) continue; // unused slot

                var p = new GptPartition
                {
                    EntryIndex = slot,
                    Number = ++number,
                    TypeGuid = typeGuid,
                    UniqueGuid = new Guid(array.AsSpan(baseOff + 16, 16).ToArray()),
                    FirstLba = BitConverter.ToUInt64(array, baseOff + 32),
                    LastLba = BitConverter.ToUInt64(array, baseOff + 40),
                    Attributes = BitConverter.ToUInt64(array, baseOff + 48),
                    Name = DecodeName(array, baseOff + 56, (int)layout.EntrySize - 56)
                };
                if (p.LastLba >= p.FirstLba)
                    p.SizeBytes = (long)(p.LastLba - p.FirstLba + 1) * sectorSize;
                layout.Partitions.Add(p);
            }

            layout.IsValid = true;
            return layout;
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    /// <summary>Partition name is up to 36 UTF-16LE code units, NUL-padded.</summary>
    private static string DecodeName(byte[] buffer, int offset, int maxBytes)
    {
        int nameBytes = Math.Min(72, Math.Max(0, maxBytes));
        if (nameBytes <= 0 || offset + nameBytes > buffer.Length) return "";
        var s = Encoding.Unicode.GetString(buffer, offset, nameBytes);
        int nul = s.IndexOf('\0');
        return (nul >= 0 ? s[..nul] : s).Trim();
    }

    private static bool TryReadExactly(Stream s, byte[] buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buffer, read, count - read);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    private static GptLayout Fail(string error) => new() { IsValid = false, Error = error };

    // ---- CRC32 (IEEE 802.3 / ISO-HDLC), the algorithm GPT uses. Implemented inline to keep
    //      WMBE.Core dependency-free (no System.IO.Hashing NuGet).
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    public static uint Crc32(byte[] data, int offset, int length)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = offset; i < offset + length; i++)
            crc = Crc32Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}
