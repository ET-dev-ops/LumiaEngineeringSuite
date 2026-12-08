namespace Wmbe.Core.Models;

/// <summary>
/// A parsed WPinternals-style patch database (the format of its <c>PatchDefinitions.xml</c>, reimplemented
/// from the documented structure — no file content is copied). This is the file/SHA-1-keyed database used
/// by <see cref="Engines.LumiaPatchEngine"/>, distinct from the low-level byte-pattern <see cref="PatchDefinition"/>.
/// LES does not ship a patch database; it reads one the user points at (e.g. extracted from their own
/// WPinternals install) at runtime. See <c>docs/features/LUMIA_UNLOCK.md</c>.
/// </summary>
public sealed class PatchDefinitionSet
{
    public List<LumiaPatchDefinition> Definitions { get; } = new();
    public LumiaPatchDefinition? ByName(string name) =>
        Definitions.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A named patch (e.g. "RootAccess-MainOS"), with one variant per supported OS build.</summary>
public sealed class LumiaPatchDefinition
{
    public string Name { get; init; } = "";
    public List<PatchTargetVersion> Versions { get; } = new();
}

/// <summary>The patch for one OS build: the exact files it expects, matched by whole-file SHA-1.</summary>
public sealed class PatchTargetVersion
{
    /// <summary>The OS build string this variant is for, e.g. "10.0.15063.297".</summary>
    public string Description { get; init; } = "";
    public List<PatchTargetFile> Files { get; } = new();
}

/// <summary>One file to patch, keyed by its SHA-1 before and after patching.</summary>
public sealed class PatchTargetFile
{
    /// <summary>Path relative to the patch root (EFIESP or MainOS mount), e.g. "Windows\\System32\\NTOSKRNL.EXE".</summary>
    public string Path { get; init; } = "";
    /// <summary>SHA-1 (hex) of the unpatched file.</summary>
    public string HashOriginal { get; init; } = "";
    /// <summary>SHA-1 (hex) of the patched file.</summary>
    public string HashPatched { get; init; } = "";
    public List<LumiaPatchOp> Patches { get; } = new();
    /// <summary>Earlier patched forms; if a file matches one, its bytes are reverted first, then re-patched.</summary>
    public List<ObsoletePatch> Obsolete { get; } = new();
}

/// <summary>A single byte replacement at a file offset.</summary>
public sealed class LumiaPatchOp
{
    public long Address { get; init; }
    public byte[] OriginalBytes { get; init; } = Array.Empty<byte>();
    public byte[] PatchedBytes { get; init; } = Array.Empty<byte>();
}

/// <summary>A superseded patched form of a file (its hash and the ops to undo it).</summary>
public sealed class ObsoletePatch
{
    public string HashPatched { get; init; } = "";
    public List<LumiaPatchOp> Patches { get; } = new();
}

/// <summary>How a file currently matches a target definition.</summary>
public enum PatchFileMatch
{
    /// <summary>No known hash matched — the file is an unexpected version; do not touch it.</summary>
    NoMatch,
    /// <summary>Matches HashOriginal — ready to patch.</summary>
    Original,
    /// <summary>Already matches HashPatched — patched.</summary>
    Patched,
    /// <summary>Matches an obsolete patched form — revert it first.</summary>
    Obsolete
}

/// <summary>The result of applying or restoring a whole patch definition across its files.</summary>
public sealed class LumiaPatchResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    /// <summary>The OS-build variant that matched, if any.</summary>
    public string? MatchedVersion { get; set; }
    public List<string> FilesChanged { get; } = new();
    public List<string> Problems { get; } = new();
}
