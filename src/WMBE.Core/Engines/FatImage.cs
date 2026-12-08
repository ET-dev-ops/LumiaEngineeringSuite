using System.Text;

namespace Wmbe.Core.Engines;

/// <summary>
/// A minimal, self-contained FAT16/FAT32 image reader/writer for the Lumia EFIESP partition. Supports
/// what the native bootloader unlock needs and nothing more: read a file by path, overwrite bytes inside
/// a file without changing its size (hash-verified boot-file patches), and replace a file with new
/// content of any size (taking <c>mobilestartup.efi</c> from a donor FFU), growing or shrinking its
/// cluster chain and updating its directory entry. Long file names (LFN) are understood.
///
/// <para>The image is fully owned by this class (a private copy of the bytes); <see cref="ToArray"/>
/// returns the modified partition for flashing. No code was copied — implemented from the FAT format,
/// mirroring the operations WPinternals performs through DiscUtils. Pure and unit-tested.</para>
/// </summary>
public sealed class FatImage : IDisposable
{
    private readonly byte[] _image;
    private readonly int _bytesPerSector, _sectorsPerCluster, _clusterBytes;
    private readonly int _fatCount, _fatStartSector, _fatSectors, _rootDirSector, _rootDirSectors, _dataSector;
    private readonly bool _fat32;
    private readonly uint _rootCluster;

    public FatImage(byte[] image)
    {
        _image = image ?? throw new ArgumentNullException(nameof(image));
        if (_image.Length < 512 || _image[510] != 0x55 || _image[511] != 0xAA)
            throw new InvalidDataException("Not a FAT volume (missing 0x55AA boot signature).");

        _bytesPerSector = BitConverter.ToUInt16(_image, 0x0B);
        _sectorsPerCluster = _image[0x0D];
        int reserved = BitConverter.ToUInt16(_image, 0x0E);
        _fatCount = _image[0x10];
        int rootEntries = BitConverter.ToUInt16(_image, 0x11);
        int fat16Sectors = BitConverter.ToUInt16(_image, 0x16);
        _fatStartSector = reserved;

        _fat32 = rootEntries == 0;
        if (_bytesPerSector == 0 || _sectorsPerCluster == 0 || _fatCount == 0)
            throw new InvalidDataException("Invalid FAT BIOS parameter block.");

        if (_fat32)
        {
            _fatSectors = (int)BitConverter.ToUInt32(_image, 0x24);
            _rootCluster = BitConverter.ToUInt32(_image, 0x2C);
            _rootDirSector = _fatStartSector + _fatCount * _fatSectors; // root is a cluster chain, not a fixed region
            _rootDirSectors = 0;
            _dataSector = _rootDirSector;
        }
        else
        {
            _fatSectors = fat16Sectors;
            _rootDirSector = _fatStartSector + _fatCount * _fatSectors;
            _rootDirSectors = (rootEntries * 32 + _bytesPerSector - 1) / _bytesPerSector;
            _dataSector = _rootDirSector + _rootDirSectors;
        }
        _clusterBytes = _bytesPerSector * _sectorsPerCluster;
    }

    public byte[] ToArray() => _image;

    public void Dispose() { }

    /// <summary>Reads a whole file by absolute path (e.g. "\Windows\System32\Boot\mobilestartup.efi").</summary>
    public byte[] ReadFile(string path)
    {
        var entry = FindEntry(path);
        var bytes = new byte[entry.Size];
        int written = 0;
        uint cluster = entry.FirstCluster;
        while (written < bytes.Length)
        {
            int offset = ClusterOffset(cluster);
            int count = Math.Min(_clusterBytes, bytes.Length - written);
            Buffer.BlockCopy(_image, offset, bytes, written, count);
            written += count;
            cluster = NextCluster(cluster);
        }
        return bytes;
    }

    public bool FileExists(string path) => TryFindEntry(path) is not null;

    /// <summary>Overwrites <paramref name="count"/> bytes at <paramref name="offset"/> inside a file, keeping its size.</summary>
    public void OverwriteFile(string path, long offset, byte[] data, int? count = null)
    {
        var entry = FindEntry(path);
        int n = count ?? data.Length;
        if (offset < 0 || offset + n > entry.Size)
            throw new ArgumentOutOfRangeException(nameof(offset), "The write would go past the end of the file.");
        uint cluster = entry.FirstCluster;
        long position = 0;
        int written = 0;
        while (written < n)
        {
            long clusterEnd = position + _clusterBytes;
            if (offset < clusterEnd)
            {
                int inCluster = (int)(offset - position);
                int chunk = (int)Math.Min(n - written, _clusterBytes - inCluster);
                Buffer.BlockCopy(data, written, _image, ClusterOffset(cluster) + inCluster, chunk);
                written += chunk;
                offset += chunk;
            }
            position = clusterEnd;
            cluster = NextCluster(cluster);
        }
    }

