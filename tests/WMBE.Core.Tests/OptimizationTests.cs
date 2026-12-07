using Wmbe.Core.Engines;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;
using Wmbe.Core.Profiles;
using Xunit;

namespace Wmbe.Core.Tests;

public class OptimizationEngineTests
{
    private static readonly OptimizationEngine Engine = new(new ActivityLog());

    private static ComponentInfo OptionalApp(string id = "Microsoft.XboxApp") => new()
    {
        Id = id, Name = id, Type = ComponentType.ProvisionedApp,
        Category = ComponentCategory.Optional, Status = InstallStatus.Installed,
        RemovalRisk = RiskLevel.Low, Reversible = Reversibility.Reversible,
        RemovalSupported = SupportStatus.Supported, ClassificationEvidence = "test"
    };

    [Fact]
    public void Diagnostic_profile_produces_no_recommendations()
    {
        var report = Engine.GenerateReport(ProfileCatalog.Get(ProfileKind.Diagnostic),
            new[] { OptionalApp() }, Array.Empty<ServiceInfo>());
        Assert.Empty(report.Recommendations);
    }

    [Fact]
    public void Mobile_profile_recommends_optional_app_removal()
    {
        var report = Engine.GenerateReport(ProfileCatalog.Get(ProfileKind.Mobile),
            new[] { OptionalApp() }, Array.Empty<ServiceInfo>());
        Assert.Single(report.Recommendations);
        var r = report.Recommendations[0];
        Assert.False(r.Selected);                       // never pre-selected
        Assert.False(string.IsNullOrWhiteSpace(r.RollbackMethod));  // always has rollback
    }

    [Fact]
    public void Unsupported_removal_is_never_recommended()
    {
        var comp = OptionalApp("Microsoft.WindowsStore");
        comp.RemovalSupported = SupportStatus.Unsupported;
        var report = Engine.GenerateReport(ProfileCatalog.Get(ProfileKind.Mobile),
            new[] { comp }, Array.Empty<ServiceInfo>());
        Assert.Empty(report.Recommendations);
    }

    [Fact]
    public void Unknown_risk_is_never_recommended()
    {
        var comp = OptionalApp();
        comp.RemovalRisk = RiskLevel.Unknown;
        var report = Engine.GenerateReport(ProfileCatalog.Get(ProfileKind.Mobile),
            new[] { comp }, Array.Empty<ServiceInfo>());
        Assert.Empty(report.Recommendations);
    }

    [Fact]
    public void Standard_profile_targets_no_categories()
    {
        var report = Engine.GenerateReport(ProfileCatalog.Get(ProfileKind.Standard),
            new[] { OptionalApp() }, Array.Empty<ServiceInfo>());
        Assert.Empty(report.Recommendations);
    }
}

public class ProfileCatalogTests
{
    [Theory]
    [InlineData(ProfileKind.Standard)]
    [InlineData(ProfileKind.Lightweight)]
    [InlineData(ProfileKind.Mobile)]
    [InlineData(ProfileKind.Continuum)]
    [InlineData(ProfileKind.Diagnostic)]
    public void Every_profile_kind_has_a_builtin(ProfileKind kind)
    {
        var p = ProfileCatalog.Get(kind);
        Assert.Equal(kind, p.Kind);
        Assert.False(string.IsNullOrWhiteSpace(p.Name));
    }
}

public class DeviceProfileTests
{
    [Fact]
    public void Lumia_profile_is_arm64_and_nothing_assumed_working()
    {
        var p = DeviceProfiles.Lumia950Xl();
        Assert.Equal(TargetArchitecture.Arm64, p.Architecture);
        Assert.NotEmpty(p.HardwareChecklist);
        Assert.All(p.HardwareChecklist, h => Assert.Equal(HardwareState.Unknown, h.State));
    }
}
