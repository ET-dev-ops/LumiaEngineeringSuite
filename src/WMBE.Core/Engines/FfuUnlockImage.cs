using System.Text;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// The parts of an FFU (Full Flash Update) image the native bootloader unlock needs: the three
/// <em>chunk-padded</em> headers (security, image, store) that the phone imports and validates, the
/// store header's write-descriptor table (which maps on-disk chunk indexes to FFU payload chunks), the
/// platform ID, and read access to whole partitions (EFIESP, UEFI, the GPT) through that chunk map.
///
/// <para>Layout reimplemented from reverse-engineering WPinternals' <c>FFU</c> class (offsets only, no
/// code copied). Strictly read-only — the original FFU file is never modified. The headers are returned
/// exactly as they appear in the file, because the custom-flash exploit overwrites the phone's copies
/// with modified versions of these same buffers.</para>
/// </summary>
public sealed class FfuUnlockImage : IDisposable
{
    public string Path { get; }
    public int ChunkSize { get; private set; }
    public byte[] SecurityHeader { get; private set; } = Array.Empty<byte>();
    public byte[] ImageHeader { get; private set; } = Array.Empty<byte>();
    public byte[] StoreHeader { get; private set; } = Array.Empty<byte>();
    public string PlatformId { get; private set; } = "";
    public uint UpdateType { get; private set; }
    public ulong TotalChunkCount { get; private set; }
    public long HeaderSize => SecurityHeader.Length + ImageHeader.Length + StoreHeader.Length;

    /// <summary>Disk chunk index → FFU payload chunk index (null when the disk chunk isn't in the image).</summary>
    private int?[] _chunkMap = Array.Empty<int?>();

    private FfuUnlockImage(string path) => Path = path;

    public static FfuUnlockImage Open(string path)
    {
        var ffu = new FfuUnlockImage(path);
        ffu.Read();
        return ffu;
    }

    private void Read()
    {
        using var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read);

        // ---- Security header ----
        var sec = ReadExactly(fs, 0, 0x20);
        if (Ascii(sec, 4, 12) != "SignedImage ") throw new InvalidDataException("Not an FFU (missing \"SignedImage \" security signature).");
        ChunkSize = checked((int)(BitConverter.ToUInt32(sec, 0x10) * 1024));
        if (ChunkSize <= 0) throw new InvalidDataException("The FFU reports a zero chunk size.");
        uint secSize = BitConverter.ToUInt32(sec, 0x00);
        uint catalogSize = BitConverter.ToUInt32(sec, 0x18);
        uint hashTableSize = BitConverter.ToUInt32(sec, 0x1C);
        SecurityHeader = ReadExactly(fs, 0, checked((int)RoundUpToChunks(secSize + catalogSize + hashTableSize)));

        // ---- Image header ----
        var img = ReadExactly(fs, SecurityHeader.Length, 0x1C);
        if (Ascii(img, 4, 12) != "ImageFlash  ") throw new InvalidDataException("Not an FFU (missing \"ImageFlash  \" image signature).");
        uint imageSize = BitConverter.ToUInt32(img, 0x00);
        uint manifestSize = BitConverter.ToUInt32(img, 0x10);
        ImageHeader = ReadExactly(fs, SecurityHeader.Length, checked((int)RoundUpToChunks(imageSize + manifestSize)));

        // ---- Store header ----
        long storeOffset = (long)SecurityHeader.Length + ImageHeader.Length;
        var store = ReadExactly(fs, storeOffset, 248);
        PlatformId = Ascii(store, 0x0C, 192).TrimEnd('\0', ' ');
        UpdateType = BitConverter.ToUInt32(store, 0x00);
        uint descriptorCount = BitConverter.ToUInt32(store, 208);   // 0xD0
        uint descriptorLength = BitConverter.ToUInt32(store, 212);  // 0xD4
        uint validateLength = BitConverter.ToUInt32(store, 220);    // 0xDC
        StoreHeader = ReadExactly(fs, storeOffset, checked((int)RoundUpToChunks(248 + descriptorLength + validateLength)));

        // ---- Write descriptors: disk chunk index → sequential FFU chunk index ----
        uint entry = 248 + validateLength;
        int highest = 0;
        ulong totalChunks = 0;
        var descriptors = new List<(uint Locations, uint Chunks, (uint Method, uint Index)[] Entries)>();
        for (uint i = 0; i < descriptorCount; i++)
        {
            uint locations = BitConverter.ToUInt32(StoreHeader, (int)entry);
            uint chunks = BitConverter.ToUInt32(StoreHeader, (int)(entry + 4));
            var entries = new (uint, uint)[locations];
            for (uint j = 0; j < locations; j++)
            {
                entries[j] = (BitConverter.ToUInt32(StoreHeader, (int)(entry + 8 + j * 8)),
                              BitConverter.ToUInt32(StoreHeader, (int)(entry + 12 + j * 8)));
                if (entries[j].Item1 == 0 && entries[j].Item2 + chunks - 1 > highest)
                    highest = (int)(entries[j].Item2 + chunks - 1);
            }
            entry += 8 + locations * 8;
            totalChunks += chunks;
            descriptors.Add((locations, chunks, entries));
        }

