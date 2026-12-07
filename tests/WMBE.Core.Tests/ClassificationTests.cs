using Wmbe.Core.Classification;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class ComponentClassifierTests
{
    [Theory]
    [InlineData("Microsoft.XboxGamingOverlay_8wekyb3d8bbwe", ComponentCategory.Optional)]
    [InlineData("Microsoft.BingWeather_8wekyb3d8bbwe", ComponentCategory.Optional)]
    [InlineData("Microsoft.WindowsStore_8wekyb3d8bbwe", ComponentCategory.ApplicationPlatform)]
    [InlineData("Microsoft.VCLibs.140.00_8wekyb3d8bbwe", ComponentCategory.ApplicationPlatform)]
    [InlineData("Microsoft.SecHealthUI_8wekyb3d8bbwe", ComponentCategory.Essential)]
    public void Classifies_known_identifiers(string id, ComponentCategory expected)
    {
        var c = ComponentClassifier.Classify(id, ComponentType.ProvisionedApp);
        Assert.Equal(expected, c.Category);
        Assert.False(string.IsNullOrWhiteSpace(c.Evidence));
    }

    [Fact]
    public void Unknown_identifier_is_left_unknown_with_evidence()
    {
        var c = ComponentClassifier.Classify("Contoso.TotallyUnknownThing_abc", ComponentType.Package);
        Assert.Equal(ComponentCategory.Unknown, c.Category);
        Assert.Equal(RiskLevel.Unknown, c.Risk);
        Assert.Contains("UNKNOWN", c.Evidence, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Store_removal_is_not_marked_supported()
    {
        var c = ComponentClassifier.Classify("Microsoft.WindowsStore_8wekyb3d8bbwe", ComponentType.ProvisionedApp);
        Assert.NotEqual(SupportStatus.Supported, c.Support);
    }
}

public class ServiceClassifierTests
{
    [Fact]
    public void Core_service_is_preserved_critical()
    {
        var (hw, action, risk, _) = ServiceClassifier.Classify("RpcSs");
        Assert.Equal(RecommendationAction.Preserve, action);
        Assert.Equal(RiskLevel.Critical, risk);
        Assert.False(hw);
    }

    [Fact]
    public void Audio_service_is_hardware_related_and_preserved()
    {
        var (hw, action, _, _) = ServiceClassifier.Classify("Audiosrv");
        Assert.True(hw);
        Assert.Equal(RecommendationAction.Preserve, action);
    }

    [Fact]
    public void Telemetry_service_is_test_disable_candidate()
    {
        var (_, action, risk, _) = ServiceClassifier.Classify("DiagTrack");
        Assert.Equal(RecommendationAction.DisableUnderTesting, action);
        Assert.Equal(RiskLevel.Low, risk);
    }

    [Fact]
    public void Unknown_service_defaults_to_investigate()
    {
        var (_, action, risk, _) = ServiceClassifier.Classify("Contoso_UnknownSvc_xyz");
        Assert.Equal(RecommendationAction.Investigate, action);
        Assert.Equal(RiskLevel.Unknown, risk);
    }
}

public class ArchitectureAndCategoryTests
{
    [Theory]
    [InlineData(0, TargetArchitecture.X86)]
    [InlineData(9, TargetArchitecture.X64)]
    [InlineData(12, TargetArchitecture.Arm64)]
    [InlineData(999, TargetArchitecture.Unknown)]
    public void Maps_dism_architecture_codes(int code, TargetArchitecture expected)
        => Assert.Equal(expected, ImageEngine.MapArch(code));

    [Theory]
    [InlineData("Display", "Display")]
    [InlineData("Net", "Wi-Fi/Network")]
    [InlineData("Bluetooth", "Bluetooth")]
    [InlineData(null, "Other")]
    public void Maps_driver_class_to_hardware_category(string? cls, string expected)
        => Assert.Equal(expected, DriverEngine.MapCategory(cls));
}
