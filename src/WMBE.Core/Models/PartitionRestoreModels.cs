namespace Wmbe.Core.Models;

/// <summary>Whether a device-write operation only validates (safe) or actually writes (destructive).</summary>
public enum DeviceWriteMode { Preflight, Execute }

/// <summary>User-supplied configuration for restoring a partition image to a connected device.</summary>
public sealed class PartitionRestoreConfig
{
    public PhysicalDiskInfo? Disk { get; set; }
    /// <summary>Target partition, identified by its GPT name (e.g. "MainOS", "Data", "EFIESP").</summary>
    public string PartitionName { get; set; } = "";
    public string ImagePath { get; set; } = "";
    public DeviceWriteMode Mode { get; set; } = DeviceWriteMode.Preflight;
    public bool Elevated { get; set; }
    public string? ConfirmationToken { get; set; }
    public int SectorSize { get; set; } = 512;
}

/// <summary>Result of validating (and, in execute mode, performing) a partition restore.</summary>
public sealed class PartitionRestorePlan
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";

    public string PartitionName { get; set; } = "";
    public long PartitionSizeBytes { get; set; }
    public long ImageSizeBytes { get; set; }
    public ulong FirstLba { get; set; }
    public ulong LastLba { get; set; }
    public long ByteOffset { get; set; }

    public List<string> Warnings { get; } = new();

    public string PartitionSizeText => Size(PartitionSizeBytes);
    public string ImageSizeText => Size(ImageSizeBytes);

    private static string Size(long b) => b >= 1024L * 1024 * 1024
        ? $"{b / (1024d * 1024 * 1024):N2} GB" : $"{b / (1024d * 1024):N1} MB";
}

/// <summary>Outcome of an executed partition restore (with verification).</summary>
public sealed class PartitionRestoreResult
{
    public bool Ok { get; set; }
    public string Summary { get; set; } = "";
    public bool Verified { get; set; }
    public string? SourceSha256 { get; set; }
    public string? WrittenSha256 { get; set; }
    public long BytesWritten { get; set; }
}
