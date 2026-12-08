using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Applies in-place binary patches to a module (roadmap Stage D1) — the LES equivalent of WPinternals'
/// PatchEngine. The find/replace/verify <em>mechanism</em> is general-purpose and fully unit-tested.
/// It does not contain any unlock patch definitions; those are model/firmware-specific unlock resources
/// supplied and validated separately (see <c>BootloaderUnlockEngine</c>). Pure byte work, no I/O.
/// </summary>
public static class PatchEngine
{
    /// <summary>Finds the first occurrence of a byte pattern in <paramref name="module"/>, or -1.</summary>
    public static int IndexOf(byte[] module, byte[] pattern, int start = 0)
    {
        if (module is null || pattern is null || pattern.Length == 0 || module.Length < pattern.Length) return -1;
        int last = module.Length - pattern.Length;
        for (int i = Math.Max(0, start); i <= last; i++)
        {
            int j = 0;
            while (j < pattern.Length && module[i + j] == pattern[j]) j++;
            if (j == pattern.Length) return i;
        }
        return -1;
    }

    /// <summary>
    /// Applies a patch to a copy of <paramref name="module"/>. Fails cleanly (no mutation) if the
    /// definition is malformed, the pattern is absent, or it is not at the expected offset.
    /// </summary>
    public static PatchResult Apply(byte[] module, PatchDefinition def)
    {
        if (module is null) return new PatchResult { Message = "No module." };
        if (def is null || !def.IsWellFormed)
            return new PatchResult { Message = "Patch definition is malformed (Find/Replace must be equal, non-zero length)." };

        int at = IndexOf(module, def.Find);
        if (at < 0) return new PatchResult { Message = $"Pattern for \"{def.Name}\" not found in the module." };
        if (def.ExpectedOffset is int exp && exp != at)
            return new PatchResult { Message = $"Pattern for \"{def.Name}\" found at {at}, not the expected {exp} — refusing to patch.", Offset = at };

        var patched = (byte[])module.Clone();
        Array.Copy(def.Replace, 0, patched, at, def.Replace.Length);
        return new PatchResult { Ok = true, Offset = at, Patched = patched, Message = $"Patched \"{def.Name}\" at offset {at}." };
    }

    /// <summary>True when <paramref name="module"/> already contains the patch's Replace bytes.</summary>
    public static bool IsApplied(byte[] module, PatchDefinition def)
        => def is not null && def.IsWellFormed && IndexOf(module, def.Replace) >= 0;
}
