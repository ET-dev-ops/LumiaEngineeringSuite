using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class DeviceIdentityTests
{
    // ---------------- Catalog ----------------

    [Fact]
    public void Catalog_has_950_and_950xl_with_distinct_soc_platforms()
    {
        Assert.Equal(2, LumiaModelCatalog.All.Count);
        Assert.Equal("MSM8992", LumiaModelCatalog.Lumia950.SocPlatform);
        Assert.Equal("MSM8994", LumiaModelCatalog.Lumia950Xl.SocPlatform);
        Assert.Equal("Talkman", LumiaModelCatalog.Lumia950.Codename);
        Assert.Equal("Cityman", LumiaModelCatalog.Lumia950Xl.Codename);
    }

    [Theory]
    [InlineData("RM-1085", LumiaModelId.Lumia950Xl)]
    [InlineData("rm1085", LumiaModelId.Lumia950Xl)]
    [InlineData("RM 1116", LumiaModelId.Lumia950Xl)]
    [InlineData("RM-1104", LumiaModelId.Lumia950)]
    [InlineData("RM-1105", LumiaModelId.Lumia950)]
    [InlineData("RM-1118", LumiaModelId.Lumia950)]
    public void ByProductCode_resolves_known_codes_tolerant_of_formatting(string code, LumiaModelId expected)
    {
        var m = LumiaModelCatalog.ByProductCode(code);
        Assert.NotNull(m);
        Assert.Equal(expected, m!.Id);
    }

    [Theory]
    [InlineData("RM-9999")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("not a code")]
    public void ByProductCode_returns_null_for_unknown(string? code)
        => Assert.Null(LumiaModelCatalog.ByProductCode(code));

    [Fact]
    public void ByProductCode_matches_code_embedded_in_longer_readout()
    {
        var m = LumiaModelCatalog.ByProductCode("059W1D7 (RM-1085)");
        Assert.NotNull(m);
        Assert.Equal(LumiaModelId.Lumia950Xl, m!.Id);
    }

    [Theory]
    [InlineData("Cityman", LumiaModelId.Lumia950Xl)]
    [InlineData("talkman", LumiaModelId.Lumia950)]
    public void ByCodename_resolves(string codename, LumiaModelId expected)
        => Assert.Equal(expected, LumiaModelCatalog.ByCodename(codename)!.Id);

    [Theory]
    [InlineData("MSM8994", LumiaModelId.Lumia950Xl)]
    [InlineData("msm8992", LumiaModelId.Lumia950)]
    public void BySocPlatform_resolves(string plat, LumiaModelId expected)
        => Assert.Equal(expected, LumiaModelCatalog.BySocPlatform(plat)!.Id);

    // ---------------- Engine: single-signal ----------------

    [Fact]
    public void FromProductCode_is_high_confidence()
    {
        var id = DeviceIdentityEngine.FromProductCode("RM-1085");
        Assert.Equal(LumiaModelId.Lumia950Xl, id.Model!.Id);
        Assert.Equal(ModelMatchConfidence.High, id.Confidence);
        Assert.True(id.IsIdentified);
    }

    [Fact]
    public void FromProductCode_unknown_offers_full_catalog_and_is_not_identified()
    {
        var id = DeviceIdentityEngine.FromProductCode("RM-0000");
        Assert.Null(id.Model);
        Assert.Equal(ModelMatchConfidence.None, id.Confidence);
        Assert.False(id.IsIdentified);
        Assert.Equal(2, id.Candidates.Count);
    }

    [Fact]
    public void FromCodename_is_medium_confidence()
    {
        var id = DeviceIdentityEngine.FromCodename("Talkman");
        Assert.Equal(LumiaModelId.Lumia950, id.Model!.Id);
        Assert.Equal(ModelMatchConfidence.Medium, id.Confidence);
    }

    [Fact]
    public void FromUserSelection_is_confirmed()
    {
        var id = DeviceIdentityEngine.FromUserSelection(LumiaModelId.Lumia950Xl);
        Assert.Equal(LumiaModelId.Lumia950Xl, id.Model!.Id);
        Assert.Equal(ModelMatchConfidence.Confirmed, id.Confidence);
        Assert.True(id.IsIdentified);
    }

    // ---------------- Engine: combined evidence ----------------

    [Fact]
    public void Identify_product_code_beats_everything_as_high()
    {
        var id = DeviceIdentityEngine.Identify(new[]
        {
            ModelEvidence.UsbDescriptor(@"USB\VID_045E&PID_0A00"),
            ModelEvidence.ProductCode("RM-1085")
        });
        Assert.Equal(LumiaModelId.Lumia950Xl, id.Model!.Id);
        Assert.Equal(ModelMatchConfidence.High, id.Confidence);
    }

    [Fact]
    public void Identify_user_selection_overrides_product_code_conflict()
    {
        var id = DeviceIdentityEngine.Identify(new[]
        {
            ModelEvidence.ProductCode("RM-1104"),          // 950
            ModelEvidence.UserSelection("Lumia 950 XL")    // user says XL
        });
        Assert.Equal(LumiaModelId.Lumia950Xl, id.Model!.Id);
        Assert.Equal(ModelMatchConfidence.Confirmed, id.Confidence);
    }

    [Fact]
    public void Identify_usb_only_cannot_resolve_model()
    {
        var id = DeviceIdentityEngine.Identify(new[]
        {
            ModelEvidence.UsbDescriptor(@"USB\VID_0421&PID_0661")
        });
        Assert.Null(id.Model);
        Assert.Equal(ModelMatchConfidence.None, id.Confidence);
        Assert.Equal(2, id.Candidates.Count);
        Assert.Contains(id.Reasons, r => r.Contains("share USB IDs"));
    }

    [Fact]
    public void Identify_no_evidence_offers_full_catalog()
    {
        var id = DeviceIdentityEngine.Identify(Array.Empty<ModelEvidence>());
        Assert.Null(id.Model);
        Assert.Equal(2, id.Candidates.Count);
    }

    [Fact]
    public void Identify_codename_and_soc_agree_is_medium()
    {
        var id = DeviceIdentityEngine.Identify(new[]
        {
            ModelEvidence.Codename("Cityman"),
            ModelEvidence.SocPlatform("MSM8994")
        });
        Assert.Equal(LumiaModelId.Lumia950Xl, id.Model!.Id);
        Assert.Equal(ModelMatchConfidence.Medium, id.Confidence);
    }

    [Fact]
    public void Identify_conflicting_codename_and_soc_without_code_is_low_and_lists_both()
    {
        var id = DeviceIdentityEngine.Identify(new[]
        {
            ModelEvidence.Codename("Talkman"),       // 950
            ModelEvidence.SocPlatform("MSM8994")     // 950 XL
        });
        Assert.Null(id.Model);
        Assert.Equal(ModelMatchConfidence.Low, id.Confidence);
        Assert.Equal(2, id.Candidates.Count);
    }
}
