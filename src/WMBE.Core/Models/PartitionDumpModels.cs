namespace Wmbe.Core.Models;

/// <summary>User-supplied configuration for dumping a device partition to an immutable image file.</summary>
public sealed class PartitionDumpConfig
{
    public PhysicalDiskInfo? Disk { get; set; }
    /// <summary>Source partition, identified by its GPT name (e.g. "EFIESP", "MainOS").</summary>
    public string PartitionName { get; set; } = "";
    /// <summary>Destination image path. Must not already exist — dumps are immutable.</summary>
    public string OutputPath { get; set; } = "";
    public int SectorSize { get; set; } = 512;
}

/// <summary>Outcome of a partition dump (read-only on the device; writes the image + a .sha256 sidecar).</summary>
public sealed class PartitionDumpResult
{
    public bool Ok { get; set; }
    public string Summary { get; set; } = "";
    public string? OutputPath { get; set; }
    public string? Sha256 { get; set; }
    public long BytesWritten { get; set; }

    public string BytesText => BytesWritten >= 1024L * 1024 * 1024
        ? $"{BytesWritten / (1024d * 1024 * 1024):N2} GB" : $"{BytesWritten / (1024d * 1024):N1} MB";
}
