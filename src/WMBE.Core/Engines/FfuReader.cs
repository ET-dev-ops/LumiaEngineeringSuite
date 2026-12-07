using System.Text;
using System.Text.RegularExpressions;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Reads metadata from a Full Flash Update (FFU) firmware file without flashing it. Validates the
/// "SignedImage " security header, locates the "ImageFlash  " image header, and extracts the image
/// <em>manifest</em> (INI-style text) to surface the device/platform identity, sector size and
/// version — the facts a later device-compatibility check needs. Strictly read-only; the original
/// FFU file is never modified or overwritten.
///
/// FFU v1 layout (little-endian):
///   SECURITY_HEADER { u32 cbSize; char sig[12]="SignedImage "; u32 chunkSizeKb; u32 algId;
///                     u32 catalogSize; u32 hashTableSize; } then catalog + hash table, padded to a
///   chunk boundary. IMAGE_HEADER { u32 cbSize; char sig[12]="ImageFlash  "; u32 manifestLength;
///   u32 chunkSize; } then the manifest text, padded to a chunk boundary, then the store/payload.
/// Full store-header and write-descriptor parsing (and catalog signature verification) are a later,
/// flash-time concern and are deliberately not done here.
/// </summary>
public static class FfuReader
{
    private const int SecurityHeaderSize = 32;
    private const int ImageHeaderSize = 24;
    private const string SecuritySignature = "SignedImage ";  // 12 chars incl. trailing space
    private const string ImageSignature = "ImageFlash  ";     // 12 chars incl. two trailing spaces
    private const long MaxManifestBytes = 4L * 1024 * 1024;    // manifests are a few KB; cap defensively

    public static FfuInfo Read(string path)
    {
        var info = new FfuInfo { FilePath = path };
        try
        {
            if (!File.Exists(path)) { info.Error = "File not found."; return info; }
            info.FileName = Path.GetFileName(path);
            using var fs = File.OpenRead(path);
            info.FileSize = fs.Length;

            var sec = new byte[SecurityHeaderSize];
            if (!TryReadAt(fs, 0, sec, SecurityHeaderSize))
            { info.Error = "File too small to be an FFU."; return info; }

            if (Ascii(sec, 4, 12) != SecuritySignature)
            { info.Error = "Not an FFU (missing \"SignedImage \" security signature)."; return info; }

            info.IsFfu = true;
            info.ChunkSizeKb = BitConverter.ToUInt32(sec, 16);
            info.AlgorithmId = BitConverter.ToUInt32(sec, 20);
            info.CatalogSize = BitConverter.ToUInt32(sec, 24);
            info.HashTableSize = BitConverter.ToUInt32(sec, 28);

            long chunk = info.ChunkSizeBytes;
            if (chunk <= 0)
            { info.Error = "FFU security header reports a zero chunk size."; return info; }

            long imageHeaderOffset = Align(SecurityHeaderSize + (long)info.CatalogSize + info.HashTableSize, chunk);
            var img = new byte[ImageHeaderSize];
            if (!TryReadAt(fs, imageHeaderOffset, img, ImageHeaderSize))
                return info; // valid signed FFU, but we can't reach the image header — report security facts only.

            if (Ascii(img, 4, 12) != ImageSignature)
                return info; // signed FFU whose image header isn't where v1 expects (version variance) — honest partial.

            info.ImageHeaderFound = true;
            info.ManifestLength = BitConverter.ToUInt32(img, 16);

            if (info.ManifestLength > 0 && info.ManifestLength <= MaxManifestBytes)
            {
                long manifestOffset = imageHeaderOffset + ImageHeaderSize;
                var man = new byte[info.ManifestLength];
                if (TryReadAt(fs, manifestOffset, man, (int)info.ManifestLength))
                {
                    var text = Encoding.ASCII.GetString(man).TrimEnd('\0').Trim();
                    info.ManifestText = text;
                    info.Manifest = ParseManifest(text);
                    info.PlatformIds = ExtractPlatformIds(text, info.Manifest);
                    info.SectorSize = info.Lookup("SectorSize");
                    info.OsVersion = info.Lookup("OSVersion") ?? info.Lookup("OsVersion") ?? info.Lookup("Version");
                }
            }

            return info;
        }
        catch (Exception ex)
        {
            info.Error = ex.Message;
            return info;
        }
    }

    /// <summary>Parses an INI-style manifest into section → (key → value). Pure; unit-testable.</summary>
    public static Dictionary<string, Dictionary<string, string>> ParseManifest(string text)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        result[""] = current;
        if (string.IsNullOrEmpty(text)) return result;

        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;

            if (line[0] == '[' && line[^1] == ']')
            {
                var name = line[1..^1].Trim();
                if (!result.TryGetValue(name, out current!))
                {
                    current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    result[name] = current;
                }
                continue;
            }

            int sep = line.IndexOf('=');
            if (sep < 0) sep = line.IndexOf(':');
            if (sep <= 0) continue;
            var key = line[..sep].Trim();
            var val = line[(sep + 1)..].Trim();
            if (key.Length > 0) current[key] = val;
        }

        return result;
    }

    // Lumia platform ids look like "Microsoft.MSM8994.P6211" / "Qualcomm.APQ8094.*".
    private static readonly Regex PlatformIdPattern =
        new(@"\b[A-Za-z][A-Za-z0-9]*\.[A-Za-z]{2,4}[0-9]{3,5}\.[A-Za-z0-9_]+\b", RegexOptions.Compiled);

    private static List<string> ExtractPlatformIds(string text, Dictionary<string, Dictionary<string, string>> manifest)
    {
        var ids = new List<string>();
        foreach (var section in manifest.Values)
            foreach (var kv in section)
                if (kv.Key.Replace(" ", "").Equals("PlatformID", StringComparison.OrdinalIgnoreCase)
                    && kv.Value.Length > 0)
                    ids.Add(kv.Value);

        foreach (Match m in PlatformIdPattern.Matches(text))
            ids.Add(m.Value);

        return ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static long Align(long value, long alignment) => (value + alignment - 1) / alignment * alignment;

    private static string Ascii(byte[] buffer, int offset, int length) =>
        Encoding.ASCII.GetString(buffer, offset, length);

    private static bool TryReadAt(Stream s, long offset, byte[] buffer, int count)
    {
        if (offset < 0 || offset + count > s.Length) return false;
        s.Seek(offset, SeekOrigin.Begin);
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buffer, read, count - read);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }
}
