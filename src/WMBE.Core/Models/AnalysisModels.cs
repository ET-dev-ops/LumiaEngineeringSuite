namespace Wmbe.Core.Models;

/// <summary>A discovered Windows component (Module B). All classification is evidence-based.</summary>
public sealed class ComponentInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public ComponentType Type { get; set; } = ComponentType.Unknown;
    public ComponentCategory Category { get; set; } = ComponentCategory.Unknown;
    public InstallStatus Status { get; set; } = InstallStatus.Unknown;

    public List<string> Dependencies { get; set; } = new();
    public List<string> Dependents { get; set; } = new();
    public List<string> AssociatedServices { get; set; } = new();
    public List<string> AssociatedDrivers { get; set; } = new();

    public long EstimatedSizeBytes { get; set; }
    public string EstimatedImpact { get; set; } = "Unknown";
    public RiskLevel RemovalRisk { get; set; } = RiskLevel.Unknown;
    public Reversibility Reversible { get; set; } = Reversibility.Unknown;
    public SupportStatus RemovalSupported { get; set; } = SupportStatus.Unknown;

    /// <summary>Human-readable justification for the assigned category/risk. Never empty for a non-Unknown classification.</summary>
    public string ClassificationEvidence { get; set; } = "";

    public bool IsOffline { get; set; }
    public double EstimatedSizeMb => EstimatedSizeBytes / 1024.0 / 1024.0;
}

/// <summary>A Windows service and its optimization recommendation (Module C).</summary>
public sealed class ServiceInfo
{
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Description { get; set; }
    public string StartType { get; set; } = "";       // Auto / Manual / Disabled / Boot / System
    public string State { get; set; } = "";           // Running / Stopped / ...
    public string? ExecutablePath { get; set; }
    public string? ServiceType { get; set; }

    public List<string> Dependencies { get; set; } = new();
    public List<string> Dependents { get; set; } = new();
    public List<string> AssociatedDlls { get; set; } = new();

    public bool HardwareRelated { get; set; }
    public RecommendationAction Recommendation { get; set; } = RecommendationAction.Investigate;
    public string RecommendationReason { get; set; } = "";
    public RiskLevel Risk { get; set; } = RiskLevel.Unknown;
}

/// <summary>A live process snapshot entry (Module D).</summary>
public sealed class ProcessInfo
{
    public int Pid { get; set; }
    public string Name { get; set; } = "";
    public long WorkingSetBytes { get; set; }
    public double CpuPercent { get; set; }
    public string? ExecutablePath { get; set; }
    public string Architecture { get; set; } = "Unknown";
    public List<string> AssociatedServices { get; set; } = new();
    public bool IsSystem { get; set; }
    public int ThreadCount { get; set; }

    public double WorkingSetMb => WorkingSetBytes / 1024.0 / 1024.0;
}

/// <summary>A driver discovered in an offline image or on the live system (Module E).</summary>
public sealed class DriverInfo
{
    public string PublishedName { get; set; } = "";   // oemXX.inf / published name
    public string? OriginalFileName { get; set; }      // original .inf
    public string? Provider { get; set; }
    public string? ClassName { get; set; }
    public string? ClassGuid { get; set; }
    public string? Version { get; set; }
    public DateTimeOffset? Date { get; set; }
    public TargetArchitecture Architecture { get; set; } = TargetArchitecture.Unknown;
    public bool? Signed { get; set; }
    public bool BootCritical { get; set; }
    public DriverSource Source { get; set; } = DriverSource.Unknown;
    public string HardwareCategory { get; set; } = "Other"; // Display, Camera, Audio, ...
    public List<string> SysFiles { get; set; } = new();
    public bool IsOffline { get; set; }
}

/// <summary>Scheduled task entry (Modules B & F).</summary>
public sealed class ScheduledTaskInfo
{
    public string TaskName { get; set; } = "";
    public string TaskPath { get; set; } = "";
    public string State { get; set; } = "";
    public string? Author { get; set; }
    public string? Description { get; set; }
    public ComponentCategory Category { get; set; } = ComponentCategory.Unknown;
}

/// <summary>Startup application entry (Modules B & D).</summary>
public sealed class StartupItemInfo
{
    public string Name { get; set; } = "";
    public string? Command { get; set; }
    public string Location { get; set; } = "";   // Registry Run key / Startup folder / etc.
    public string? Publisher { get; set; }
}
