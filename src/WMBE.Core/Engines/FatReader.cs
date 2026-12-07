using System.Buffers.Binary;
using System.Text;

namespace Wmbe.Core.Engines;

/// <summary>Random-access, read-only byte source (a partition image, or a partition on a raw disk).</summary>
public interface IBlockSource
{
    /// <summary>Fills <paramref name="buffer"/> from <paramref name="offset"/>; returns the bytes read.</summary>
    int Read(long offset, byte[] buffer, int count);
}

/// <summary>A <see cref="IBlockSource"/> over a seekable stream, starting at <paramref name="baseOffset"/>.</summary>
public sealed class StreamBlockSource : IBlockSource
{
    private readonly Stream _stream;
    private readonly long _base;
    public StreamBlockSource(Stream stream, long baseOffset = 0) { _stream = stream; _base = baseOffset; }

    public int Read(long offset, byte[] buffer, int count)
    {
        _stream.Seek(_base + offset, SeekOrigin.Begin);
        int read = 0;
        while (read < count)
        {
            int n = _stream.Read(buffer, read, count - read);
            if (n <= 0) break;
            read += n;
        }
        return read;
    }
}

/// <summary>
/// A <see cref="IBlockSource"/> over a raw device that only accepts sector-aligned reads: every request
/// is widened to whole sectors and the wanted bytes are copied out. Read-only.
/// </summary>
public sealed class AlignedBlockSource : IBlockSource
{
    private readonly Stream _device;
    private readonly long _base;
    private readonly int _sector;
    public AlignedBlockSource(Stream device, long baseOffset, int sectorSize)
    {
        _device = device; _base = baseOffset; _sector = sectorSize;
    }

    public int Read(long offset, byte[] buffer, int count)
    {
        long abs = _base + offset;
        long start = abs / _sector * _sector;
        long end = (abs + count + _sector - 1) / _sector * _sector;
        var tmp = new byte[end - start];
        _device.Seek(start, SeekOrigin.Begin);
        int read = 0;
        while (read < tmp.Length)
        {
            int n = _device.Read(tmp, read, tmp.Length - read);
            if (n <= 0) break;
            read += n;
        }
        int skip = (int)(abs - start);
        int available = Math.Max(0, Math.Min(count, read - skip));
        Array.Copy(tmp, skip, buffer, 0, available);
        return available;
    }
}

/// <summary>
/// Minimal read-only FAT12/16/32 reader: enough to find a file by path and read it. LES uses it to read
/// <c>product.dat</c> from a Lumia's DPP partition (the way WOA Deployer tells a 950 from a 950 XL)
/// without mounting the partition. It never writes.
/// </summary>
public sealed class FatReader
{
    private const int MaxFileBytes = 8 * 1024 * 1024;

    private readonly IBlockSource _src;
    private readonly int _bytesPerSector;
    private readonly int _sectorsPerCluster;
    private readonly long _fatOffset;
    private readonly long _rootDirOffset;
    private readonly int _rootDirBytes;
    private readonly long _dataOffset;
    private readonly uint _rootCluster;
    private readonly long _clusterCount;

    public int FatType { get; }

    private FatReader(IBlockSource src, int bps, int spc, long fatOffset, long rootDirOffset, int rootDirBytes,
                      long dataOffset, uint rootCluster, long clusterCount, int fatType)
    {
        _src = src; _bytesPerSector = bps; _sectorsPerCluster = spc; _fatOffset = fatOffset;
        _rootDirOffset = rootDirOffset; _rootDirBytes = rootDirBytes; _dataOffset = dataOffset;
        _rootCluster = rootCluster; _clusterCount = clusterCount; FatType = fatType;
    }

    private int ClusterBytes => _bytesPerSector * _sectorsPerCluster;

