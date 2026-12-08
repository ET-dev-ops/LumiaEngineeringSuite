using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Classifies a physical disk as a deployment target by safety. The host's system/boot disk and
/// read-only disks are hard-blocked; a phone's own internal storage is refused (see below); disks that
/// are too small are rejected; non-USB or unusually large disks are allowed only with an explicit
/// warning. Pure and unit-testable — it decides from disk facts and never touches hardware. This is the
/// guard behind the rule "never flash/erase a disk without confirming it is the correct device."
///
/// <para><b>Phone internal storage.</b> A Lumia in mass-storage mode exposes its whole eMMC as a USB
/// disk (e.g. "MSFT Phone MMC Stor"). That disk holds the bootloader chain, the device-unique DPP and
/// modem-calibration partitions and the OS. The deploy engine's <c>clean</c> + new GPT erases all of it
/// and hard-bricks the phone into Qualcomm Emergency Download mode (this happened on 2026-12-07 and
/// needed an emergency programmer + FFU reflash to recover). Such a disk is identified by its friendly
/// name and, when the GPT can be read, by its firmware partition layout, and is classified
/// <see cref="DiskSafety.PhoneInternalStorage"/>, which the deploy engine never erases.</para>
/// </summary>
public static class DiskSafetyClassifier
{
    // Friendly-name fragments of a phone's internal storage presented as a USB disk. Matching is
    // case-insensitive. A false positive only refuses a deploy target (the safe direction).
    private static readonly string[] PhoneStorageNameFragments =
    {
        "Phone MMC",     // Lumia 950 / 950 XL in mass-storage mode: "MSFT Phone MMC Stor"
        "MSFT Phone",
        "Windows Phone",
        "Lumia",
        "Nokia",
        "Qualcomm MMC",  // Qualcomm mass-storage mode on older Lumias
    };

