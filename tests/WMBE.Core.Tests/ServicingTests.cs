using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>
/// Pure-builder tests for the offline-servicing command strings (Milestone 7). These are the exact
/// DISM/reg invocations the engines execute, so they are tested here without mounting or modifying
/// any image. Quoting, flags and the "never guess" rules (null for unsupported inputs) are pinned.
/// </summary>
public class ServicingTests
{
    private const string Mount = @"C:\ws\mount";

    [Fact]
    public void RemoveProvisionedApp_builds_quoted_command()
    {
        var cmd = Servicing.RemoveProvisionedAppCommand(Mount, "Microsoft.Xbox_8wekyb3d8bbwe");
        Assert.Equal(@"Remove-AppxProvisionedPackage -Path 'C:\ws\mount' -PackageName 'Microsoft.Xbox_8wekyb3d8bbwe'", cmd);
    }

    [Fact]
    public void Quoting_escapes_single_quotes()
    {
        var cmd = Servicing.RemoveProvisionedAppCommand(@"C:\o'brien", "pkg's");
        Assert.Contains(@"-Path 'C:\o''brien'", cmd);
        Assert.Contains("-PackageName 'pkg''s'", cmd);
    }

    [Fact]
    public void DisableFeature_adds_NoRestart_and_optional_Remove()
    {
        var plain = Servicing.DisableFeatureCommand(Mount, "Internet-Explorer-Optional-amd64");
        Assert.Contains("-NoRestart", plain);
        Assert.DoesNotContain("-Remove", plain);

        var purge = Servicing.DisableFeatureCommand(Mount, "Printing-XPSServices-Features", removePayload: true);
        Assert.Contains("-NoRestart", purge);
        Assert.Contains("-Remove", purge);
    }

    [Fact]
    public void EnableFeature_uses_All()
    {
        Assert.Contains("-All", Servicing.EnableFeatureCommand(Mount, "NetFx3"));
    }

