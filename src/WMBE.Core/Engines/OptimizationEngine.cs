using Wmbe.Core.Logging;
using Wmbe.Core.Models;
using Wmbe.Core.Profiles;

namespace Wmbe.Core.Engines;

/// <summary>
/// Module F — Windows Mobile Optimization Engine. Produces a reviewable, reversible list of
/// recommendations for a chosen profile from already-collected analysis. It is recommendation-only:
/// nothing is applied, nothing is pre-selected, and every item carries current/proposed config,
/// expected benefit, risk, dependencies, reason and a rollback method.
/// </summary>
public sealed class OptimizationEngine
{
    private readonly IActivityLog _log;

    public OptimizationEngine(IActivityLog log) => _log = log;

    public OptimizationReport GenerateReport(
        OptimizationProfile profile,
        IEnumerable<ComponentInfo> components,
        IEnumerable<ServiceInfo> services)
    {
        _log.Info("Optimize", $"Generating recommendations for profile '{profile.Name}'…");
        var report = new OptimizationReport { Profile = profile.Kind };

        // Diagnostic / Standard profiles recommend (almost) nothing by design.
        var active = profile.Kind is not (ProfileKind.Diagnostic);

        if (active)
        {
            foreach (var c in components)
            {
                if (!profile.TargetCategories.Contains(c.Category)) continue;
                if (!WithinRisk(c.RemovalRisk, profile.MaxRecommendedRisk)) continue;
                if (c.RemovalSupported == SupportStatus.Unsupported) continue; // never recommend unsupported removals
                if (c.Status is InstallStatus.NotInstalled or InstallStatus.Disabled or InstallStatus.DisabledWithPayloadRemoved) continue;

                report.Recommendations.Add(ToComponentRecommendation(c, profile.Kind));
                report.EstimatedSpaceSavingsBytes += c.EstimatedSizeBytes;
            }

            foreach (var s in services)
            {
                if (s.Recommendation != RecommendationAction.DisableUnderTesting) continue;
                if (!WithinRisk(s.Risk, profile.MaxRecommendedRisk)) continue;

                report.Recommendations.Add(ToServiceRecommendation(s, profile.Kind));
            }
        }

        report.PreserveCount = services.Count(s => s.Recommendation == RecommendationAction.Preserve)
                             + components.Count(c => c.Category is ComponentCategory.Essential or ComponentCategory.WindowsCore or ComponentCategory.HardwareDependency);
        report.InvestigateCount = services.Count(s => s.Recommendation == RecommendationAction.Investigate)
                               + components.Count(c => c.Category == ComponentCategory.Unknown);

        _log.Info("Optimize", $"{report.Recommendations.Count} recommendation(s) for '{profile.Name}' " +
                              $"(preserve {report.PreserveCount}, investigate {report.InvestigateCount}). None applied.");
        return report;
    }

    private static OptimizationRecommendation ToComponentRecommendation(ComponentInfo c, ProfileKind profile)
    {
        var (proposed, rollback, benefit) = c.Type switch
        {
            ComponentType.ProvisionedApp => (
                "Removed from image (Remove-AppxProvisionedPackage)",
                "Reinstall from Microsoft Store, or re-add with Add-AppxProvisionedPackage using the original package.",
                "Less preinstalled bloat, lower first-boot/update footprint."),
            ComponentType.OptionalFeature => (
                "Disabled (Disable-WindowsOptionalFeature)",
                "Re-enable with Enable-WindowsOptionalFeature -FeatureName " + c.Id + ".",
                "Reduced disk/servicing footprint."),
            ComponentType.Capability => (
                "Removed (Remove-WindowsCapability)",
                "Re-add with Add-WindowsCapability -Name " + c.Id + ".",
                "Reduced Feature-on-Demand footprint."),
            _ => (
                "Flagged for review",
                "No automated change proposed; manual review only.",
                "Visibility.")
        };

        return new OptimizationRecommendation
        {
            Id = "cmp:" + c.Id,
            Title = c.Name,
            Category = c.Type.ToString(),
            TargetName = c.Id,
            CurrentConfiguration = c.Status.ToString(),
            ProposedConfiguration = proposed,
            ExpectedBenefit = benefit,
            Risk = c.RemovalRisk,
            Dependencies = c.Dependencies,
            Reason = c.ClassificationEvidence,
            RollbackMethod = rollback,
            Profile = profile,
        };
    }

    private static OptimizationRecommendation ToServiceRecommendation(ServiceInfo s, ProfileKind profile) => new()
    {
        Id = "svc:" + s.Name,
        Title = s.DisplayName,
        Category = "Service",
        TargetName = s.Name,
        CurrentConfiguration = $"StartType={s.StartType}, State={s.State}",
        ProposedConfiguration = "StartType=Disabled (test under controlled conditions first)",
        ExpectedBenefit = "Lower idle CPU / background activity / RAM.",
        Risk = s.Risk,
        Dependencies = s.Dependencies,
        Reason = s.RecommendationReason,
        RollbackMethod = $"Set-Service -Name {s.Name} -StartupType {(string.IsNullOrEmpty(s.StartType) ? "Automatic" : s.StartType)}; Start-Service -Name {s.Name}.",
        Profile = profile,
    };

    private static bool WithinRisk(RiskLevel actual, RiskLevel max)
    {
        if (actual == RiskLevel.Unknown) return false;   // never act on unknown risk automatically
        if (max == RiskLevel.Unknown) return false;
        return (int)actual <= (int)max;
    }
}
