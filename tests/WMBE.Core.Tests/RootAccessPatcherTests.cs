using System;
using System.Collections.Generic;
using System.Linq;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>
/// Native Enable/Disable root (works on an already-unlocked phone, no exploit — see
/// docs/features/LUMIA_UNLOCK.md). Exercises the patch orchestration against an in-memory volume: the
/// Spec-B order (MainOS only), the asymmetric disable, refusal on an unknown OS build, and rollback.
/// </summary>
public class RootAccessPatcherTests
{
    private sealed class MemStore : IPatchFileStore
    {
        public readonly Dictionary<string, byte[]> Files = new(StringComparer.OrdinalIgnoreCase);
        public bool Exists(string p) => Files.ContainsKey(p);
        public byte[]? Read(string p) => Files.TryGetValue(p, out var b) ? (byte[])b.Clone() : null;
        public void Write(string p, byte[] b) { if (!Files.ContainsKey(p)) throw new InvalidOperationException("no file"); Files[p] = (byte[])b.Clone(); }
    }

    // A one-file definition: original -> patched by writing patchByte at addr.
    private static LumiaPatchDefinition Def(string name, string path, byte[] original, int addr, byte patchByte, out byte[] patched)
    {
        patched = (byte[])original.Clone();
        patched[addr] = patchByte;
        var def = new LumiaPatchDefinition { Name = name };
        var ver = new PatchTargetVersion { Description = "build.1" };
        var file = new PatchTargetFile { Path = path, HashOriginal = LumiaPatchEngine.Sha1(original), HashPatched = LumiaPatchEngine.Sha1(patched) };
        file.Patches.Add(new LumiaPatchOp { Address = addr, OriginalBytes = new[] { original[addr] }, PatchedBytes = new[] { patchByte } });
        ver.Files.Add(file);
        def.Versions.Add(ver);
        return def;
    }

    private static (PatchDefinitionSet defs, MemStore os, byte[] raPatched, byte[] sbPatched) Setup()
    {
        var set = new PatchDefinitionSet();
        var ra = Def(RootAccessPatcher.RootAccessMainOs, @"Windows\System32\NTOSKRNL.EXE", new byte[] { 0, 1, 2, 3 }, 2, 0x77, out var raP);
        var sb = Def(RootAccessPatcher.SecureBootHackMainOs, @"Windows\System32\other.dll", new byte[] { 10, 11 }, 0, 0x99, out var sbP);
        set.Definitions.Add(ra);
        set.Definitions.Add(sb);
        var os = new MemStore();
        os.Files[@"Windows\System32\NTOSKRNL.EXE"] = new byte[] { 0, 1, 2, 3 };
        os.Files[@"Windows\System32\other.dll"] = new byte[] { 10, 11 };
        return (set, os, raP, sbP);
    }

    [Fact]
    public void Enable_specB_patches_mainos_both()
    {
        var (defs, os, raP, sbP) = Setup();
        var r = RootAccessPatcher.Enable(defs, os, efiesp: null, hasNewBootloader: true, hasV11: true);

        Assert.True(r.Ok);
        Assert.Equal(2, r.FilesChanged.Count);
        Assert.Equal(raP, os.Files[@"Windows\System32\NTOSKRNL.EXE"]);
        Assert.Equal(sbP, os.Files[@"Windows\System32\other.dll"]);
    }

