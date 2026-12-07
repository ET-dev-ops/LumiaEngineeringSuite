using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Classifies a physical disk as a deployment target by safety. The host's system/boot disk and
/// read-only disks are hard-blocked; disks that are too small are rejected; non-USB or unusually
/// large disks are allowed only with an explicit warning. Pure and unit-testable — it decides from
/// disk facts and never touches hardware. This is the guard behind the rule "never flash/erase a
/// disk without confirming it is the correct device."
/// </summary>
public static class DiskSafetyClassifier
{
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
        if (d.SizeBytes < PartitionPlanner.MinDiskBytes)
        {
            reason = $"Only {d.SizeGb:N1} GB — below the {PartitionPlanner.MinDiskBytes / (1024d * 1024 * 1024):N0} GB minimum for Windows ARM64.";
            return DiskSafety.TooSmall;
        }
        if (!d.IsUsb)
        {
            reason = $"Bus type is {d.BusType ?? "unknown"}, not USB — confirm this is the phone in mass-storage mode, not an internal drive.";
            return DiskSafety.EligibleWithWarning;
        }
        if (d.SizeBytes > PartitionPlanner.LargeDiskWarnBytes)
        {
            reason = $"{d.SizeGb:N0} GB is unusually large for a Lumia — confirm this is the phone, not a USB data drive.";
            return DiskSafety.EligibleWithWarning;
        }
        reason = "Removable USB disk of plausible size; not the host system/boot disk.";
        return DiskSafety.EligibleTarget;
    }

    /// <summary>Applies <see cref="Classify"/> and stores the result on the disk.</summary>
    public static void Annotate(PhysicalDiskInfo d)
    {
        d.Safety = Classify(d, out var reason);
        d.SafetyReason = reason;
    }
}
