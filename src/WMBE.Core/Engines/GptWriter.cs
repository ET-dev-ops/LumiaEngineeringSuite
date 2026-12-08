using System.Text;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Serialises a <see cref="GptLayout"/> back to on-disk GUID Partition Table bytes — the inverse of
/// <see cref="GptReader"/> — recomputing both CRC32s so the result is a valid, self-consistent GPT.
/// It is the write half needed by partition restore and by the bootloader-unlock GPT edits
/// (<c>GptUnlockEditor</c>, the InsertHack/RemoveHack equivalent). Pure byte manipulation with no
/// I/O of its own, implemented independently from the UEFI specification (no proprietary code).
///
/// <para>It produces the <b>primary</b> header (LBA 1) and the partition-entry array at the header's
/// PartitionEntryLBA. Writing a full disk also needs the backup (alternate) structures at the end of
/// the medium; callers that know the medium's last LBA pass <c>alternateLba</c> so the primary
/// header's AlternateLBA field is correct, and may additionally call <see cref="WriteBackup"/>.</para>
/// </summary>
public static class GptWriter
{
    private const int HeaderSize = 92;
    private static readonly byte[] Signature = Encoding.ASCII.GetBytes("EFI PART");
    private const uint DefaultRevision = 0x0001_0000; // UEFI 1.0 GPT revision

    /// <summary>Builds the partition-entry array (DeclaredEntryCount × EntrySize bytes).</summary>
    public static byte[] BuildEntryArray(GptLayout layout)
    {
        if (layout is null) throw new ArgumentNullException(nameof(layout));
        uint entrySize = layout.EntrySize == 0 ? 128u : layout.EntrySize;
        uint count = layout.DeclaredEntryCount == 0 ? 128u : layout.DeclaredEntryCount;
        if (entrySize < 128) throw new ArgumentException("GPT entry size must be ≥ 128.");

        var array = new byte[checked((int)(count * entrySize))];
        foreach (var p in layout.Partitions)
        {
            if (p.TypeGuid == Guid.Empty) continue;
            int slot = p.EntryIndex >= 0 && p.EntryIndex < count ? p.EntryIndex : IndexOf(layout, p);
            if (slot < 0 || slot >= count) continue;
            int off = checked(slot * (int)entrySize);

            p.TypeGuid.ToByteArray().CopyTo(array, off);
            (p.UniqueGuid == Guid.Empty ? Guid.NewGuid() : p.UniqueGuid).ToByteArray().CopyTo(array, off + 16);
            BitConverter.GetBytes(p.FirstLba).CopyTo(array, off + 32);
            BitConverter.GetBytes(p.LastLba).CopyTo(array, off + 40);
            BitConverter.GetBytes(p.Attributes).CopyTo(array, off + 48);

            // Name: up to 36 UTF-16LE code units (72 bytes), NUL-padded.
            var name = Encoding.Unicode.GetBytes(p.Name ?? "");
            int nameBytes = Math.Min(72, name.Length);
            Array.Copy(name, 0, array, off + 56, nameBytes);
        }
        return array;
    }

    private static int IndexOf(GptLayout layout, GptPartition p)
    {
        // Fallback slot assignment for partitions without a valid EntryIndex: first free slot.
        uint entrySize = layout.EntrySize == 0 ? 128u : layout.EntrySize;
        uint count = layout.DeclaredEntryCount == 0 ? 128u : layout.DeclaredEntryCount;
        var used = new HashSet<int>(layout.Partitions.Where(x => x != p && x.EntryIndex >= 0).Select(x => x.EntryIndex));
        for (int i = 0; i < count; i++) if (!used.Contains(i)) return i;
        return -1;
    }

