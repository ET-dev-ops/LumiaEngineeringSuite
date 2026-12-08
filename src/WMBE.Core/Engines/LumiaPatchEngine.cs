using System.Security.Cryptography;
using System.Xml.Linq;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Applies / restores WPinternals-style byte patches to boot files (EFIESP, MainOS). The algorithm is
/// reimplemented from the documented behaviour of WPinternals' <c>PatchEngine</c> — no source or patch
/// data is copied; the patch <em>database</em> is supplied by the user at runtime (see
/// <see cref="PatchDefinitionSet"/> and <c>docs/features/LUMIA_UNLOCK.md</c>).
///
/// <para>Matching is by whole-file SHA-1, so patches apply only to the exact OS build they were written
/// for — a wrong build is left untouched rather than corrupted. All methods here are pure (byte buffers
/// in, byte buffers out); the caller does the file / partition I/O behind its own safety checks.</para>
/// </summary>
public static class LumiaPatchEngine
{
    // ------------------------------------------------------------------ parsing

    /// <summary>Parses the patch-database XML (the PatchDefinitions.xml structure). Throws on malformed XML.</summary>
    public static PatchDefinitionSet Parse(string xml)
    {
        var set = new PatchDefinitionSet();
        var root = XDocument.Parse(xml).Root;
        if (root is null) return set;

        foreach (var defEl in root.Elements("LumiaPatchDefinition"))
        {
            var def = new LumiaPatchDefinition { Name = (string?)defEl.Attribute("Name") ?? "" };
            foreach (var verEl in defEl.Elements("TargetVersion"))
            {
                var ver = new PatchTargetVersion { Description = (string?)verEl.Attribute("Description") ?? "" };
                foreach (var fileEl in verEl.Elements("TargetFile"))
                {
                    var file = new PatchTargetFile
                    {
                        Path = (string?)fileEl.Element("Path") ?? "",
                        HashOriginal = NormHash((string?)fileEl.Element("HashOriginal")),
                        HashPatched = NormHash((string?)fileEl.Element("HashPatched"))
                    };
                    foreach (var pEl in fileEl.Elements("Patch")) file.Patches.Add(ReadOp(pEl));
                    foreach (var oEl in fileEl.Elements("Obsolete"))
                    {
                        var ob = new ObsoletePatch { HashPatched = NormHash((string?)oEl.Element("HashPatched") ?? (string?)oEl.Attribute("HashPatched")) };
                        foreach (var pEl in oEl.Elements("Patch")) ob.Patches.Add(ReadOp(pEl));
                        file.Obsolete.Add(ob);
                    }
                    ver.Files.Add(file);
                }
                def.Versions.Add(ver);
            }
            set.Definitions.Add(def);
        }
        return set;
    }

    private static LumiaPatchOp ReadOp(XElement pEl) => new()
    {
        Address = ParseAddress((string?)pEl.Element("Address") ?? (string?)pEl.Attribute("Address")),
        OriginalBytes = HexToBytes((string?)pEl.Element("OriginalBytes") ?? (string?)pEl.Attribute("OriginalBytes")),
        PatchedBytes = HexToBytes((string?)pEl.Element("PatchedBytes") ?? (string?)pEl.Attribute("PatchedBytes"))
    };

    // ------------------------------------------------------------------ matching

    public static string Sha1(byte[] data)
    {
        using var sha = SHA1.Create();
        return Convert.ToHexString(sha.ComputeHash(data));
    }

    /// <summary>How <paramref name="fileBytes"/> relates to <paramref name="target"/> (which hash it matches).</summary>
    public static PatchFileMatch Classify(PatchTargetFile target, byte[] fileBytes)
    {
        var h = Sha1(fileBytes);
        if (h.Equals(target.HashOriginal, StringComparison.OrdinalIgnoreCase)) return PatchFileMatch.Original;
        if (h.Equals(target.HashPatched, StringComparison.OrdinalIgnoreCase)) return PatchFileMatch.Patched;
        if (target.Obsolete.Any(o => h.Equals(o.HashPatched, StringComparison.OrdinalIgnoreCase))) return PatchFileMatch.Obsolete;
        return PatchFileMatch.NoMatch;
    }

