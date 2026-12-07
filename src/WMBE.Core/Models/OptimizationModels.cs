namespace Wmbe.Core.Models;

/// <summary>A single, reviewable, reversible optimization recommendation (Module F).</summary>
public sealed class OptimizationRecommendation
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Category { get; set; } = "";          // Services / Startup / Provisioned apps / Telemetry / ...
    public string TargetName { get; set; } = "";
    public string CurrentConfiguration { get; set; } = "";
    public string ProposedConfiguration { get; set; } = "";
    public string ExpectedBenefit { get; set; } = "";
    public RiskLevel Risk { get; set; } = RiskLevel.Unknown;
    public List<string> Dependencies { get; set; } = new();
    public string Reason { get; set; } = "";
    public string RollbackMethod { get; set; } = "";
    public ProfileKind Profile { get; set; } = ProfileKind.Lightweight;

    /// <summary>Recommendations are never applied automatically; the user opts in per item.</summary>
    public bool Selected { get; set; }
}

/// <summary>
/// A configurable optimization/service profile (Modules C & F). Profiles are descriptive
/// rule-sets, not destructive actions — they drive which recommendations are produced.
/// </summary>
public sealed class OptimizationProfile
{
    public ProfileKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>Categories this profile is willing to flag as removal/disable candidates.</summary>
    public List<ComponentCategory> TargetCategories { get; set; } = new();

    /// <summary>Highest risk level this profile will ever recommend acting on automatically.</summary>
    public RiskLevel MaxRecommendedRisk { get; set; } = RiskLevel.Low;

    public List<string> Priorities { get; set; } = new();
    public List<string> Preserve { get; set; } = new();
    public bool IsBuiltIn { get; set; } = true;
}

/// <summary>Result of applying a profile's rules over discovered components/services.</summary>
public sealed class OptimizationReport
{
    public ProfileKind Profile { get; set; }
    public DateTimeOffset GeneratedAt { get; set; } = DateTimeOffset.Now;
    public List<OptimizationRecommendation> Recommendations { get; set; } = new();
    public int PreserveCount { get; set; }
    public int InvestigateCount { get; set; }
    public long EstimatedSpaceSavingsBytes { get; set; }
    public double EstimatedSpaceSavingsMb => EstimatedSpaceSavingsBytes / 1024.0 / 1024.0;
}
