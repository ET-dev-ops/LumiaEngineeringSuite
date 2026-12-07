using System.Text;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Builds a standard UEFI/GPT layout for a Windows ARM64 deployment target and emits the exact
/// diskpart script that would create it: an EFI System Partition (SYSTEM, FAT32, 100 MB) and a
/// Windows partition (NTFS, remaining space). <c>convert gpt</c> reserves the small Microsoft
/// Reserved (MSR) partition itself, so the script does not create one explicitly (doing so produced
/// a duplicate MSR on removable phone storage). Drive letters are assigned after creation, by
/// partition type, rather than inline — diskpart's inline <c>assign</c> does not reliably letter an
/// EFI System Partition. Pure: it computes and describes a layout but never touches a disk.
/// </summary>
public static class PartitionPlanner
{
    public const long EspBytes = 100L * 1024 * 1024;   // 100 MB EFI System Partition.
    public const long MsrBytes = 16L * 1024 * 1024;    // MSR reserved automatically by convert gpt.
    public const long MinDiskBytes = 7L * 1024 * 1024 * 1024;     // Floor for a usable ARM64 install.
    public const long MinWindowsBytes = 6L * 1024 * 1024 * 1024;  // Minimum for the Windows partition.
    public const long LargeDiskWarnBytes = 256L * 1024 * 1024 * 1024; // Above this is unusual for a phone.

    public static PartitionPlan Build(int diskNumber, long diskSizeBytes)
    {
        var plan = new PartitionPlan { DiskNumber = diskNumber, DiskSizeBytes = diskSizeBytes };

        if (diskSizeBytes < MinDiskBytes)
        {
            plan.Warnings.Add($"Disk is only {Gb(diskSizeBytes):N1} GB — below the {Gb(MinDiskBytes):N0} GB minimum for Windows ARM64.");
            plan.IsValid = false;
            return plan;
        }

        // Windows gets everything after the ESP and the auto-reserved MSR.
        long windows = diskSizeBytes - EspBytes - MsrBytes;
        if (windows < MinWindowsBytes)
        {
            plan.Warnings.Add($"After the SYSTEM partition only {Gb(windows):N1} GB would remain for Windows (needs ≥ {Gb(MinWindowsBytes):N0} GB).");
            plan.IsValid = false;
            return plan;
        }

        if (diskSizeBytes > LargeDiskWarnBytes)
            plan.Warnings.Add($"Disk is {Gb(diskSizeBytes):N0} GB — unusually large for a Lumia. Confirm this is the phone, not an internal/data drive.");

        plan.Partitions.Add(new PlannedPartition { Name = "SYSTEM", Type = "EFI System", FileSystem = "FAT32", SizeBytes = EspBytes, Letter = "S" });
        plan.Partitions.Add(new PlannedPartition { Name = "Windows", Type = "Primary", FileSystem = "NTFS", SizeBytes = windows, Letter = "W" });

        plan.DiskPartScript = BuildScript(diskNumber);
        plan.IsValid = true;
        return plan;
    }

    /// <summary>The diskpart script that creates the layout. <c>clean</c> erases the whole disk — the
    /// caller must have confirmed the target first, and it must never be a phone's internal storage
    /// (<see cref="DiskSafety.PhoneInternalStorage"/>), whose firmware partitions this would destroy.
    /// Drive letters are assigned afterward by the engine (by partition type), not here.</summary>
    public static string BuildScript(int diskNumber)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"select disk {diskNumber}");
        sb.AppendLine("clean");
        sb.AppendLine("convert gpt");
        sb.AppendLine("create partition efi size=100");
        sb.AppendLine("format quick fs=fat32 label=\"SYSTEM\"");
        sb.AppendLine("create partition primary");
        sb.AppendLine("format quick fs=ntfs label=\"Windows\"");
        sb.AppendLine("exit");
        return sb.ToString();
    }

    private static double Gb(long bytes) => bytes / (1024d * 1024 * 1024);
}
