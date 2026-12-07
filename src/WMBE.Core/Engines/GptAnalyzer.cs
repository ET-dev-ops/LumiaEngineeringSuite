using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Interprets a <see cref="GptLayout"/> read by <see cref="GptReader"/>: classifies each partition
/// by role (from its GPT name/type), flags the boot-critical firmware partitions whose loss needs
/// Emergency Download to recover, and infers whether the disk is a Lumia phone layout or an ordinary
/// Windows disk. Pure and read-only — it describes a layout and never changes it. This is the safety
/// and identification layer the Partition Manager and Backup/Restore modules build on, so a
/// destructive operation can refuse or warn before touching anything boot-critical.
///
/// Classification is by partition <em>name</em> (Lumia firmware partitions share generic type GUIDs,
/// so the name carries the identity). The name tables below reflect the documented Lumia 950/950 XL
/// (MSM8992/8994) factory layout; unknown names on an otherwise-Lumia disk are surfaced as a
/// heuristic "unexpected" hint, not a verified unlock determination.
/// </summary>
public static class GptAnalyzer
{
    // Exact-name → role. Case-insensitive. "BACKUP_*" is handled as a prefix rule below.
    private static readonly Dictionary<string, PartitionRole> KnownNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows / UEFI
        ["EFIESP"] = PartitionRole.EfiSystem,
        ["SYSTEM"] = PartitionRole.EfiSystem,
        ["ESP"] = PartitionRole.EfiSystem,
        ["MSR"] = PartitionRole.MicrosoftReserved,
        ["MainOS"] = PartitionRole.WindowsOs,
        ["Windows"] = PartitionRole.WindowsOs,
        ["Data"] = PartitionRole.UserData,
        ["Recovery"] = PartitionRole.Recovery,
        ["WinRE"] = PartitionRole.Recovery,

        // Bootloader chain
        ["SBL1"] = PartitionRole.Bootloader,
        ["SBL2"] = PartitionRole.Bootloader,
        ["SBL3"] = PartitionRole.Bootloader,
        ["UEFI"] = PartitionRole.Bootloader,
        ["UEFI_BS_NV"] = PartitionRole.Bootloader,
        ["UEFI_NV"] = PartitionRole.Bootloader,
        ["XBL"] = PartitionRole.Bootloader,
        ["ABL"] = PartitionRole.Bootloader,
        ["AOP"] = PartitionRole.Bootloader,
        ["QUPFW"] = PartitionRole.Bootloader,

        // Security / TrustZone
        ["TZ"] = PartitionRole.Security,
        ["HYP"] = PartitionRole.Security,
        ["RPM"] = PartitionRole.Security,
        ["SEC"] = PartitionRole.Security,
        ["WINSECAPP"] = PartitionRole.Security,
        ["PMIC"] = PartitionRole.Security,
        ["QSEE"] = PartitionRole.Security,
        ["QHEE"] = PartitionRole.Security,
        ["DEVCFG"] = PartitionRole.Security,
        ["KEYMASTER"] = PartitionRole.Security,
        ["CMNLIB"] = PartitionRole.Security,
        ["CMNLIB64"] = PartitionRole.Security,

        // Modem / baseband
        ["MODEM_FS1"] = PartitionRole.Modem,
        ["MODEM_FS2"] = PartitionRole.Modem,
        ["MODEM_FSG"] = PartitionRole.Modem,
        ["MODEM_FSC"] = PartitionRole.Modem,
        ["MODEM"] = PartitionRole.Modem,
        ["NON-HLOS"] = PartitionRole.Modem,
        ["FSG"] = PartitionRole.Modem,
        ["MDTP"] = PartitionRole.Modem,