    /// <summary>Builds the primary GPT header sector (sectorSize bytes) for the given entries CRC.</summary>
    public static byte[] BuildHeader(GptLayout layout, uint entriesCrc, ulong myLba, ulong alternateLba)
    {
        if (layout is null) throw new ArgumentNullException(nameof(layout));
        int sectorSize = layout.SectorSize <= 0 ? GptReader.DefaultSectorSize : layout.SectorSize;
        var h = new byte[sectorSize];

        Signature.CopyTo(h, 0);
        BitConverter.GetBytes(layout.Revision == 0 ? DefaultRevision : layout.Revision).CopyTo(h, 8);
        BitConverter.GetBytes((uint)HeaderSize).CopyTo(h, 12);
        // header CRC (offset 16) left zero for now.
        BitConverter.GetBytes((uint)0).CopyTo(h, 20); // reserved
        BitConverter.GetBytes(myLba).CopyTo(h, 24);
        BitConverter.GetBytes(alternateLba).CopyTo(h, 32);
        BitConverter.GetBytes(layout.FirstUsableLba).CopyTo(h, 40);
        BitConverter.GetBytes(layout.LastUsableLba).CopyTo(h, 48);
        (layout.DiskGuid == Guid.Empty ? Guid.NewGuid() : layout.DiskGuid).ToByteArray().CopyTo(h, 56);
        BitConverter.GetBytes(layout.PartitionEntryLba == 0 ? 2UL : layout.PartitionEntryLba).CopyTo(h, 72);
        BitConverter.GetBytes(layout.DeclaredEntryCount == 0 ? 128u : layout.DeclaredEntryCount).CopyTo(h, 80);
        BitConverter.GetBytes(layout.EntrySize == 0 ? 128u : layout.EntrySize).CopyTo(h, 84);
        BitConverter.GetBytes(entriesCrc).CopyTo(h, 88);

        uint headerCrc = GptReader.Crc32(h, 0, HeaderSize);
        BitConverter.GetBytes(headerCrc).CopyTo(h, 16);
        return h;
    }

    /// <summary>
    /// Writes the primary GPT (header at LBA 1, entry array at PartitionEntryLBA) into a seekable
    /// stream. <paramref name="alternateLba"/> sets the header's AlternateLBA (the backup header's
    /// LBA, normally the last sector); when null it is left 0.
    /// </summary>
    public static void WritePrimary(Stream stream, GptLayout layout, ulong? alternateLba = null)
    {
        if (stream is null) throw new ArgumentNullException(nameof(stream));
        if (!stream.CanSeek || !stream.CanWrite) throw new ArgumentException("A seekable, writable stream is required.");
        int sectorSize = layout.SectorSize <= 0 ? GptReader.DefaultSectorSize : layout.SectorSize;

        var array = BuildEntryArray(layout);
        uint entriesCrc = GptReader.Crc32(array, 0, array.Length);
        var header = BuildHeader(layout, entriesCrc, myLba: 1, alternateLba: alternateLba ?? 0);

        ulong entryLba = layout.PartitionEntryLba == 0 ? 2UL : layout.PartitionEntryLba;
        stream.Seek((long)sectorSize * 1, SeekOrigin.Begin);
        stream.Write(header, 0, header.Length);
        stream.Seek((long)sectorSize * (long)entryLba, SeekOrigin.Begin);
        stream.Write(array, 0, array.Length);
        stream.Flush();
    }

    /// <summary>
    /// Writes the backup GPT: the entry-array copy followed by the backup header at
    /// <paramref name="backupHeaderLba"/> (the medium's last LBA). The backup header mirrors the
    /// primary with MyLBA/AlternateLBA swapped and its own PartitionEntryLBA.
    /// </summary>
    public static void WriteBackup(Stream stream, GptLayout layout, ulong backupHeaderLba, ulong backupEntryLba)
    {
        if (stream is null) throw new ArgumentNullException(nameof(stream));
        int sectorSize = layout.SectorSize <= 0 ? GptReader.DefaultSectorSize : layout.SectorSize;

        var array = BuildEntryArray(layout);
        uint entriesCrc = GptReader.Crc32(array, 0, array.Length);

        // Backup header: MyLBA = backupHeaderLba, AlternateLBA = 1, its entries at backupEntryLba.
        var backup = layout.Clone();
        backup.PartitionEntryLba = backupEntryLba;
        var header = BuildHeader(backup, entriesCrc, myLba: backupHeaderLba, alternateLba: 1);

        stream.Seek((long)sectorSize * (long)backupEntryLba, SeekOrigin.Begin);
        stream.Write(array, 0, array.Length);
        stream.Seek((long)sectorSize * (long)backupHeaderLba, SeekOrigin.Begin);
        stream.Write(header, 0, header.Length);
        stream.Flush();
    }
}