    /// <summary>
    /// The first OS-build variant all of whose files are recognised (original, already-patched or an
    /// obsolete form). Returns null when no variant matches this phone's files.
    /// </summary>
    public static PatchTargetVersion? SelectVersion(LumiaPatchDefinition def, Func<string, byte[]?> readFile)
    {
        foreach (var ver in def.Versions)
        {
            bool all = true;
            foreach (var f in ver.Files)
            {
                var bytes = readFile(f.Path);
                if (bytes is null || Classify(f, bytes) == PatchFileMatch.NoMatch) { all = false; break; }
            }
            if (all) return ver;
        }
        return null;
    }

    // ------------------------------------------------------------------ apply / restore (pure, per file)

    /// <summary>
    /// Returns the patched bytes for one file, or null if it is already patched (no change) — applying the
    /// obsolete revert first when needed. Throws if the file matches no known hash (caller must not write).
    /// </summary>
    public static byte[]? ApplyFile(PatchTargetFile target, byte[] fileBytes)
    {
        switch (Classify(target, fileBytes))
        {
            case PatchFileMatch.Patched:
                return null; // already patched
            case PatchFileMatch.NoMatch:
                throw new InvalidOperationException($"\"{target.Path}\" is not a recognised version (SHA-1 {Sha1(fileBytes)}); refusing to patch.");
            case PatchFileMatch.Obsolete:
                var ob = target.Obsolete.First(o => Sha1(fileBytes).Equals(o.HashPatched, StringComparison.OrdinalIgnoreCase));
                fileBytes = (byte[])fileBytes.Clone();
                foreach (var op in ob.Patches) Write(fileBytes, op.Address, op.OriginalBytes); // revert to original first
                break;
            default:
                fileBytes = (byte[])fileBytes.Clone();
                break;
        }

        foreach (var op in target.Patches) Write(fileBytes, op.Address, op.PatchedBytes);

        var got = Sha1(fileBytes);
        if (!string.IsNullOrEmpty(target.HashPatched) && !got.Equals(target.HashPatched, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Patched \"{target.Path}\" hashed {got}, expected {target.HashPatched}. Not writing.");
        return fileBytes;
    }

    /// <summary>Returns the restored (original) bytes for one file, or null if it is already original / unknown.</summary>
    public static byte[]? RestoreFile(PatchTargetFile target, byte[] fileBytes)
    {
        var match = Classify(target, fileBytes);
        if (match is PatchFileMatch.Original or PatchFileMatch.NoMatch) return null;

        fileBytes = (byte[])fileBytes.Clone();
        if (match == PatchFileMatch.Obsolete)
        {
            var ob = target.Obsolete.First(o => Sha1(fileBytes).Equals(o.HashPatched, StringComparison.OrdinalIgnoreCase));
            foreach (var op in ob.Patches) Write(fileBytes, op.Address, op.OriginalBytes);
        }
        else // Patched
        {
            foreach (var op in target.Patches) Write(fileBytes, op.Address, op.OriginalBytes);
        }

        if (!string.IsNullOrEmpty(target.HashOriginal) && !Sha1(fileBytes).Equals(target.HashOriginal, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Restored \"{target.Path}\" didn't match the original hash. Not writing.");
        return fileBytes;
    }

    // ------------------------------------------------------------------ helpers

    private static void Write(byte[] buffer, long address, byte[] bytes)
    {
        if (address < 0 || address + bytes.Length > buffer.Length)
            throw new InvalidOperationException($"Patch offset 0x{address:X} + {bytes.Length} is outside the file ({buffer.Length} bytes).");
        Array.Copy(bytes, 0, buffer, address, bytes.Length);
    }

    private static string NormHash(string? h) => (h ?? "").Trim().Replace("-", "").Replace(" ", "");

    private static long ParseAddress(string? s)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0) return 0;
        return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt64(s.Substring(2), 16)
            : long.Parse(s);
    }

    private static byte[] HexToBytes(string? s)
    {
        s = (s ?? "").Trim().Replace(" ", "").Replace("-", "");
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        if (s.Length == 0) return Array.Empty<byte>();
        return Convert.FromHexString(s);
    }
}
