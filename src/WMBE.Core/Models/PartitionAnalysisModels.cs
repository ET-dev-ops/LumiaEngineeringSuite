namespace Wmbe.Core.Models;

/// <summary>
/// Functional role of a partition, inferred from its GPT name/type. Lumia devices expose a rich
/// factory partition set (bootloader, TrustZone/security, modem, config, factory backups) alongside
/// the Windows partitions; classifying them lets the Partition Manager and Backup/Restore modules
/// warn before touching anything boot-critical.
/// </summary>
public enum PartitionRole
{
    Unknown,
    EfiSystem,          // EFIESP / SYSTEM / ESP
    MicrosoftReserved,  // MSR
    WindowsOs,          // MainOS
    UserData,           // Data
    Recovery,           // WinRE
    Bootloader,         // SBL1/2/3, UEFI, XBL, ABL, UEFI_BS_NV …   (brick if lost)
    Security,           // TZ, HYP, RPM, SEC, WINSECAPP, PMIC …      (brick if lost)
    Modem,              // MODEM_FS*, NON-HLOS, FSG …                 (brick if lost)
    Configuration,      // DPP, DDR, PLAT, LIMITS, MMOS, SSD, bootmodes …
    FactoryBackup       // BACKUP_* copies of firmware partitions
}

/// <summary>A GPT partition annotated with its inferred role and boot-criticality.</summary>
public sealed class ClassifiedPartition
{
    public required GptPartition Partition { get; init; }
    public PartitionRole Role { get; set; }

    /// <summary>True for signed firmware partitions whose loss needs Emergency Download (EDL) to
    /// recover — bootloader, security/TrustZone and modem. These must never be blindly erased.</summary>
    public bool IsBootCritical { get; set; }

    public string RoleText => Role switch
    {
        PartitionRole.EfiSystem => "EFI System",
        PartitionRole.MicrosoftReserved => "Microsoft Reserved",
        PartitionRole.WindowsOs => "Windows OS",
        PartitionRole.UserData => "User data",
        PartitionRole.Recovery => "Recovery",
        PartitionRole.Bootloader => "Bootloader",
        PartitionRole.Security => "Security / TrustZone",
        PartitionRole.Modem => "Modem",
        PartitionRole.Configuration => "Configuration",
        PartitionRole.FactoryBackup => "Factory backup",
        _ => "Unknown"
    };
}

/// <summary>What kind of disk/image a GPT describes, inferred from its partition set.</summary>
public enum DiskLayoutKind { Unknown, LumiaPhone, WindowsDisk }

/// <summary>Interpretation of a <see cref="GptLayout"/> produced by <c>GptAnalyzer</c>. Read-only.</summary>
public sealed class GptAnalysisResult
{
    public DiskLayoutKind LayoutKind { get; set; }
    public List<ClassifiedPartition> Partitions { get; set; } = new();

    public int PartitionCount => Partitions.Count;
    public long TotalSizeBytes { get; set; }

    public bool HasEfiSystem { get; set; }
    public bool HasWindowsOs { get; set; }

    /// <summary>Names of the boot-critical partitions — the "do not erase" set for safety prompts.</summary>
    public List<string> BootCriticalNames { get; set; } = new();

    /// <summary>A Lumia layout that also carries partitions whose names aren't in the known factory
    /// set — a <em>heuristic</em> hint of prior modification (e.g. an unlock). Not a verified
    /// determination of unlock state; it only flags unexpected names for the user to review.</summary>
    public bool HasUnexpectedPartitions { get; set; }

    public string Summary { get; set; } = "";
}
