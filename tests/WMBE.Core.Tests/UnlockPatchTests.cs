using System;
using System.Linq;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>
/// The reimplemented WPinternals-style patch engine (Layer 1 of the native unlock — see
/// docs/features/LUMIA_UNLOCK.md). Pure byte-buffer logic: hash-keyed matching, apply/restore, obsolete
/// handling, and refusing an unrecognised file. No device I/O.
/// </summary>
public class UnlockPatchTests
{
    private static PatchTargetFile File(byte[] original, byte[] patched, LumiaPatchOp op)
    {
        var f = new PatchTargetFile
        {
            Path = @"Windows\System32\thing.dll",
            HashOriginal = LumiaPatchEngine.Sha1(original),
            HashPatched = LumiaPatchEngine.Sha1(patched)
        };
        f.Patches.Add(op);
        return f;
    }

    [Fact]
    public void Applies_patch_and_matches_patched_hash()
    {
        var original = new byte[] { 0, 1, 2, 3, 4, 5 };
        var patched = new byte[] { 0, 1, 0xAA, 0xBB, 4, 5 };
        var op = new LumiaPatchOp { Address = 2, OriginalBytes = new byte[] { 2, 3 }, PatchedBytes = new byte[] { 0xAA, 0xBB } };
        var f = File(original, patched, op);

        var got = LumiaPatchEngine.ApplyFile(f, original);
        Assert.NotNull(got);
        Assert.Equal(patched, got);
    }

    [Fact]
    public void Already_patched_file_is_left_unchanged()
    {
        var original = new byte[] { 0, 1, 2, 3 };
        var patched = new byte[] { 0, 1, 0x77, 3 };
        var op = new LumiaPatchOp { Address = 2, OriginalBytes = new byte[] { 2 }, PatchedBytes = new byte[] { 0x77 } };
        var f = File(original, patched, op);

        Assert.Null(LumiaPatchEngine.ApplyFile(f, patched));
        Assert.Equal(PatchFileMatch.Patched, LumiaPatchEngine.Classify(f, patched));
    }

    [Fact]
    public void Restore_reverts_to_original()
    {
        var original = new byte[] { 9, 8, 7, 6 };
        var patched = new byte[] { 9, 8, 0x55, 6 };
        var op = new LumiaPatchOp { Address = 2, OriginalBytes = new byte[] { 7 }, PatchedBytes = new byte[] { 0x55 } };
        var f = File(original, patched, op);

        var restored = LumiaPatchEngine.RestoreFile(f, patched);
        Assert.Equal(original, restored);
        Assert.Null(LumiaPatchEngine.RestoreFile(f, original)); // already original
    }

    [Fact]
    public void Unrecognised_file_is_refused_not_corrupted()
    {
        var original = new byte[] { 0, 1, 2, 3 };
        var patched = new byte[] { 0, 1, 0x77, 3 };
        var op = new LumiaPatchOp { Address = 2, OriginalBytes = new byte[] { 2 }, PatchedBytes = new byte[] { 0x77 } };
        var f = File(original, patched, op);

        var alien = new byte[] { 42, 42, 42, 42 };
        Assert.Equal(PatchFileMatch.NoMatch, LumiaPatchEngine.Classify(f, alien));
        Assert.Throws<InvalidOperationException>(() => LumiaPatchEngine.ApplyFile(f, alien));
    }

    [Fact]
    public void Obsolete_form_is_reverted_then_repatched()
    {
        var original = new byte[] { 0, 1, 2, 3 };
        var obsolete = new byte[] { 0, 0x99, 2, 3 };   // an earlier patched form (byte 1 changed)
        var patched = new byte[] { 0, 1, 2, 0x77 };    // the current patched form (byte 3 changed)

        var current = new LumiaPatchOp { Address = 3, OriginalBytes = new byte[] { 3 }, PatchedBytes = new byte[] { 0x77 } };
        var f = File(original, patched, current);
        var obPatch = new ObsoletePatch { HashPatched = LumiaPatchEngine.Sha1(obsolete) };
        obPatch.Patches.Add(new LumiaPatchOp { Address = 1, OriginalBytes = new byte[] { 1 }, PatchedBytes = new byte[] { 0x99 } });
        f.Obsolete.Add(obPatch);

        Assert.Equal(PatchFileMatch.Obsolete, LumiaPatchEngine.Classify(f, obsolete));
        var got = LumiaPatchEngine.ApplyFile(f, obsolete);
        Assert.Equal(patched, got);
    }

    [Fact]
    public void Patch_out_of_range_throws()
    {
        var original = new byte[] { 0, 1 };
        var op = new LumiaPatchOp { Address = 10, OriginalBytes = new byte[] { 0 }, PatchedBytes = new byte[] { 1 } };
        var f = new PatchTargetFile { Path = "x", HashOriginal = LumiaPatchEngine.Sha1(original) };
        f.Patches.Add(op);
        Assert.Throws<InvalidOperationException>(() => LumiaPatchEngine.ApplyFile(f, original));
    }

    [Fact]
    public void Parses_xml_with_element_fields()
    {
        var xml = @"<PatchDefinitions>
  <LumiaPatchDefinition Name='RootAccess-MainOS'>
    <TargetVersion Description='10.0.15063.297'>
      <TargetFile>
        <Path>Windows\System32\NTOSKRNL.EXE</Path>
        <HashOriginal>AABBCC</HashOriginal>
        <HashPatched>DDEEFF</HashPatched>
        <Patch><Address>0x1000</Address><OriginalBytes>00BF</OriginalBytes><PatchedBytes>0020</PatchedBytes></Patch>
      </TargetFile>
    </TargetVersion>
  </LumiaPatchDefinition>
</PatchDefinitions>";
        var set = LumiaPatchEngine.Parse(xml);
        var def = set.ByName("RootAccess-MainOS");
        Assert.NotNull(def);
        var ver = def!.Versions.Single();
        Assert.Equal("10.0.15063.297", ver.Description);
        var file = ver.Files.Single();
        Assert.Equal(@"Windows\System32\NTOSKRNL.EXE", file.Path);
        var op = file.Patches.Single();
        Assert.Equal(0x1000, op.Address);
        Assert.Equal(new byte[] { 0x00, 0xBF }, op.OriginalBytes);
        Assert.Equal(new byte[] { 0x00, 0x20 }, op.PatchedBytes);
    }

    [Fact]
    public void SelectVersion_picks_the_build_whose_files_match()
    {
        var def = new LumiaPatchDefinition { Name = "D" };
        var v1 = new PatchTargetVersion { Description = "build.1" };
        v1.Files.Add(new PatchTargetFile { Path = "a", HashOriginal = LumiaPatchEngine.Sha1(new byte[] { 1 }) });
        var v2 = new PatchTargetVersion { Description = "build.2" };
        v2.Files.Add(new PatchTargetFile { Path = "a", HashOriginal = LumiaPatchEngine.Sha1(new byte[] { 2 }) });
        def.Versions.Add(v1);
        def.Versions.Add(v2);

        var chosen = LumiaPatchEngine.SelectVersion(def, _ => new byte[] { 2 });
        Assert.Equal("build.2", chosen!.Description);

        Assert.Null(LumiaPatchEngine.SelectVersion(def, _ => new byte[] { 99 }));
    }
}
