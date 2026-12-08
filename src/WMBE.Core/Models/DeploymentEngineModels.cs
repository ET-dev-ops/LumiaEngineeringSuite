namespace Wmbe.Core.Models;

/// <summary>How a deployment run should behave.</summary>
public enum DeploymentMode
{
    /// <summary>Non-destructive: enumerate/classify disks, validate the image, build and validate the
    /// plan. Writes nothing. Always safe to run.</summary>
    Preflight,
    /// <summary>Destructive: actually partitions, applies the image and writes boot config. Requires a
    /// matching confirmation token, admin rights and a passed pre-flight.</summary>
    Execute
}

/// <summary>Safety classification of a candidate physical disk.</summary>
public enum DiskSafety
{
    EligibleTarget,       // A removable disk of plausible size that is not the host system/boot disk.
    EligibleWithWarning,  // Usable but unusual (non-USB bus, or unusually large) — extra caution.
    TooSmall,             // Below the minimum size for Windows ARM64.
    Blocked,              // Must never be written to (host system/boot disk, or read-only).
    /// <summary>A phone's own internal storage (e.g. a Lumia eMMC in mass-storage mode). It holds the
    /// bootloader chain (SBL1/UEFI/TZ/RPM…), device-unique data (DPP, modem calibration) and the OS.
    /// A whole-disk deploy (<c>clean</c> + new GPT) destroys all of it and hard-bricks the phone into
    /// Qualcomm Emergency Download mode, so the deploy engine refuses it outright. Partition-scoped,
    /// backed-up writes (partition restore, GPT edits) are a different operation and are not affected.</summary>
    PhoneInternalStorage
}

/// <summary>A physical disk on the host, with the facts needed to judge whether it is a safe target.</summary>
public sealed class PhysicalDiskInfo
{
    public int Number { get; set; }
    public string FriendlyName { get; set; } = "";
    public long SizeBytes { get; set; }
    public string? BusType { get; set; }
    public bool IsBoot { get; set; }
    public bool IsSystem { get; set; }
    public bool IsReadOnly { get; set; }
    public string? PartitionStyle { get; set; }

    /// <summary>True when the disk's GPT was read and it carries a phone firmware layout (e.g. DPP,
    /// SBL1, UEFI, MainOS). Set by the engine after a read-only GPT probe; false when not probed.</summary>
    public bool HasPhoneFirmwareLayout { get; set; }

    /// <summary>The firmware partition names that identified the phone layout, for the safety reason.</summary>
    public List<string> PhoneFirmwareEvidence { get; set; } = new();

    public bool IsUsb => string.Equals(BusType, "USB", StringComparison.OrdinalIgnoreCase);

    /// <summary>True only for the two classifications a whole-disk deployment may target.</summary>
    public bool IsDeployable => Safety is DiskSafety.EligibleTarget or DiskSafety.EligibleWithWarning;
    public double SizeGb => Math.Round(SizeBytes / (1024d * 1024 * 1024), 1);

    public DiskSafety Safety { get; set; }
    public string SafetyReason { get; set; } = "";

    public string DisplayName =>
        $"Disk {Number} — {FriendlyName} · {SizeGb:N1} GB · {BusType ?? "?"}"
        + (IsBoot || IsSystem ? " · SYSTEM/BOOT" : "");
}

/// <summary>
/// Result of a read-only raw probe of a physical disk (first sectors + GPT), used to identify what is
/// on a disk before it may be erased. <see cref="Readable"/> is false when the raw device could not be
/// opened or its first sectors could not be read (e.g. not elevated, disk gone) — callers that are about
/// to erase must treat that as "unidentified" and refuse.
/// </summary>
public sealed record DiskProbeResult(bool Readable, bool HasGptSignature, GptLayout Layout, string? Error);

/// <summary>One partition in a planned layout (not yet created).</summary>
public sealed class PlannedPartition
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";         // EFI System / MSR / Primary
    public string? FileSystem { get; set; }        // FAT32 / (none) / NTFS
    public long SizeBytes { get; set; }            // 0 = use remaining space
    public string? Letter { get; set; }

    public string SizeText => SizeBytes == 0
        ? "remaining"
        : SizeBytes >= 1024L * 1024 * 1024
            ? $"{Math.Round(SizeBytes / (1024d * 1024 * 1024), 1):N1} GB"
            : $"{Math.Round(SizeBytes / (1024d * 1024), 0):N0} MB";
}