    /// <summary>True when a disk's friendly name identifies it as a phone's internal storage.</summary>
    public static bool IsPhoneStorageName(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName)
        && PhoneStorageNameFragments.Any(f => friendlyName.Contains(f, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when a GPT read from a disk carries a phone firmware layout (per <see cref="GptAnalyzer"/>:
    /// EFIESP/MainOS, or three or more bootloader/security/modem partitions). <paramref name="evidence"/>
    /// lists up to six identifying partition names.
    /// </summary>
    public static bool DetectPhoneFirmwareLayout(GptLayout? layout, out List<string> evidence)
    {
        evidence = new List<string>();
        if (layout is null || !layout.IsValid || layout.Partitions.Count == 0) return false;

        var analysis = GptAnalyzer.Analyze(layout);
        if (analysis.LayoutKind != DiskLayoutKind.LumiaPhone) return false;

        // Most telling names first (bootloaders, then TrustZone, modem, OS, config), so the reason a
        // user reads names e.g. SBL1/UEFI rather than whatever happens to sit first on the disk.
        static int Rank(ClassifiedPartition p) => p.Role switch
        {
            PartitionRole.Bootloader => 0,
            PartitionRole.Security => 1,
            PartitionRole.Modem => 2,
            PartitionRole.WindowsOs or PartitionRole.EfiSystem => 3,
            _ => 4
        };
        evidence = analysis.Partitions
            .Where(p => p.IsBootCritical
                        || p.Role == PartitionRole.Configuration
                        || p.Partition.Name.Equals("MainOS", StringComparison.OrdinalIgnoreCase)
                        || p.Partition.Name.Equals("EFIESP", StringComparison.OrdinalIgnoreCase))
            .OrderBy(Rank)
            .Select(p => p.Partition.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();
        return true;
    }

    public static DiskSafety Classify(PhysicalDiskInfo d, out string reason)
    {
        if (d.IsBoot || d.IsSystem)
        {
            reason = "This is the host's system/boot disk — it can never be a deployment target.";
            return DiskSafety.Blocked;
        }
        if (d.IsReadOnly)
        {
            reason = "Disk is read-only and cannot be partitioned.";
            return DiskSafety.Blocked;
        }
        if (d.HasPhoneFirmwareLayout || IsPhoneStorageName(d.FriendlyName))
        {
            reason = PhoneStorageReason(d);
            return DiskSafety.PhoneInternalStorage;
        }
        if (d.SizeBytes < PartitionPlanner.MinDiskBytes)
        {
            reason = $"Only {d.SizeGb:N1} GB — below the {PartitionPlanner.MinDiskBytes / (1024d * 1024 * 1024):N0} GB minimum for Windows ARM64.";
            return DiskSafety.TooSmall;
        }
        if (!d.IsUsb)
        {
            reason = $"Bus type is {d.BusType ?? "unknown"}, not USB — confirm this is the intended removable disk, not an internal drive.";
            return DiskSafety.EligibleWithWarning;
        }
        if (d.SizeBytes > PartitionPlanner.LargeDiskWarnBytes)
        {
            reason = $"{d.SizeGb:N0} GB is unusually large for a removable target — confirm this is the intended disk, not a USB data drive.";
            return DiskSafety.EligibleWithWarning;
        }
        reason = "Removable USB disk of plausible size; not the host system/boot disk and not a phone's internal storage.";
        return DiskSafety.EligibleTarget;
    }

    private static string PhoneStorageReason(PhysicalDiskInfo d)
    {
        var why = d.HasPhoneFirmwareLayout && d.PhoneFirmwareEvidence.Count > 0
            ? $"its partition table holds phone firmware ({string.Join(", ", d.PhoneFirmwareEvidence)})"
            : $"\"{d.FriendlyName}\" is a phone's internal storage in mass-storage mode";
        return $"Phone internal storage — {why}. Erasing it wipes the bootloaders and device-unique data and "
             + "bricks the phone into emergency download mode, so it is never a whole-disk deployment target. "
             + "In-place deployment that keeps the phone's firmware partitions is not supported by this engine.";
    }

    /// <summary>Applies <see cref="Classify"/> and stores the result on the disk.</summary>
    public static void Annotate(PhysicalDiskInfo d)
    {
        d.Safety = Classify(d, out var reason);
        d.SafetyReason = reason;
    }

    /// <summary>Records a raw probe's phone-firmware finding on the disk (call before <see cref="Annotate"/>).</summary>
    public static void ApplyProbe(PhysicalDiskInfo d, DiskProbeResult? probe)
    {
        d.HasPhoneFirmwareLayout = DetectPhoneFirmwareLayout(probe?.Layout, out var evidence);
        d.PhoneFirmwareEvidence = evidence;
    }

    /// <summary>
    /// The last check before a whole-disk erase, run with fresh facts immediately before diskpart.
    /// Fails closed: it allows the erase only when the disk at the authorized number is still the same
    /// device (friendly name and size unchanged — disk numbers can shift when devices reconnect), its
    /// raw contents could be read, any GPT on it parsed, and the re-classification (including the
    /// firmware-layout check) is still deployable. <paramref name="current"/> is annotated in place.
    /// </summary>
    public static bool VerifyWipeTarget(PhysicalDiskInfo authorized, PhysicalDiskInfo? current,
        DiskProbeResult? probe, out string reason)
    {
        const string nothing = " Nothing was written.";
        if (current is null)
        {
            reason = $"Disk {authorized.Number} is no longer connected." + nothing;
            return false;
        }
        if (!string.Equals(current.FriendlyName, authorized.FriendlyName, StringComparison.Ordinal)
            || current.SizeBytes != authorized.SizeBytes)
        {
            reason = $"Disk {authorized.Number} is now {current.DisplayName}, not the disk that was confirmed "
                   + $"({authorized.DisplayName}). Disk numbers can shift when devices reconnect — re-run pre-flight." + nothing;
            return false;
        }
        if (probe is null || !probe.Readable)
        {
            reason = $"Could not read disk {authorized.Number} to confirm it is not a phone's internal storage"
                   + (probe?.Error is { Length: > 0 } e ? $" ({e})" : "") + "." + nothing;
            return false;
        }
        if (probe.HasGptSignature && !probe.Layout.IsValid)
        {
            reason = $"Disk {authorized.Number} has a GPT that could not be parsed ({probe.Error ?? "unknown error"}); "
                   + "refusing to erase a disk whose contents cannot be identified." + nothing;
            return false;
        }

        ApplyProbe(current, probe);
        Annotate(current);
        if (!current.IsDeployable)
        {
            reason = current.SafetyReason + nothing;
            return false;
        }
        reason = $"Disk {current.Number} re-verified just before erasing: same device, "
               + (probe.HasGptSignature ? $"GPT with {probe.Layout.Partitions.Count} partition(s), " : "no GPT, ")
               + "no phone firmware layout.";
        return true;
    }
}