    /// <summary>Replaces a file's whole content (any size), adjusting its cluster chain and directory entry.</summary>
    public void ReplaceFile(string path, byte[] content)
    {
        var entry = FindEntry(path);
        int needed = Math.Max(1, (content.Length + _clusterBytes - 1) / _clusterBytes);
        var chain = ReadChain(entry.FirstCluster, needed);

        if (chain.Count > needed)
        {
            // Shrink: free the tail and terminate the chain at the new last cluster.
            uint last = chain[needed - 1];
            uint firstFree = chain[needed];
            uint current = firstFree;
            while (!IsEndOfChain(current))
            {
                uint next = ReadFat(current);
                WriteFat(current, 0);
                current = next;
            }
            WriteFat(current, 0);
            WriteFat(last, EndOfChainMarker());
            chain.RemoveRange(needed, chain.Count - needed);
        }
        else if (chain.Count < needed)
        {
            // Grow: allocate free clusters and link them on.
            uint last = chain[^1];
            while (chain.Count < needed)
            {
                uint free = AllocateCluster(last);
                WriteFat(last, free);
                WriteFat(free, EndOfChainMarker());
                chain.Add(free);
                last = free;
            }
        }

        for (int i = 0; i < needed; i++)
        {
            int offset = ClusterOffset(chain[i]);
            int count = Math.Min(_clusterBytes, content.Length - i * _clusterBytes);
            if (count > 0) Buffer.BlockCopy(content, i * _clusterBytes, _image, offset, count);
            if (count < _clusterBytes) Array.Clear(_image, offset + count, _clusterBytes - count);
        }

        // Update the directory entry: first cluster (unchanged) and the new size.
        WriteUInt32(_image, entry.DirectoryEntryOffset + 0x1C, (uint)content.Length);
    }

    // ---------------------------------------------------------------- entries

    private sealed record FatEntry(string Name, uint FirstCluster, long Size, int DirectoryEntryOffset);

    private FatEntry FindEntry(string path) =>
        TryFindEntry(path) ?? throw new System.IO.FileNotFoundException($"\"{path}\" wasn't found in the FAT image.", path);

    private FatEntry? TryFindEntry(string path)
    {
        var parts = path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        uint directoryCluster = 0; // 0 = the fixed FAT16 root region
        FatEntry? current = null;
        bool isRoot = true;
        for (int i = 0; i < parts.Length; i++)
        {
            current = isRoot
                ? FindInRootDirectory(parts[i])
                : FindInDirectory(directoryCluster, parts[i]);
            if (current is null) return null;
            if (i < parts.Length - 1)
            {
                directoryCluster = current.FirstCluster;
                isRoot = false;
            }
        }
        return current;
    }

    private FatEntry? FindInRootDirectory(string name)
    {
        if (_fat32) return FindInDirectory(_rootCluster, name);
        var entries = ReadDirectoryEntries(_rootDirSector * _bytesPerSector, _rootDirSectors * _bytesPerSector);
        return entries.FirstOrDefault(e => NameEquals(e.Name, name));
    }

    private FatEntry? FindInDirectory(uint cluster, string name)
    {
        uint current = cluster;
        while (!IsEndOfChain(current))
        {
            var entries = ReadDirectoryEntries(ClusterOffset(current), _clusterBytes);
            var match = entries.FirstOrDefault(e => NameEquals(e.Name, name));
            if (match is not null) return match;
            current = NextCluster(current);
        }
        return null;
    }