    /// <summary>Parses the boot sector. Returns null (with a reason) when it isn't a FAT volume.</summary>
    public static FatReader? Open(IBlockSource src, out string? error)
    {
        error = null;
        var bs = new byte[512];
        if (src.Read(0, bs, 512) < 512) { error = "Could not read the boot sector."; return null; }
        if (bs[510] != 0x55 || bs[511] != 0xAA) { error = "No boot-sector signature (not a FAT volume)."; return null; }

        int bps = BinaryPrimitives.ReadUInt16LittleEndian(bs.AsSpan(11));
        int spc = bs[13];
        int reserved = BinaryPrimitives.ReadUInt16LittleEndian(bs.AsSpan(14));
        int numFats = bs[16];
        int rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(bs.AsSpan(17));
        long totSec = BinaryPrimitives.ReadUInt16LittleEndian(bs.AsSpan(19));
        long fatSz = BinaryPrimitives.ReadUInt16LittleEndian(bs.AsSpan(22));
        if (totSec == 0) totSec = BinaryPrimitives.ReadUInt32LittleEndian(bs.AsSpan(32));
        if (fatSz == 0) fatSz = BinaryPrimitives.ReadUInt32LittleEndian(bs.AsSpan(36));

        if (bps is not (512 or 1024 or 2048 or 4096) || spc == 0 || (spc & (spc - 1)) != 0
            || reserved == 0 || numFats == 0 || fatSz == 0 || totSec == 0)
        {
            error = "Boot sector values are not those of a FAT volume.";
            return null;
        }

        int rootDirSectors = (rootEntries * 32 + bps - 1) / bps;
        long firstData = reserved + numFats * fatSz + rootDirSectors;
        if (firstData >= totSec) { error = "FAT layout exceeds the volume."; return null; }
        long clusters = (totSec - firstData) / spc;
        int type = clusters < 4085 ? 12 : clusters < 65525 ? 16 : 32;
        uint rootCluster = type == 32 ? BinaryPrimitives.ReadUInt32LittleEndian(bs.AsSpan(44)) : 0;

        return new FatReader(src, bps, spc,
            fatOffset: (long)reserved * bps,
            rootDirOffset: (reserved + numFats * fatSz) * bps,
            rootDirBytes: rootDirSectors * bps,
            dataOffset: firstData * bps,
            rootCluster: rootCluster,
            clusterCount: clusters,
            fatType: type);
    }

    /// <summary>A directory entry (8.3 or long name).</summary>
    public sealed record Entry(string Name, bool IsDirectory, uint FirstCluster, uint Size);

    /// <summary>Lists the root directory.</summary>
    public IReadOnlyList<Entry> ListRoot() => ParseDirectory(ReadRootDirectoryBytes());

    /// <summary>Reads a file by path ("MMO/product.dat", case-insensitive). Null when not found.</summary>
    public byte[]? ReadFile(string path)
    {
        var parts = path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var entries = ListRoot();
        for (int i = 0; i < parts.Length; i++)
        {
            var e = entries.FirstOrDefault(x => string.Equals(x.Name, parts[i], StringComparison.OrdinalIgnoreCase));
            if (e is null) return null;
            bool last = i == parts.Length - 1;
            if (last) return e.IsDirectory ? null : ReadChain(e.FirstCluster, e.Size);
            if (!e.IsDirectory) return null;
            entries = ParseDirectory(ReadChain(e.FirstCluster, null));
        }
        return null;
    }

    private byte[] ReadRootDirectoryBytes()
    {
        if (FatType == 32) return ReadChain(_rootCluster, null);
        var buf = new byte[_rootDirBytes];
        int n = _src.Read(_rootDirOffset, buf, buf.Length);
        return n == buf.Length ? buf : buf[..n];
    }

