namespace Wmbe.Core.Models;

/// <summary>
/// The WOA files for one Lumia model, located in a WOA-Deployer-style "Downloaded" folder: the
/// model's UEFI (UEFI.elf), the BootShim chain-loader that the phone's own boot manager starts, the
/// optional Developer Menu, and the driver packages, in the order the WOA deployment script injects them.
/// </summary>
public sealed class LumiaWoaPackage
{
    public bool Ok { get; set; }
    public string Folder { get; set; } = "";
    public LumiaModelId Model { get; set; }
    public string? UefiElfPath { get; set; }
    public string? BootShimPath { get; set; }

    /// <summary>Folder holding developermenu.efi (and its ui\ folder); null when not found (optional).</summary>
    public string? DeveloperMenuFolder { get; set; }

    /// <summary>Driver package folders to inject, in WOA script order.</summary>
    public List<string> DriverFolders { get; } = new();

    public List<string> Missing { get; } = new();
    public List<string> Warnings { get; } = new();
    public string Summary { get; set; } = "";
}

/// <summary>A partition of the phone's existing GPT that the in-place plan refers to.</summary>
public sealed class LumiaPartitionRef
{
    public string Name { get; init; } = "";
    public Guid UniqueGuid { get; init; }
    public Guid TypeGuid { get; init; }
    public ulong FirstLba { get; init; }
    public ulong LastLba { get; init; }
    public ulong Attributes { get; init; }
    public long SizeBytes { get; init; }

    public static LumiaPartitionRef From(GptPartition p, int sectorSize) => new()
    {
        Name = p.Name,
        UniqueGuid = p.UniqueGuid,
        TypeGuid = p.TypeGuid,
        FirstLba = p.FirstLba,
        LastLba = p.LastLba,
        Attributes = p.Attributes,
        SizeBytes = p.SizeBytes > 0 ? p.SizeBytes : checked((long)(p.LastLba - p.FirstLba + 1) * sectorSize)
    };

    public string SizeText => SizeBytes >= 1024L * 1024 * 1024
        ? $"{SizeBytes / (1024d * 1024 * 1024):N1} GB"
        : $"{SizeBytes / (1024d * 1024):N0} MB";
}

/// <summary>A partition the in-place plan will create in the space freed by removing MainOS/Data.</summary>
public sealed class LumiaNewPartition
{
    public string Name { get; init; } = "";
    public Guid TypeGuid { get; init; }
    public long OffsetBytes { get; init; }

    /// <summary>Planned size; 0 means "use the rest of the free space" (the Windows partition).</summary>
    public long SizeBytes { get; init; }
    public string? FileSystem { get; init; }
}

/// <summary>
/// The reviewable plan for deploying Windows into a Lumia's internal storage <em>in place</em>: every
/// firmware, configuration and device-unique partition is preserved byte-for-byte; only the Windows 10
/// Mobile OS/Data partitions (and partitions left by an earlier WOA deployment) are removed, and the
/// ESP/MSR/Windows partitions are created in the freed tail of the disk. Nothing is ever <c>clean</c>ed.
/// </summary>
public sealed class LumiaDeployPlan
{
    public bool IsValid { get; set; }
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();

    public bool BootloaderUnlocked { get; set; }
    public int SectorSize { get; set; } = 512;
    public Guid DiskGuid { get; set; }

    public List<LumiaPartitionRef> Remove { get; } = new();
    public List<LumiaPartitionRef> Preserve { get; } = new();
    public List<LumiaNewPartition> Create { get; } = new();
    public LumiaPartitionRef? EfiEsp { get; set; }

    /// <summary>Bytes the Windows partition is expected to get (free tail minus ESP and MSR).</summary>
    public long WindowsBytes { get; set; }

    /// <summary>Hash of the GPT layout the plan was built from; execution refuses if it changed.</summary>
    public string LayoutFingerprint { get; set; } = "";

    public string Summary { get; set; } = "";
}

/// <summary>
/// A phone whose in-place deployment was started but not finished (by LES or WOA Deployer): Windows 10
/// Mobile is gone, and the firmware partitions are followed by exactly one ESP, one MSR and one Windows
/// partition. "Continue deployment" finishes such a phone without touching its partition table.
/// </summary>
public sealed class LumiaResumeState
{
    public bool IsValid { get; set; }
    public List<string> Errors { get; } = new();
    public Guid DiskGuid { get; set; }
    public int SectorSize { get; set; } = 512;
    public LumiaPartitionRef? System { get; set; }
    public LumiaPartitionRef? Msr { get; set; }
    public LumiaPartitionRef? Windows { get; set; }
    public LumiaPartitionRef? EfiEsp { get; set; }
    public int FirmwarePartitionCount { get; set; }
    public string LayoutFingerprint { get; set; } = "";
    public string Summary { get; set; } = "";
}

/// <summary>User configuration for an in-place Lumia deployment run.</summary>
public sealed class LumiaDeployConfig
{
    public string ImagePath { get; set; } = "";
    public int ImageIndex { get; set; } = 1;
    public int TargetDiskNumber { get; set; } = -1;
    public LumiaModelId Model { get; set; } = LumiaModelId.Unknown;
    public string PackageFolder { get; set; } = "";
    public bool InstallDeveloperMenu { get; set; } = true;
    public bool Compact { get; set; } = true;
    public SpaceAllocationMode SpaceAllocation { get; set; } = SpaceAllocationMode.WipeMobile;
    public DeploymentMode Mode { get; set; } = DeploymentMode.Preflight;
    public string? ConfirmationToken { get; set; }

    /// <summary>The layout fingerprint the user reviewed in pre-flight; Execute refuses if the disk differs.</summary>
    public string? ReviewedLayoutFingerprint { get; set; }
}
