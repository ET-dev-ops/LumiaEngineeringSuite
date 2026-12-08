using System.IO;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Enables / disables root access on a phone whose bootloader is already unlocked, by applying
/// WPinternals' named patch sets to the mounted MainOS (and, on older bootloaders, EFIESP) volumes with
/// <see cref="LumiaPatchEngine"/>. The order and the Spec-A/Spec-B differences are reimplemented from the
/// documented behaviour of WPinternals' <c>LumiaUnlockRootViewModel</c> (no code copied); the actual byte
/// patches come from the user-supplied patch database (see <c>docs/features/LUMIA_UNLOCK.md</c>).
///
/// <para>This does <b>not</b> unlock the bootloader — it needs an already-unlocked phone in mass-storage
/// mode (no exploit). Every write is hash-verified by the patch engine; if any step fails mid-way the
/// files already changed in that step are rolled back. Not hardware-tested.</para>
/// </summary>
public static class RootAccessPatcher
{
    public const string RootAccessMainOs = "RootAccess-MainOS";
    public const string SecureBootHackMainOs = "SecureBootHack-MainOS";
    public const string SecureBootHackV1Efiesp = "SecureBootHack-V1-EFIESP";

    /// <summary>WPinternals' "HasV11Patches": the GPT already has the V1.1 bootloader split (BACKUP_BS_NV present).</summary>
    public static bool HasV11Patches(GptLayout gpt) =>
        gpt.Partitions.Any(p => string.Equals(p.Name, "BACKUP_BS_NV", StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ enable / disable

    /// <summary>
    /// Enables root. Spec B (<paramref name="hasNewBootloader"/> true): patches MainOS only
    /// (RootAccess-MainOS then SecureBootHack-MainOS). Older bootloaders also patch EFIESP first.
    /// </summary>
    public static RootPatchResult Enable(PatchDefinitionSet defs, IPatchFileStore mainOs,
        IPatchFileStore? efiesp, bool hasNewBootloader, bool hasV11)
    {
        var r = new RootPatchResult();

        if (!hasNewBootloader && !hasV11)
        {
            if (efiesp is null) { Fail(r, "This phone needs its EFIESP patched, but no EFIESP volume was provided."); return r; }
            if (!RunDefinition(SecureBootHackV1Efiesp, defs, efiesp, apply: true, r)) return r;
        }

        if (!RunDefinition(RootAccessMainOs, defs, mainOs, apply: true, r)) return r;
        // Matches WPinternals: if the second MainOS patch fails, the first is NOT rolled back.
        RunDefinition(SecureBootHackMainOs, defs, mainOs, apply: true, r);

        Finish(r, "Root access enabled.");
        return r;
    }

    /// <summary>
    /// Disables root. Spec B restores RootAccess-MainOS only (SecureBootHack-MainOS is left in place, as
    /// WPinternals does); older bootloaders also restore EFIESP and SecureBootHack-MainOS.
    /// </summary>
    public static RootPatchResult Disable(PatchDefinitionSet defs, IPatchFileStore mainOs,
        IPatchFileStore? efiesp, bool hasNewBootloader, bool hasV11)
    {
        var r = new RootPatchResult();

        if (!hasNewBootloader && !hasV11 && efiesp is not null)
            RunDefinition(SecureBootHackV1Efiesp, defs, efiesp, apply: false, r);

        RunDefinition(RootAccessMainOs, defs, mainOs, apply: false, r);
        if (!hasNewBootloader)
            RunDefinition(SecureBootHackMainOs, defs, mainOs, apply: false, r);

        Finish(r, "Root access disabled.");
        return r;
    }

    // ------------------------------------------------------------------ one named definition

    /// <summary>
    /// Applies or restores one named patch definition against a store. Snapshots each file first and rolls
    /// the whole definition back if any file fails. Returns false (and records the problem) on failure.
    /// </summary>
    public static bool RunDefinition(string name, PatchDefinitionSet defs, IPatchFileStore store, bool apply, RootPatchResult r)
    {
        var def = defs.ByName(name);
        if (def is null)
        {
            Fail(r, $"The patch database has no \"{name}\" definition (wrong or incomplete database).");
            return false;
        }

        var ver = LumiaPatchEngine.SelectVersion(def, p => store.Exists(p) ? store.Read(p) : null);
        if (ver is null)
        {
            Fail(r, $"No \"{name}\" variant matches this phone's files — its OS build isn't in the database. Nothing was changed.");
            return false;
        }

        var snapshot = new List<(string Path, byte[] Bytes)>();
        try
        {
            foreach (var f in ver.Files)
            {
                var bytes = store.Read(f.Path) ?? throw new InvalidOperationException($"\"{f.Path}\" disappeared.");
                var next = apply ? LumiaPatchEngine.ApplyFile(f, bytes) : LumiaPatchEngine.RestoreFile(f, bytes);
                if (next is null) continue; // already in the target state
                snapshot.Add((f.Path, bytes));
                store.Write(f.Path, next);
                r.FilesChanged.Add(f.Path);
            }
            r.Steps.Add($"{(apply ? "Applied" : "Restored")} {name} ({ver.Description}): {snapshot.Count} file(s) changed.");
            return true;
        }
        catch (Exception ex)
        {
            // Roll back this definition's writes.
            foreach (var (path, bytes) in snapshot)
            {
                try { store.Write(path, bytes); r.FilesChanged.Remove(path); } catch { r.Problems.Add($"Rollback of \"{path}\" failed — the phone may be in a mixed state."); }
            }
            Fail(r, $"{name} failed: {ex.Message} Rolled back {snapshot.Count} file(s).");
            return false;
        }
    }

    // ------------------------------------------------------------------ helpers

    private static void Fail(RootPatchResult r, string message)
    {
        r.Ok = false;
        r.Problems.Add(message);
        if (string.IsNullOrEmpty(r.Message)) r.Message = message;
    }

    private static void Finish(RootPatchResult r, string okMessage)
    {
        if (r.Problems.Count > 0) { r.Ok = false; return; }
        r.Ok = true;
        r.NothingToDo = r.FilesChanged.Count == 0;
        r.Message = r.NothingToDo ? "Already in the requested state — nothing to change." : okMessage;
    }
}

/// <summary>An <see cref="IPatchFileStore"/> backed by a mounted volume / folder. Writes require the file to exist.</summary>
public sealed class DirectoryPatchStore : IPatchFileStore
{
    private readonly string _root;
    public DirectoryPatchStore(string root) => _root = root;

    private string Full(string rel) => Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar));

    public bool Exists(string relativePath) => File.Exists(Full(relativePath));
    public byte[]? Read(string relativePath) => File.Exists(Full(relativePath)) ? File.ReadAllBytes(Full(relativePath)) : null;

    public void Write(string relativePath, byte[] bytes)
    {
        var full = Full(relativePath);
        if (!File.Exists(full)) throw new FileNotFoundException($"{relativePath} does not exist under the patch root.");
        File.WriteAllBytes(full, bytes);
    }
}
