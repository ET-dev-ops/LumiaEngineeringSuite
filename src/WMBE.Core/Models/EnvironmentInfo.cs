namespace Wmbe.Core.Models;

/// <summary>A fixed disk and its free space.</summary>
public sealed class DiskInfo
{
    public string Drive { get; set; } = "";
    public double SizeGb { get; set; }
    public double FreeGb { get; set; }
    public double UsedGb => Math.Max(0, SizeGb - FreeGb);
    public double PercentFree => SizeGb > 0 ? FreeGb / SizeGb * 100.0 : 0;
}

/// <summary>Presence/version of a required development or imaging tool.</summary>
public sealed class ToolStatus
{
    public string Name { get; set; } = "";
    public bool Found { get; set; }
    public string? Path { get; set; }
    public string? Version { get; set; }
    public string? Notes { get; set; }
    /// <summary>True when the tool is required by WMBE; a missing optional tool is only informational.</summary>
    public bool RequiredForCurrentRelease { get; set; }
}

/// <summary>
/// Snapshot of the build host and toolchain. Produced by <c>EnvironmentProbe</c> at runtime so
/// the Dashboard always reflects the live machine rather than a cached report.
/// </summary>
public sealed class EnvironmentInfo
{
    public DateTimeOffset CapturedAt { get; set; } = DateTimeOffset.Now;

    public string OsCaption { get; set; } = "";
    public string OsVersion { get; set; } = "";
    public string OsArchitecture { get; set; } = "";
    public string ProcessArchitecture { get; set; } = "";

    public string CpuName { get; set; } = "";
    public int PhysicalCores { get; set; }
    public int LogicalCores { get; set; }
    public double TotalRamGb { get; set; }

    public string PowerShellVersion { get; set; } = "";

    public List<DiskInfo> Disks { get; set; } = new();
    public List<ToolStatus> Tools { get; set; } = new();

    public bool DismAvailable => Tools.Any(t => t.Name.Equals("DISM", StringComparison.OrdinalIgnoreCase) && t.Found);
    public bool DotnetAvailable => Tools.Any(t => t.Name.Equals(".NET SDK", StringComparison.OrdinalIgnoreCase) && t.Found);

    /// <summary>Lowest free space across all fixed disks, used for the image-workspace warning.</summary>
    public double LowestFreeGb => Disks.Count == 0 ? 0 : Disks.Min(d => d.FreeGb);
}