    [Fact]
    public void RemoveCapability_builds_command()
    {
        Assert.Equal(@"Remove-WindowsCapability -Path 'C:\ws\mount' -Name 'App.Support.QuickAssist~~~~0.0.1.0'",
            Servicing.RemoveCapabilityCommand(Mount, "App.Support.QuickAssist~~~~0.0.1.0"));
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, false, false)]
    public void AddDriver_toggles_recurse_and_forceUnsigned(bool recurse, bool force, bool expectRecurse, bool expectForce)
    {
        var cmd = Servicing.AddDriverCommand(Mount, @"C:\drivers", recurse, force);
        Assert.Equal(expectRecurse, cmd.Contains("-Recurse"));
        Assert.Equal(expectForce, cmd.Contains("-ForceUnsigned"));
    }

    [Theory]
    [InlineData(CompressionType.Max)]
    [InlineData(CompressionType.Fast)]
    [InlineData(CompressionType.None)]
    public void ExportImage_names_index_and_compression(CompressionType c)
    {
        var cmd = Servicing.ExportImageCommand(@"C:\ws\install.wim", 3, @"C:\out\final.wim", c);
        Assert.Contains("-SourceIndex 3", cmd);
        Assert.Contains($"-CompressionType {c}", cmd);
        Assert.Contains(@"-DestinationImagePath 'C:\out\final.wim'", cmd);
    }

    // ---------- RecommendationToCommand: map only what we support, null otherwise ----------

    [Fact]
    public void Recommendation_service_items_are_not_DISM_actions()
    {
        var svc = new OptimizationRecommendation { Id = "svc:DiagTrack", Category = "Service", TargetName = "DiagTrack" };
        Assert.Null(Servicing.RecommendationToCommand(Mount, svc));
    }

    [Fact]
    public void Recommendation_provisioned_app_maps_to_remove()
    {
        var rec = new OptimizationRecommendation { Id = "cmp:x", Category = nameof(ComponentType.ProvisionedApp), TargetName = "Microsoft.Foo" };
        Assert.Equal(Servicing.RemoveProvisionedAppCommand(Mount, "Microsoft.Foo"), Servicing.RecommendationToCommand(Mount, rec));
    }

    [Fact]
    public void Recommendation_optional_feature_maps_to_disable()
    {
        var rec = new OptimizationRecommendation { Id = "cmp:x", Category = nameof(ComponentType.OptionalFeature), TargetName = "NetFx3" };
        Assert.Equal(Servicing.DisableFeatureCommand(Mount, "NetFx3"), Servicing.RecommendationToCommand(Mount, rec));
    }

    [Fact]
    public void Recommendation_capability_maps_to_remove()
    {
        var rec = new OptimizationRecommendation { Id = "cmp:x", Category = nameof(ComponentType.Capability), TargetName = "Cap~~~~1.0" };
        Assert.Equal(Servicing.RemoveCapabilityCommand(Mount, "Cap~~~~1.0"), Servicing.RecommendationToCommand(Mount, rec));
    }

    [Fact]
    public void Recommendation_unknown_category_is_null()
    {
        var rec = new OptimizationRecommendation { Id = "cmp:x", Category = "Package", TargetName = "whatever" };
        Assert.Null(Servicing.RecommendationToCommand(Mount, rec));
    }

    // ---------- Offline registry translation ----------

    [Fact]
    public void OfflineHivePaths_point_at_config_hives()
    {
        var (software, system) = Servicing.OfflineHivePaths(Mount);
        Assert.EndsWith(@"Windows\System32\config\SOFTWARE", software);
        Assert.EndsWith(@"Windows\System32\config\SYSTEM", system);
    }

    [Fact]
    public void TranslateOfflineKey_rewrites_software_root()
    {
        var t = Servicing.TranslateOfflineKey(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies");
        Assert.Equal(@"HKLM\WMBE_OFFLINE_SOFTWARE\Microsoft\Windows\CurrentVersion\Policies", t);
    }

    [Fact]
    public void TranslateOfflineKey_rewrites_system_root()
    {
        var t = Servicing.TranslateOfflineKey(@"HKLM\SYSTEM\CurrentControlSet\Services\DiagTrack");
        Assert.Equal(@"HKLM\WMBE_OFFLINE_SYSTEM\CurrentControlSet\Services\DiagTrack", t);
    }

    [Fact]
    public void TranslateOfflineKey_is_case_insensitive_and_normalizes_slashes()
    {
        var t = Servicing.TranslateOfflineKey("hklm/software/Foo");
        Assert.Equal(@"HKLM\WMBE_OFFLINE_SOFTWARE\Foo", t);
    }

    [Theory]
    [InlineData(@"HKCU\Software\Foo")]
    [InlineData(@"HKEY_USERS\.DEFAULT")]
    [InlineData(@"HKLM\SAM\Domains")]
    public void TranslateOfflineKey_returns_null_for_unsupported_roots(string key)
    {
        Assert.Null(Servicing.TranslateOfflineKey(key));
    }

    [Fact]
    public void Targets_detect_which_hives_are_needed()
    {
        var sw = new[] { new RegistryChangeProposal { KeyPath = @"HKLM\SOFTWARE\A" } };
        var sys = new[] { new RegistryChangeProposal { KeyPath = @"HKLM\SYSTEM\B" } };
        Assert.True(Servicing.TargetsSoftware(sw));
        Assert.False(Servicing.TargetsSystem(sw));
        Assert.True(Servicing.TargetsSystem(sys));
        Assert.False(Servicing.TargetsSoftware(sys));
    }

    [Theory]
    [InlineData("0 (Security hardening)", "0")]
    [InlineData("1", "1")]
    [InlineData("  2  ", "2")]
    [InlineData("0x20(flag)", "0x20")]
    [InlineData("", "")]
    public void ParseProposedValue_extracts_the_token(string raw, string expected)
    {
        Assert.Equal(expected, Servicing.ParseProposedValue(raw));
    }

    [Fact]
    public void RegAddArgs_builds_full_reg_add_line()
    {
        var args = Servicing.RegAddArgs(@"HKLM\WMBE_OFFLINE_SOFTWARE\Foo", "DisableX", "REG_DWORD", "1");
        Assert.Equal(new[] { "add", @"HKLM\WMBE_OFFLINE_SOFTWARE\Foo", "/v", "DisableX", "/t", "REG_DWORD", "/d", "1", "/f" }, args);
    }

    [Fact]
    public void RegAddArgs_defaults_kind_to_dword()
    {
        var args = Servicing.RegAddArgs(@"HKLM\WMBE_OFFLINE_SYSTEM\Bar", "V", "", "3");
        Assert.Contains("REG_DWORD", args);
    }

    // ---------- Scratch-directory routing (keeps DISM temp off the system drive) ----------

    [Fact]
    public void Scratch_appends_only_when_provided()
    {
        Assert.Equal("", Servicing.Scratch(null));
        Assert.Equal("", Servicing.Scratch("   "));
        Assert.Equal(@" -ScratchDirectory 'E:\ws\scratch'", Servicing.Scratch(@"E:\ws\scratch"));
    }

    [Fact]
    public void AddDriver_includes_scratch_directory_when_set()
    {
        var withScratch = Servicing.AddDriverCommand(Mount, @"C:\drivers", true, true, @"E:\ws\scratch");
        Assert.Contains(@"-ScratchDirectory 'E:\ws\scratch'", withScratch);

        var without = Servicing.AddDriverCommand(Mount, @"C:\drivers", true, true);
        Assert.DoesNotContain("-ScratchDirectory", without);
    }

    [Fact]
    public void ExportImage_includes_scratch_directory_when_set()
    {
        var cmd = Servicing.ExportImageCommand(@"C:\ws\install.wim", 1, @"E:\out\final.wim", CompressionType.Max, @"E:\ws\scratch");
        Assert.Contains(@"-ScratchDirectory 'E:\ws\scratch'", cmd);
    }
}
