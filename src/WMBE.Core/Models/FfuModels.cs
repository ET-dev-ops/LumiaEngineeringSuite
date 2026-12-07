namespace Wmbe.Core.Models;

/// <summary>
/// Metadata read from a Full Flash Update (FFU) firmware container, without flashing anything.
/// Scoped to the parts of the FFU v1 format that are reliably parseable from the headers: the
/// signed-image security header, the image header, and the image <em>manifest</em> (an INI-style
/// text block that carries device/platform identity and version info). Signature-chain verification
/// (catalog) and the binary store/write-descriptor tables are intentionally out of scope here —
/// surfaced as sizes only — because those are the destructive-flash concerns of a later stage.
/// Read-only; the original FFU is never modified.
/// </summary>
public sealed class FfuInfo
{
    public bool IsFfu { get; set; }
    public string? Error { get; set; }
    public string FilePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public long FileSize { get; set; }

    // Security header ("SignedImage ").
    public uint ChunkSizeKb { get; set; }
    public long ChunkSizeBytes => (long)ChunkSizeKb * 1024;
    public uint AlgorithmId { get; set; }
    public uint CatalogSize { get; set; }
    public uint HashTableSize { get; set; }

    // Image header ("ImageFlash  ") + manifest.
    public bool ImageHeaderFound { get; set; }
    public uint ManifestLength { get; set; }
    public string? ManifestText { get; set; }

    /// <summary>Parsed INI sections of the manifest: section → (key → value).</summary>
    public Dictionary<string, Dictionary<string, string>> Manifest { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Device/platform identifiers found in the manifest (e.g. "Microsoft.MSM8994.P6211").
    /// On Lumia these encode the SoC and board, which is what device-compatibility checks match on.</summary>
    public List<string> PlatformIds { get; set; } = new();

    public string? SectorSize { get; set; }
    public string? OsVersion { get; set; }

    /// <summary>A value looked up case-insensitively across all manifest sections (first match).</summary>
    public string? Lookup(string key)
    {
        foreach (var section in Manifest.Values)
            if (section.TryGetValue(key, out var v)) return v;
        return null;
    }
}
