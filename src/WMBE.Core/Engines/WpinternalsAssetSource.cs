using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace Wmbe.Core.Engines;

/// <summary>The unlock assets LES sources from the user's own WPinternals at runtime (LES ships none of them).</summary>
public sealed class WpinternalsAssets
{
    /// <summary>The secure-boot-disabled UEFI_BS_NV image, decompressed (256 KiB on Spec B phones).</summary>
    public required byte[] SecureBootNvImage { get; init; }
    /// <summary>The PatchDefinitions.xml contents (per-OS-build boot-file patches).</summary>
    public required string PatchDefinitionsXml { get; init; }
    /// <summary>Human-readable provenance for the UI/log.</summary>
    public required string SourceDescription { get; init; }
}

/// <summary>
/// Sources the bootloader-unlock assets (the <c>SB</c> secure-boot-disabled NV image and
/// <c>PatchDefinitions.xml</c>) from the user's own WPinternals installation at runtime — LES never
/// bundles or redistributes them (docs/features/LUMIA_UNLOCK.md, layer 2).
///
/// <para>Everything is read <b>offline</b>: no WPinternals code is loaded or executed. Plain (source-built)
/// WPinternals keeps the assets as manifest resources of the exe. The released 2.8 binary on the user's
/// Desktop is obfuscated, so the assets live one level deeper: the exe's GUID-named resources are
/// DES-encrypted, deflate-compressed embedded libraries (a "{z}" container), and the library carries
/// <c>WPinternals.SB</c> and <c>WPinternals.PatchDefinitions.xml</c>. The container format and the DES
/// key/IV were recovered by reverse-engineering that binary (ILSpy + REA's managed inspection).</para>
/// </summary>
public static class WpinternalsAssetSource
{
    // The DES key/IV pair the obfuscator's runtime uses for its encrypted resource packs (constant in 2.8).
    private static readonly byte[] PackKey = { 107, 214, 13, 79, 51, 141, 23, 199 };
    private static readonly byte[] PackIv = { 122, 30, 218, 228, 30, 60, 39, 249 };

    /// <summary>Reads the unlock assets from a WPinternals.exe (obfuscated or source-built).</summary>
    public static WpinternalsAssets Read(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            throw new FileNotFoundException("WPinternals.exe wasn't found.", exePath);

        var exeBytes = File.ReadAllBytes(exePath);
        var resources = ReadManifestResources(exeBytes);
        string source = $"{Path.GetFileName(exePath)}";

        byte[]? sb = null;
        byte[]? patchXml = null;
        if (!TryFind(resources, out sb, "WPinternals.SB", "WPinternals.Assets.SB") ||
            !TryFind(resources, out patchXml, "WPinternals.PatchDefinitions.xml", "WPinternals.Assets.PatchDefinitions.xml"))
        {
            // Obfuscated build: decrypt + inflate the embedded libraries and look inside them.
            foreach (var (name, blob) in resources)
            {
                if (!name.StartsWith('{') || blob.Length < 16 || blob[0] != 0x7B || blob[1] != 0x7A || blob[2] != 0x7D) continue;
                byte[] inner;
                try { inner = UnpackResourcePack(blob); }
                catch (Exception) { continue; } // not this kind of pack — skip
                if (inner.Length < 2 || inner[0] != 'M' || inner[1] != 'Z') continue;

                var library = ReadManifestResources(inner);
                TryFind(library, out sb, "WPinternals.SB", "WPinternals.Assets.SB");
                TryFind(library, out patchXml, "WPinternals.PatchDefinitions.xml", "WPinternals.Assets.PatchDefinitions.xml");
                if (sb is not null && patchXml is not null)
                {
                    source += " (obfuscated; assets read from its embedded library)";
                    break;
                }
            }
        }

        if (sb is null) throw new InvalidDataException("The secure-boot (SB) asset wasn't found in this WPinternals build.");
        if (patchXml is null) throw new InvalidDataException("PatchDefinitions.xml wasn't found in this WPinternals build.");

        return new WpinternalsAssets
        {
            SecureBootNvImage = DecompressCompressedPartition(sb),
            PatchDefinitionsXml = Encoding.UTF8.GetString(patchXml),
            SourceDescription = source
        };
    }