    [Fact]
    public void Disable_specB_restores_rootaccess_but_leaves_securebootfix()
    {
        var (defs, os, raP, sbP) = Setup();
        RootAccessPatcher.Enable(defs, os, null, true, true);

        var r = RootAccessPatcher.Disable(defs, os, null, hasNewBootloader: true, hasV11: true);
        Assert.True(r.Ok);
        // RootAccess-MainOS reverted...
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, os.Files[@"Windows\System32\NTOSKRNL.EXE"]);
        // ...SecureBootHack-MainOS left in place on Spec B.
        Assert.Equal(sbP, os.Files[@"Windows\System32\other.dll"]);
    }

    [Fact]
    public void Enable_is_idempotent_when_already_patched()
    {
        var (defs, os, _, _) = Setup();
        RootAccessPatcher.Enable(defs, os, null, true, true);
        var again = RootAccessPatcher.Enable(defs, os, null, true, true);
        Assert.True(again.Ok);
        Assert.True(again.NothingToDo);
        Assert.Empty(again.FilesChanged);
    }

    [Fact]
    public void Unknown_os_build_is_refused_and_changes_nothing()
    {
        var (defs, os, _, _) = Setup();
        os.Files[@"Windows\System32\NTOSKRNL.EXE"] = new byte[] { 42, 42, 42, 42 }; // not a known hash
        var before = (byte[])os.Files[@"Windows\System32\NTOSKRNL.EXE"].Clone();

        var r = RootAccessPatcher.Enable(defs, os, null, true, true);
        Assert.False(r.Ok);
        Assert.Contains(r.Problems, p => p.Contains("isn't in the database") || p.Contains("No \"RootAccess-MainOS\""));
        Assert.Equal(before, os.Files[@"Windows\System32\NTOSKRNL.EXE"]);
    }

    [Fact]
    public void Missing_second_definition_fails_but_keeps_first_applied()
    {
        // WPinternals behaviour: if SecureBootHack-MainOS fails, RootAccess-MainOS is NOT rolled back.
        var (defs, os, raP, _) = Setup();
        defs.Definitions.RemoveAll(d => d.Name == RootAccessPatcher.SecureBootHackMainOs);

        var r = RootAccessPatcher.Enable(defs, os, null, true, true);
        Assert.False(r.Ok);
        Assert.Equal(raP, os.Files[@"Windows\System32\NTOSKRNL.EXE"]); // first patch stuck
        Assert.Contains(r.Problems, p => p.Contains("SecureBootHack-MainOS"));
    }

    [Fact]
    public void Rollback_restores_files_when_a_later_file_in_the_same_definition_fails()
    {
        // Two-file definition where the second file's patch is out of range -> the first must be rolled back.
        var def = new LumiaPatchDefinition { Name = RootAccessPatcher.RootAccessMainOs };
        var ver = new PatchTargetVersion { Description = "build.1" };
        var good = new PatchTargetFile { Path = "a", HashOriginal = LumiaPatchEngine.Sha1(new byte[] { 1, 2 }) };
        good.Patches.Add(new LumiaPatchOp { Address = 0, OriginalBytes = new byte[] { 1 }, PatchedBytes = new byte[] { 9 } });
        var bad = new PatchTargetFile { Path = "b", HashOriginal = LumiaPatchEngine.Sha1(new byte[] { 3 }) };
        bad.Patches.Add(new LumiaPatchOp { Address = 100, OriginalBytes = new byte[] { 3 }, PatchedBytes = new byte[] { 7 } }); // out of range
        ver.Files.Add(good); ver.Files.Add(bad);
        def.Versions.Add(ver);
        var defs = new PatchDefinitionSet(); defs.Definitions.Add(def);

        var os = new MemStore();
        os.Files["a"] = new byte[] { 1, 2 };
        os.Files["b"] = new byte[] { 3 };

        var r = new RootPatchResult();
        var ok = RootAccessPatcher.RunDefinition(RootAccessPatcher.RootAccessMainOs, defs, os, apply: true, r);
        Assert.False(ok);
        Assert.Equal(new byte[] { 1, 2 }, os.Files["a"]); // rolled back
        Assert.Equal(new byte[] { 3 }, os.Files["b"]);
        Assert.Empty(r.FilesChanged);
    }

    [Fact]
    public void HasV11Patches_detects_backup_bs_nv()
    {
        var gpt = new GptLayout { IsValid = true };
        gpt.Partitions.Add(new GptPartition { Name = "UEFI_BS_NV" });
        Assert.False(RootAccessPatcher.HasV11Patches(gpt));
        gpt.Partitions.Add(new GptPartition { Name = "BACKUP_BS_NV" });
        Assert.True(RootAccessPatcher.HasV11Patches(gpt));
    }
}