        // Configuration / platform
        ["DPP"] = PartitionRole.Configuration,
        ["DDR"] = PartitionRole.Configuration,
        ["PLAT"] = PartitionRole.Configuration,
        ["DPO"] = PartitionRole.Configuration,
        ["APDP"] = PartitionRole.Configuration,
        ["MSADP"] = PartitionRole.Configuration,
        ["LIMITS"] = PartitionRole.Configuration,
        ["SSD"] = PartitionRole.Configuration,
        ["MMOS"] = PartitionRole.Configuration,
        ["OEMDEVICEPLATFORM"] = PartitionRole.Configuration,
        ["bootmodes"] = PartitionRole.Configuration,
        ["DIAG"] = PartitionRole.Configuration,
        ["PERSIST"] = PartitionRole.Configuration,
        ["SPLASH"] = PartitionRole.Configuration,
    };

    private const string BackupPrefix = "BACKUP_";

    public static GptAnalysisResult Analyze(GptLayout layout)
    {
        var result = new GptAnalysisResult();
        if (layout is null) return result;

        int lumiaFirmwareCount = 0;
        int unexpected = 0;

        foreach (var p in layout.Partitions)
        {
            var role = Classify(p);
            bool critical = role is PartitionRole.Bootloader or PartitionRole.Security or PartitionRole.Modem;

            result.Partitions.Add(new ClassifiedPartition { Partition = p, Role = role, IsBootCritical = critical });
            result.TotalSizeBytes += p.SizeBytes;

            if (role == PartitionRole.EfiSystem) result.HasEfiSystem = true;
            if (role == PartitionRole.WindowsOs) result.HasWindowsOs = true;
            if (critical)
            {
                result.BootCriticalNames.Add(p.Name);
                lumiaFirmwareCount++;
            }
            if (role == PartitionRole.Unknown && !string.IsNullOrEmpty(p.Name)) unexpected++;
        }

        // Layout inference.
        bool hasLumiaNames = layout.Partitions.Any(p => p.Name.Equals("EFIESP", StringComparison.OrdinalIgnoreCase)
                                                        || p.Name.Equals("MainOS", StringComparison.OrdinalIgnoreCase));
        if (hasLumiaNames || lumiaFirmwareCount >= 3)
            result.LayoutKind = DiskLayoutKind.LumiaPhone;
        else if (result.HasEfiSystem && (result.HasWindowsOs || layout.Partitions.Any(p => p.TypeGuid == GptTypes.BasicData)))
            result.LayoutKind = DiskLayoutKind.WindowsDisk;
        else
            result.LayoutKind = DiskLayoutKind.Unknown;

        result.HasUnexpectedPartitions = result.LayoutKind == DiskLayoutKind.LumiaPhone && unexpected > 0;
        result.Summary = BuildSummary(result);
        return result;
    }

    private static PartitionRole Classify(GptPartition p)
    {
        if (!string.IsNullOrEmpty(p.Name) && p.Name.StartsWith(BackupPrefix, StringComparison.OrdinalIgnoreCase))
            return PartitionRole.FactoryBackup;
        if (!string.IsNullOrEmpty(p.Name) && KnownNames.TryGetValue(p.Name, out var role))
            return role;

        // Fall back to type GUID for standard Windows partitions that may be unnamed.
        if (p.TypeGuid == GptTypes.Esp) return PartitionRole.EfiSystem;
        if (p.TypeGuid == GptTypes.MicrosoftReserved) return PartitionRole.MicrosoftReserved;
        if (p.TypeGuid == GptTypes.WindowsRecovery) return PartitionRole.Recovery;
        return PartitionRole.Unknown;
    }

    private static string BuildSummary(GptAnalysisResult r)
    {
        string kind = r.LayoutKind switch
        {
            DiskLayoutKind.LumiaPhone => "Lumia phone layout",
            DiskLayoutKind.WindowsDisk => "Windows disk",
            _ => "Unrecognised layout"
        };
        double gb = r.TotalSizeBytes / (1024d * 1024 * 1024);
        var parts = $"{kind}: {r.PartitionCount} partition(s), {gb:N1} GB";
        if (r.BootCriticalNames.Count > 0)
            parts += $"; {r.BootCriticalNames.Count} boot-critical (do not erase)";
        if (r.HasUnexpectedPartitions)
            parts += "; contains partitions not in the known factory set — review before modifying";
        return parts + ".";
    }
}