    /// <summary>Follows a cluster chain. With <paramref name="size"/> null it reads the whole chain (directories).</summary>
    private byte[] ReadChain(uint first, uint? size)
    {
        if (size is 0) return Array.Empty<byte>();
        long limit = size ?? MaxFileBytes;
        if (limit > MaxFileBytes) throw new InvalidDataException("File is larger than LES reads from a FAT volume.");

        using var ms = new MemoryStream();
        var buf = new byte[ClusterBytes];
        uint cluster = first;
        var seen = new HashSet<uint>();
        while (cluster >= 2 && cluster < _clusterCount + 2 && ms.Length < limit)
        {
            if (!seen.Add(cluster)) throw new InvalidDataException("Cluster chain loops.");
            long off = _dataOffset + (long)(cluster - 2) * ClusterBytes;
            int n = _src.Read(off, buf, buf.Length);
            if (n <= 0) break;
            ms.Write(buf, 0, (int)Math.Min(n, limit - ms.Length));
            cluster = NextCluster(cluster);
        }
        var data = ms.ToArray();
        if (size is uint s && data.Length < s) throw new InvalidDataException("File data ends before its recorded size.");
        return data;
    }

    private uint NextCluster(uint cluster)
    {
        var b = new byte[4];
        switch (FatType)
        {
            case 12:
            {
                long off = cluster + cluster / 2;
                _src.Read(_fatOffset + off, b, 2);
                int v = BinaryPrimitives.ReadUInt16LittleEndian(b);
                v = (cluster & 1) == 1 ? v >> 4 : v & 0xFFF;
                return v >= 0xFF8 ? 0 : (uint)v;
            }
            case 16:
            {
                _src.Read(_fatOffset + cluster * 2L, b, 2);
                int v = BinaryPrimitives.ReadUInt16LittleEndian(b);
                return v >= 0xFFF8 ? 0 : (uint)v;
            }
            default:
            {
                _src.Read(_fatOffset + cluster * 4L, b, 4);
                uint v = BinaryPrimitives.ReadUInt32LittleEndian(b) & 0x0FFFFFFF;
                return v >= 0x0FFFFFF8 ? 0 : v;
            }
        }
    }

    private static List<Entry> ParseDirectory(byte[] dir)
    {
        var list = new List<Entry>();
        var lfn = new SortedDictionary<int, string>();
        for (int i = 0; i + 32 <= dir.Length; i += 32)
        {
            var e = dir.AsSpan(i, 32);
            if (e[0] == 0x00) break;
            if (e[0] == 0xE5) { lfn.Clear(); continue; }
            byte attr = e[11];
            if (attr == 0x0F)
            {
                int seq = e[0] & 0x1F;
                var chars = new byte[26];
                e.Slice(1, 10).CopyTo(chars);
                e.Slice(14, 12).CopyTo(chars.AsSpan(10));
                e.Slice(28, 4).CopyTo(chars.AsSpan(22));
                var part = Encoding.Unicode.GetString(chars);
                int nul = part.IndexOf('\0');
                if (nul >= 0) part = part[..nul];
                lfn[seq] = part;
                continue;
            }
            if ((attr & 0x08) != 0) { lfn.Clear(); continue; } // volume label

            string shortName = Encoding.ASCII.GetString(e[..8]).TrimEnd();
            string ext = Encoding.ASCII.GetString(e.Slice(8, 3)).TrimEnd();
            if (shortName.Length > 0 && shortName[0] == (char)0x05) shortName = (char)0xE5 + shortName[1..];
            string name = lfn.Count > 0 ? string.Concat(lfn.Values) : ext.Length > 0 ? $"{shortName}.{ext}" : shortName;
            lfn.Clear();
            if (name is "." or "..") continue;

            uint hi = BinaryPrimitives.ReadUInt16LittleEndian(e.Slice(20, 2));
            uint lo = BinaryPrimitives.ReadUInt16LittleEndian(e.Slice(26, 2));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(e.Slice(28, 4));
            list.Add(new Entry(name, (attr & 0x10) != 0, (hi << 16) | lo, size));
        }
        return list;
    }
}