/// <summary>A proposed GPT layout for a target disk, plus the exact diskpart script that would create it.</summary>
public sealed class PartitionPlan
{
    public int DiskNumber { get; set; }
    public long DiskSizeBytes { get; set; }
    public List<PlannedPartition> Partitions { get; } = new();
    public string DiskPartScript { get; set; } = "";
    public List<string> Warnings { get; } = new();
    public bool IsValid { get; set; }

    public double DiskSizeGb => Math.Round(DiskSizeBytes / (1024d * 1024 * 1024), 1);
}

/// <summary>User-supplied configuration for a deployment run.</summary>
public sealed class DeploymentConfig
{
    public string ImagePath { get; set; } = "";
    public int ImageIndex { get; set; } = 1;
    public int TargetDiskNumber { get; set; } = -1;
    public DeploymentMode Mode { get; set; } = DeploymentMode.Preflight;
    public bool Compact { get; set; } = true;             // DISM /Compact — phones have little storage.
    public bool AcknowledgeWarnings { get; set; }         // required to proceed on EligibleWithWarning.
    public string? ConfirmationToken { get; set; }        // must equal the disk's required token to execute.
}

/// <summary>Status of a single pipeline stage.</summary>
public enum DeploymentStageStatus { Pending, Running, Ok, Failed, Skipped }

/// <summary>Outcome of one pipeline stage.</summary>
public sealed class DeploymentStageResult
{
    public string Name { get; set; } = "";
    public DeploymentStageStatus Status { get; set; } = DeploymentStageStatus.Pending;
    public string Detail { get; set; } = "";
    public int? ExitCode { get; set; }
    public string? Evidence { get; set; }

    /// <summary>Live completion percentage (0–100) for a long stage (e.g. DISM apply); null = indeterminate.</summary>
    public int? Percent { get; set; }

    /// <summary>True while this stage is running AND reporting a real percentage.</summary>
    public bool HasPercent => Status == DeploymentStageStatus.Running && Percent is >= 0 and <= 100;

    /// <summary>"42%" while a running stage reports progress, otherwise empty.</summary>
    public string PercentText => HasPercent ? $"{Percent}%" : "";

    public string StatusText => Status switch
    {
        DeploymentStageStatus.Ok => "Ok",
        DeploymentStageStatus.Failed => "Failed",
        DeploymentStageStatus.Running => HasPercent ? $"{Percent}%" : "Running",
        DeploymentStageStatus.Skipped => "Skipped",
        _ => "Pending"
    };
}

/// <summary>Overall outcome of a deployment run.</summary>
public enum DeploymentOutcome { NotRun, Preflighted, Succeeded, Failed, Aborted }

/// <summary>Result of the boot-configuration stage (the stage that fails in the diagnosed WOA bug).</summary>
public enum BootConfigResult
{
    Ok,
    FailedBadExeFormat,  // bcdboot exit 193 (ERROR_BAD_EXE_FORMAT) — host/target architecture mismatch.
    FailedOther,
    MissingBootFiles     // bcdboot "succeeded" but the ESP lacks BCD / boot manager.
}

/// <summary>Result of a full deployment run (pre-flight or execute).</summary>
public sealed class DeploymentRunResult
{
    public DeploymentOutcome Outcome { get; set; } = DeploymentOutcome.NotRun;
    public List<DeploymentStageResult> Stages { get; } = new();
    public PartitionPlan? Plan { get; set; }

    /// <summary>In-place Lumia runs only: the reviewed layout plan, the WOA files found, and where the
    /// partition table / boot store backups were written.</summary>
    public LumiaDeployPlan? LumiaPlan { get; set; }
    public LumiaWoaPackage? LumiaPackage { get; set; }
    public string? BackupFolder { get; set; }

    public string Summary { get; set; } = "";
    public List<string> Warnings { get; } = new();

    public bool PartitionsValidated { get; set; }
    public bool BootFilesValidated { get; set; }

    public bool Succeeded => Outcome == DeploymentOutcome.Succeeded;
}