    private static bool NameEquals(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private IEnumerable<FatEntry> ReadDirectoryEntries(int offset, int length)
    {
        var lfnParts = new List<(int Sequence, string Text)>();
        for (int i = 0; i < length; i += 32)
        {
            int e = offset + i;
            byte first = _image[e];
            if (first == 0x00) { lfnParts.Clear(); continue; } // end of directory
            byte attr = _image[e + 0x0B];
            if (first == 0xE5) { lfnParts.Clear(); continue; } // deleted

            if (attr == 0x0F)
            {
                int sequence = first & 0x1F;
                var text = Encoding.Unicode.GetString(_image, e + 1, 10)
                           + Encoding.Unicode.GetString(_image, e + 14, 12)
                           + Encoding.Unicode.GetString(_image, e + 28, 4);
                // After the name, an LFN slot holds a 0x0000 terminator then 0xFFFF padding. Cut at the
                // terminator so the padding doesn't become part of the name (it won't TrimEnd away).
                int nul = text.IndexOf('\0');
                if (nul >= 0) text = text[..nul];
                lfnParts.Add((sequence, text));
                continue;
            }
            if ((attr & 0x08) != 0) { lfnParts.Clear(); continue; } // volume label

            string name;
            if (lfnParts.Count > 0)
            {
                lfnParts.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));
                name = string.Concat(lfnParts.Select(p => p.Text)).TrimEnd('\0', ' ');
            }
            else
            {
                var baseName = Encoding.ASCII.GetString(_image, e, 8).TrimEnd(' ');
                var extension = Encoding.ASCII.GetString(_image, e + 8, 3).TrimEnd(' ');
                name = extension.Length > 0 ? baseName + "." + extension : baseName;
            }
            lfnParts.Clear();

            uint cluster = _fat32
                ? (uint)((BitConverter.ToUInt16(_image, e + 0x14) << 16) | BitConverter.ToUInt16(_image, e + 0x1A))
                : BitConverter.ToUInt16(_image, e + 0x1A);
            uint size = BitConverter.ToUInt32(_image, e + 0x1C);
            yield return new FatEntry(name, cluster, size, e);
        }
    }

    // ---------------------------------------------------------------- clusters

    private int ClusterOffset(uint cluster) =>
        (_dataSector + ((int)cluster - 2) * _sectorsPerCluster) * _bytesPerSector;

    private List<uint> ReadChain(uint first, int max)
    {
        var chain = new List<uint>();
        uint current = first;
        while (chain.Count < max && !IsEndOfChain(current))
        {
            chain.Add(current);
            current = NextCluster(current);
        }
        return chain;
    }

    private uint NextCluster(uint current)
    {
        if (IsEndOfChain(current)) throw new InvalidDataException("The file's cluster chain ends before all its data was read.");
        return ReadFat(current);
    }

    private bool IsEndOfChain(uint cluster) => _fat32 ? cluster >= 0x0FFFFFF8 : cluster >= 0xFFF8 || cluster == 0;
    private uint EndOfChainMarker() => _fat32 ? 0x0FFFFFFFu : 0xFFFFu;

    private uint ReadFat(uint cluster)
    {
        int offset = _fatStartSector * _bytesPerSector + (int)cluster * (_fat32 ? 4 : 2);
        return _fat32 ? BitConverter.ToUInt32(_image, offset) & 0x0FFFFFFF : BitConverter.ToUInt16(_image, offset);
    }

    private void WriteFat(uint cluster, uint value)
    {
        // Every FAT copy is updated, so the volume stays consistent.
        for (int copy = 0; copy < _fatCount; copy++)
        {
            int offset = (_fatStartSector + copy * _fatSectors) * _bytesPerSector + (int)cluster * (_fat32 ? 4 : 2);
            if (_fat32)
            {
                uint old = BitConverter.ToUInt32(_image, offset);
                WriteUInt32(_image, offset, (old & 0xF0000000) | (value & 0x0FFFFFFF));
            }
            else
            {
                _image[offset] = (byte)value;
                _image[offset + 1] = (byte)(value >> 8);
            }
        }
    }

    private uint AllocateCluster(uint after)
    {
        uint total = (uint)(_image.Length - _dataSector * _bytesPerSector) / (uint)_clusterBytes + 2;
        for (uint i = 0; i < total - 2; i++)
        {
            uint candidate = 2 + (after - 1 + i) % (total - 2);
            if (candidate < 2) continue;
            if (ReadFat(candidate) == 0) return candidate;
        }
        throw new InvalidDataException("The FAT volume has no free clusters left.");
    }

    private static void WriteUInt32(byte[] buf, int off, uint v)
    {
        buf[off] = (byte)v; buf[off + 1] = (byte)(v >> 8); buf[off + 2] = (byte)(v >> 16); buf[off + 3] = (byte)(v >> 24);
    }
}