    /// <summary>Decompresses a WPinternals "CompressedPartition" blob (0xFF + name + version + size + GZip).</summary>
    public static byte[] DecompressCompressedPartition(byte[] blob)
    {
        const string magic = "CompressedPartition";
        if (blob is null || blob.Length < 0x12 + magic.Length || blob[0] != 0xFF)
            throw new InvalidDataException("Not a WPinternals CompressedPartition blob.");
        if (Encoding.ASCII.GetString(blob, 1, magic.Length) != magic)
            throw new InvalidDataException("The CompressedPartition name doesn't match.");

        int offset = 1 + magic.Length + 1;               // 0xFF + name + trailing zero
        uint version = BitConverter.ToUInt32(blob, offset);
        if (version != 1) throw new InvalidDataException($"Unsupported CompressedPartition version {version}.");
        int headerSize = (int)BitConverter.ToUInt32(blob, offset + 4);
        ulong declaredLength = BitConverter.ToUInt64(blob, offset + 8);

        using var input = new MemoryStream(blob, headerSize, blob.Length - headerSize, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        var data = output.ToArray();
        if ((ulong)data.Length != declaredLength)
            throw new InvalidDataException($"The NV image decompressed to {data.Length} bytes; the header declares {declaredLength}.");
        return data;
    }

    /// <summary>Unpacks an obfuscator "{z}" resource pack: DES (CBC) then chunked deflate.</summary>
    public static byte[] UnpackResourcePack(byte[] blob)
    {
        if (blob.Length < 16 || blob[0] != 0x7B || blob[1] != 0x7A || blob[2] != 0x7D)
            throw new InvalidDataException("Not a \"{z}\" resource pack.");
        if (blob[3] != 2) throw new InvalidDataException($"Unsupported resource pack version {blob[3]}.");

        using var des = DES.Create();
        des.Key = PackKey;
        des.IV = PackIv;
        des.Padding = PaddingMode.None;
        using var decryptor = des.CreateDecryptor();
        var inner = decryptor.TransformFinalBlock(blob, 4, blob.Length - 4);

        // Inner container: "{z}" version 1 — u32 total size, then per chunk: u32 packed size, u32 raw size, deflate.
        if (inner.Length < 16 || inner[0] != 0x7B || inner[1] != 0x7A || inner[2] != 0x7D || inner[3] != 1)
            throw new InvalidDataException("The decrypted resource pack has an unexpected inner header.");
        uint total = BitConverter.ToUInt32(inner, 4);
        var output = new MemoryStream();
        int offset = 8;
        while (output.Length < total)
        {
            int packedSize = (int)BitConverter.ToUInt32(inner, offset);
            int rawSize = (int)BitConverter.ToUInt32(inner, offset + 4);
            offset += 8;
            using var chunk = new MemoryStream(inner, offset, packedSize, writable: false);
            using var deflate = new DeflateStream(chunk, CompressionMode.Decompress);
            deflate.CopyTo(output);
            offset += packedSize;
            if (rawSize <= 0 || packedSize <= 0) break;
        }
        var result = output.ToArray();
        if (result.Length != total) throw new InvalidDataException("The resource pack didn't fully decompress.");
        return result;
    }

    private static bool TryFind(Dictionary<string, byte[]> resources, out byte[]? data, params string[] names)
    {
        foreach (var name in names)
            if (resources.TryGetValue(name, out data)) return true;
        data = null;
        return false;
    }

    /// <summary>Reads a PE/CLI assembly's embedded manifest resources without loading or executing it.</summary>
    public static Dictionary<string, byte[]> ReadManifestResources(byte[] assemblyBytes)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var pe = new PEReader(new MemoryStream(assemblyBytes, writable: false));
        var md = pe.GetMetadataReader();
        if (!pe.PEHeaders.IsCoffOnly && pe.PEHeaders.CorHeader is { } cor)
        {
            int resourceRva = cor.ResourcesDirectory.RelativeVirtualAddress;
            int fileOffset = RvaToOffset(pe, resourceRva);
            foreach (var handle in md.ManifestResources)
            {
                var resource = md.GetManifestResource(handle);
                if (!resource.Implementation.IsNil) continue; // only embedded resources
                string name = md.GetString(resource.Name);
                int offset = fileOffset + (int)resource.Offset;
                int length = BitConverter.ToInt32(assemblyBytes, offset);
                var data = new byte[length];
                Buffer.BlockCopy(assemblyBytes, offset + 4, data, 0, length);
                result[name] = data;
            }
        }
        return result;
    }

    private static int RvaToOffset(PEReader pe, int rva)
    {
        foreach (var section in pe.PEHeaders.SectionHeaders)
            if (rva >= section.VirtualAddress && rva < section.VirtualAddress + section.VirtualSize)
                return section.PointerToRawData + (rva - section.VirtualAddress);
        throw new InvalidDataException($"RVA 0x{rva:X} isn't inside any PE section.");
    }
}
