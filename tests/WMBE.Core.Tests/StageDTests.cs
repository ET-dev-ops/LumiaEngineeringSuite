using System;
using System.IO;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class StageDTests
{
    // ---------- D1: PatchEngine ----------

    [Fact]
    public void Patch_apply_replaces_pattern_and_leaves_original_untouched()
    {
        var module = new byte[] { 1, 2, 3, 4, 5, 6 };
        var def = new PatchDefinition { Name = "t", Find = new byte[] { 3, 4 }, Replace = new byte[] { 0xAA, 0xBB } };
        var r = PatchEngine.Apply(module, def);

        Assert.True(r.Ok);
        Assert.Equal(2, r.Offset);
        Assert.Equal(new byte[] { 1, 2, 0xAA, 0xBB, 5, 6 }, r.Patched);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, module); // original unchanged
        Assert.True(PatchEngine.IsApplied(r.Patched!, def));
    }

    [Fact]
    public void Patch_apply_fails_when_pattern_absent()
        => Assert.False(PatchEngine.Apply(new byte[] { 1, 2, 3 }, new PatchDefinition { Find = new byte[] { 9, 9 }, Replace = new byte[] { 0, 0 } }).Ok);

    [Fact]
    public void Patch_apply_respects_expected_offset()
    {
        var module = new byte[] { 1, 2, 3, 4 };
        var def = new PatchDefinition { Find = new byte[] { 2, 3 }, Replace = new byte[] { 7, 7 }, ExpectedOffset = 0 };
        Assert.False(PatchEngine.Apply(module, def).Ok); // found at 1, not 0
    }

    [Fact]
    public void Patch_malformed_definition_is_rejected()
        => Assert.False(PatchEngine.Apply(new byte[] { 1 }, new PatchDefinition { Find = new byte[] { 1 }, Replace = new byte[] { 1, 2 } }).Ok);

    // ---------- D2: GptUnlockEditor ----------

    private static GptLayout LayoutWithEfiesp()
    {
        var l = new GptLayout
        {
            IsValid = true, SectorSize = 512, Revision = 0x0001_0000,
            FirstUsableLba = 34, LastUsableLba = 2000, PartitionEntryLba = 2,
            DeclaredEntryCount = 128, EntrySize = 128, DiskGuid = Guid.NewGuid()
        };
        l.Partitions.Add(new GptPartition { EntryIndex = 0, Number = 1, TypeGuid = GptTypes.Esp, UniqueGuid = Guid.NewGuid(), FirstLba = 34, LastLba = 233, Name = "EFIESP" });
        l.Partitions.Add(new GptPartition { EntryIndex = 1, Number = 2, TypeGuid = GptTypes.BasicData, UniqueGuid = Guid.NewGuid(), FirstLba = 234, LastLba = 1999, Name = "MainOS" });
        return l;
    }

    [Fact]
    public void InsertHack_backs_up_boot_partition_and_stays_a_valid_gpt()
    {
        var edit = GptUnlockEditor.InsertHack(LayoutWithEfiesp(), "EFIESP");
        Assert.True(edit.Ok);
        Assert.NotNull(edit.Layout);
        Assert.NotNull(GptUnlockEditor.Find(edit.Layout!, "BACKUP_EFIESP"));

        // The edited table must still serialise to a valid GPT.
        var image = new byte[34 * 512];
        using (var ms = new MemoryStream(image)) GptWriter.WritePrimary(ms, edit.Layout!);
        using var read = new MemoryStream(image);
        var parsed = GptReader.Read(read, 512);
        Assert.True(parsed.IsValid);
        Assert.True(parsed.EntriesCrcValid);
        Assert.NotNull(parsed.Partitions.Find(p => p.Name == "BACKUP_EFIESP"));
    }

    [Fact]
    public void RemoveHack_reverses_insert()
    {
        var inserted = GptUnlockEditor.InsertHack(LayoutWithEfiesp(), "EFIESP");
        var removed = GptUnlockEditor.RemoveHack(inserted.Layout!, "EFIESP");
        Assert.True(removed.Ok);
        Assert.Null(GptUnlockEditor.Find(removed.Layout!, "BACKUP_EFIESP"));
        Assert.NotNull(GptUnlockEditor.Find(removed.Layout!, "EFIESP"));
    }

    [Fact]
    public void InsertHack_fails_when_boot_partition_absent()
        => Assert.False(GptUnlockEditor.InsertHack(LayoutWithEfiesp(), "NOPE").Ok);

    // ---------- D3: unlock requirements ----------

    [Fact]
    public void Unlock_blocks_when_resources_and_model_missing()
    {
        var report = BootloaderUnlockEngine.AssessRequirements(
            new FlashDeviceInfo { Ok = true, GuessedModel = LumiaModelId.Unknown },
            new UnlockResourceSet());
        Assert.False(report.CanProceed);
        Assert.NotEmpty(report.Missing);
        Assert.NotEmpty(report.Risks);
        Assert.NotEmpty(report.Recovery);
    }

    [Fact]
    public void Unlock_can_proceed_only_when_all_prerequisites_met()
    {
        var device = new FlashDeviceInfo { Ok = true, ProductCode = "RM-1085", GuessedModel = LumiaModelId.Lumia950Xl };
        var resources = new UnlockResourceSet { LoaderPath = "loader.bin", LoaderValidated = true, PatchDefinitionsPath = "patches.json" };
        var report = BootloaderUnlockEngine.AssessRequirements(device, resources);
        Assert.True(report.CanProceed);
        Assert.Empty(report.Missing);
    }

    [Fact]
    public void Unlock_token_names_model()
        => Assert.Equal("UNLOCK LUMIA950XL", UnlockRunResult.RequiredConfirmationToken(LumiaModelId.Lumia950Xl));

    // ---------- D4: root ----------

    [Fact]
    public void Root_enable_requires_unlocked_bootloader()
    {
        Assert.False(RootAccessEngine.PlanEnable(false).Ok);
        Assert.True(RootAccessEngine.PlanEnable(true).Ok);
    }

    [Fact]
    public void Root_disable_when_not_rooted_is_noop()
        => Assert.False(RootAccessEngine.PlanDisable(false).Ok);

    // ---------- D5: EDL ----------

    [Fact]
    public void Sahara_hello_response_is_well_formed()
    {
        var resp = EdlRecoveryEngine.BuildHelloResponse();
        Assert.Equal(0x30, resp.Length);
        var (cmd, len) = EdlRecoveryEngine.ParseHeader(resp);
        Assert.Equal(EdlRecoveryEngine.SaharaCommand.HelloResponse, cmd);
        Assert.Equal(0x30u, len);
    }

    [Fact]
    public void Firehose_program_contains_target_fields()
    {
        var xml = EdlRecoveryEngine.BuildProgram("partition.bin", 2048, 100, 512);
        Assert.Contains("start_sector=\"2048\"", xml);
        Assert.Contains("num_partition_sectors=\"100\"", xml);
        Assert.Contains("partition.bin", xml);
    }

    [Fact]
    public void Programmer_validation_rejects_missing_and_wrong_type()
    {
        Assert.False(EdlRecoveryEngine.ValidateProgrammer(null).Ok);
        Assert.False(EdlRecoveryEngine.ValidateProgrammer(@"C:\does\not\exist.mbn").Ok);

        var tmp = Path.Combine(Path.GetTempPath(), $"les-prog-{Guid.NewGuid():N}.mbn");
        File.WriteAllBytes(tmp, new byte[] { 1, 2, 3, 4 });
        try
        {
            var ok = EdlRecoveryEngine.ValidateProgrammer(tmp);
            Assert.True(ok.Ok);
            Assert.Equal(4, ok.Size);
        }
        finally { File.Delete(tmp); }
    }

    [Theory]
    [InlineData(".ede", true)]   // e.g. MPRG8992_fh.ede (Lumia 950)
    [InlineData(".edp", true)]   // e.g. RM1104_fh.edp
    [InlineData(".txt", false)]
    public void Programmer_validation_accepts_lumia_signed_formats(string ext, bool ok)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"les-prog-{Guid.NewGuid():N}{ext}");
        File.WriteAllBytes(tmp, new byte[] { 1, 2, 3 });
        try { Assert.Equal(ok, EdlRecoveryEngine.ValidateProgrammer(tmp).Ok); }
        finally { File.Delete(tmp); }
    }
}
