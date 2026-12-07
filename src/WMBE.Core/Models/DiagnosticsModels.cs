namespace Wmbe.Core.Models;

/// <summary>Overall outcome inferred from a WOA deployment log.</summary>
public enum DeploymentVerdict
{
    Unknown,
    Succeeded,
    FailedEarly,       // never reached partitioning (e.g. phone not in mass-storage mode, bad WIM)
    PartitionFailed,
    ImageApplyFailed,
    BootConfigFailed   // partitions + image OK, but making the device bootable failed
}

public enum FindingSeverity { Info, Warning, Critical }

/// <summary>A single diagnostic finding with the evidence that supports it.</summary>
public sealed class DiagnosticFinding
{
    public DiagnosticFinding(FindingSeverity severity, string title, string detail, string evidence, string recommendation)
    {
        Severity = severity;
        Title = title;
        Detail = detail;
        Evidence = evidence;
        Recommendation = recommendation;
    }

    public FindingSeverity Severity { get; }
    public string Title { get; }
    public string Detail { get; }
    public string Evidence { get; }
    public string Recommendation { get; }
    public string SeverityText => Severity.ToString();
}

/// <summary>One stage of the deployment pipeline as observed in the log.</summary>
public sealed class DeploymentStage
{
    public DeploymentStage(string name, string status, string detail)
    {
        Name = name;
        Status = status;      // Ok | Failed | Skipped | Info
        Detail = detail;
    }
    public string Name { get; }
    public string Status { get; }
    public string Detail { get; }
}

/// <summary>Structured analysis of a WOA deployment log.</summary>
public sealed class DeploymentLogAnalysis
{
    public string FilePath { get; set; } = "";
    public string? DeployerVersion { get; set; }
    public int AttemptCount { get; set; }

    public DeploymentVerdict Verdict { get; set; } = DeploymentVerdict.Unknown;

    public bool PartitionsCreated { get; set; }
    public bool ImageApplied { get; set; }
    public int? BcdbootExit { get; set; }
    public int BcdeditFailures { get; set; }
    public bool ReportedSuccess { get; set; }

    public List<DeploymentStage> Timeline { get; set; } = new();
    public List<DiagnosticFinding> Findings { get; set; } = new();

    public string VerdictText => Verdict switch
    {
        DeploymentVerdict.Succeeded => "Deployment looks healthy",
        DeploymentVerdict.FailedEarly => "Failed before partitioning",
        DeploymentVerdict.PartitionFailed => "Partition creation failed",
        DeploymentVerdict.ImageApplyFailed => "Windows image apply failed",
        DeploymentVerdict.BootConfigFailed => "Boot configuration failed — device will not boot",
        _ => "Inconclusive"
    };

    /// <summary>True when the log claims success but the evidence contradicts it.</summary>
    public bool IsFalseSuccess => ReportedSuccess && Verdict is DeploymentVerdict.BootConfigFailed
                                  or DeploymentVerdict.PartitionFailed or DeploymentVerdict.ImageApplyFailed;

    public int CriticalCount => Findings.Count(f => f.Severity == FindingSeverity.Critical);
}