        _chunkMap = new int?[highest + 1];
        int ffuChunk = 0;
        foreach (var (_, chunks, entries) in descriptors)
        {
            foreach (var (method, index) in entries)
            {
                if (method != 0) continue; // 2 = from the end of the disk (secondary GPT) — not in the payload
                for (int k = 0; k < chunks; k++) _chunkMap[index + k] = ffuChunk + k;
            }
            ffuChunk += (int)chunks;
        }
        TotalChunkCount = totalChunks;
    }

    /// <summary>Reads <paramref name="sectorCount"/> 512-byte sectors starting at <paramref name="startSector"/>.</summary>
    public byte[] GetSectors(ulong startSector, ulong sectorCount)
    {
        var result = new byte[checked((int)(sectorCount * 0x200))];
        int sectorsPerChunk = ChunkSize / 0x200;
        ulong firstChunk = startSector / (ulong)sectorsPerChunk;
        ulong lastChunk = (startSector + sectorCount - 1) / (ulong)sectorsPerChunk;
        using var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var chunk = new byte[ChunkSize];
        for (ulong c = firstChunk; c <= lastChunk; c++)
        {
            ReadChunk(fs, c, chunk);
            ulong firstSectorInChunk = c * (ulong)sectorsPerChunk;
            int from = (int)(Math.Max(startSector, firstSectorInChunk) - firstSectorInChunk);
            int to = (int)(Math.Min(startSector + sectorCount - 1, firstSectorInChunk + (ulong)sectorsPerChunk - 1) - firstSectorInChunk);
            Buffer.BlockCopy(chunk, from * 0x200, result, (int)((firstSectorInChunk + (ulong)from - startSector) * 0x200), (to - from + 1) * 0x200);
        }
        return result;
    }

    private void ReadChunk(FileStream fs, ulong diskChunk, byte[] chunk)
    {
        Array.Clear(chunk, 0, chunk.Length);
        if (diskChunk >= (ulong)_chunkMap.Length || _chunkMap[diskChunk] is not int ffuChunk) return;
        fs.Position = HeaderSize + (long)ffuChunk * ChunkSize;
        int read = 0;
        while (read < ChunkSize)
        {
            int n = fs.Read(chunk, read, ChunkSize - read);
            if (n <= 0) break;
            read += n;
        }
    }

    /// <summary>The image's GPT (sectors 1–0x21), parsed with LES's <see cref="GptReader"/>.</summary>
    public GptLayout ReadGpt()
    {
        using var ms = new MemoryStream(GetSectors(0, 0x22));
        return GptReader.Read(ms);
    }

    /// <summary>Reads a whole named partition (e.g. "EFIESP", "UEFI") through the chunk map.</summary>
    public byte[] GetPartition(string name)
    {
        var gpt = ReadGpt();
        var p = gpt.Partitions.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"Partition \"{name}\" isn't in the FFU's GPT.");
        return GetSectors(p.FirstLba, p.LastLba - p.FirstLba + 1);
    }

    /// <summary>Reads a partition using an already-parsed GPT (avoids re-reading the table for each call).</summary>
    public byte[] GetPartition(GptLayout gpt, string name)
    {
        var p = gpt.Partitions.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"Partition \"{name}\" isn't in the FFU's GPT.");
        return GetSectors(p.FirstLba, p.LastLba - p.FirstLba + 1);
    }

    public uint RoundUpToChunks(uint size) => size % ChunkSize == 0 ? size : (size / (uint)ChunkSize + 1) * (uint)ChunkSize;
    public uint RoundDownToChunks(uint size) => size % ChunkSize == 0 ? size : size / (uint)ChunkSize * (uint)ChunkSize;

    /// <summary>The OS build of the image's EFIESP (the product version of mobilestartup.efi), as WPinternals reports it.</summary>
    public string GetOsVersion()
    {
        using var efiesp = new FatImage(GetPartition("EFIESP"));
        return PeVersionReader.GetProductVersion(efiesp.ReadFile(@"\Windows\System32\Boot\mobilestartup.efi"));
    }

    private static string Ascii(byte[] b, int off, int len) => Encoding.ASCII.GetString(b, off, len);

    private static byte[] ReadExactly(Stream s, long offset, int count)
    {
        s.Position = offset;
        var buf = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buf, read, count - read);
            if (n <= 0) throw new InvalidDataException("The FFU ended before the expected number of bytes was read.");
            read += n;
        }
        return buf;
    }

    public void Dispose() { }
}
