using Wmbe.Core.Engines;

namespace Wmbe.Core.Models;

public enum BuildStatus
{
    Pending = 0,
    Running,
    CompletedAnalysisOnly,
    Completed,
    Failed,
    Cancelled
}

public enum BuildStepStatus
{
    Pending = 0,
    Running,
    Succeeded,
    Skipped,
    Failed
}

/// <summary>One step in the ARM64 image build pipeline (Module H).</summary>
public sealed class BuildStep
{
    public string Name { get; set; } = "";
    public BuildStepStatus Status { get; set; } = BuildStepStatus.Pending;
    public string? Detail { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
}

/// <summary>Inputs for a build (Module H).</summary>
public sealed class BuildPlan
{
    public string SourceImagePath { get; set; } = "";   // install.wim/esd (never modified)
    public int EditionIndex { get; set; } = 1;
    public string WorkspaceRoot { get; set; } = "";
    public ProfileKind Profile { get; set; } = ProfileKind.Mobile;
    public string DeviceProfileId { get; set; } = "lumia-950-xl";
    public List<string> DriversToIntegrate { get; set; } = new();

    /// <summary>
    /// Approved component/service optimizations to apply offline. These are the exact items the user
    /// opted into in the UI — the pipeline applies only what is here, never its own selection.
    /// Component items (Id "cmp:…") are applied via DISM; service items (Id "svc:…") are deferred to
    /// <see cref="RegistryChanges"/> (offline SYSTEM hive) and skipped by the DISM step.
    /// </summary>
    public List<OptimizationRecommendation> Optimizations { get; set; } = new();

    /// <summary>Approved registry changes to write into the offline SOFTWARE/SYSTEM hives.</summary>
    public List<RegistryChangeProposal> RegistryChanges { get; set; } = new();

    /// <summary>Optional final export path (Export-WindowsImage). When null, the committed working copy is kept as-is.</summary>
    public string? ExportImagePath { get; set; }

    public CompressionType ExportCompression { get; set; } = CompressionType.Max;

    /// <summary>Minimum free space (GB) the workspace drive must retain after the build (from workspace config).</summary>
    public int MinimumFreeSpaceGB { get; set; } = 15;

    /// <summary>
    /// When false (the default), the pipeline performs only non-destructive steps
    /// (validate, working copy, free-space checks, checkpoints) and records what the servicing
    /// steps WOULD do. Destructive servicing requires this flag, elevation and confirmation.
    /// </summary>
    public bool AllowServicing { get; set; }
}

/// <summary>A persisted build-history entry (Module H).</summary>
public sealed class BuildRecord
{
    public int BuildNumber { get; set; }
    public string WindowsVersion { get; set; } = "";
    public TargetArchitecture Architecture { get; set; } = TargetArchitecture.Unknown;
    public ProfileKind Profile { get; set; }
    public string DeviceProfileId { get; set; } = "";
    public List<string> IntegratedDrivers { get; set; } = new();
    public List<string> AppliedOptimizations { get; set; } = new();
    public DateTimeOffset BuildDate { get; set; } = DateTimeOffset.Now;
    public BuildStatus Status { get; set; } = BuildStatus.Pending;
    public string? WorkingImagePath { get; set; }
    public string ValidationResults { get; set; } = "";
    public List<BuildStep> Steps { get; set; } = new();
}
