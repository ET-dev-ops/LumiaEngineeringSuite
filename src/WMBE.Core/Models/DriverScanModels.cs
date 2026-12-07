namespace Wmbe.Core.Models;

/// <summary>Where a driver collection is being scanned from (defaults, not hardcoded restrictions).</summary>
public enum DriverSourceKind
{
    WoaDownloaded,
    ExtractedMobile,
    CustomFolder,
    CustomWorkspace
}

/// <summary>
/// A single driver package discovered by scanning a folder (one .inf and its metadata).
/// This is static INF inspection only — it never proves runtime compatibility, and the original
/// files are never modified.
/// </summary>
public sealed class DriverPackage
{
    public string InfPath { get; set; } = "";
    public string InfName { get; set; } = "";
    /// <summary>Folder of the .inf relative to the scan root (for display/grouping).</summary>
    public string RelativeDir { get; set; } = "";
    public string? Class { get; set; }
    public string? ClassGuid { get; set; }
    public string? Provider { get; set; }
    public string? Version { get; set; }
    public DateTimeOffset? Date { get; set; }
    public bool IsExtension { get; set; }
    public List<TargetArchitecture> Architectures { get; set; } = new();
    public List<string> HardwareIds { get; set; } = new();
    public List<string> SysFiles { get; set; } = new();

    public bool TargetsArm64 => Architectures.Contains(TargetArchitecture.Arm64);
    public string ArchitecturesText => Architectures.Count == 0 ? "—" : string.Join(", ", Architectures);
    public int HardwareIdCount => HardwareIds.Count;
    public string HardwareCategory => Engines.DriverEngine.MapCategory(Class);

    /// <summary>Set during duplicate detection.</summary>
    public bool IsDuplicate { get; set; }
}

/// <summary>A set of packages that appear to be duplicates of one another.</summary>
public sealed class DriverDuplicate
{
    public string Key { get; set; } = "";
    public List<string> Packages { get; set; } = new();
}

/// <summary>Outcome of scanning a driver folder.</summary>
public sealed class DriverScanResult
{
    public string RootPath { get; set; } = "";
    public List<DriverPackage> Packages { get; set; } = new();
    /// <summary>.sys files that are not covered by any discovered .inf (e.g. a raw FFU driver dump).</summary>
    public int LooseSysCount { get; set; }
    public List<DriverDuplicate> Duplicates { get; set; } = new();
    public List<string> Warnings { get; set; } = new();

    public int PackageCount => Packages.Count;
    public int Arm64Count => Packages.Count(p => p.TargetsArm64);
    public int DuplicateCount => Duplicates.Sum(d => d.Packages.Count);
}
