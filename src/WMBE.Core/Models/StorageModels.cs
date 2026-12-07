namespace Wmbe.Core.Models;

/// <summary>How a workspace drive is attached. Derived from the OS drive type (reliable); WMBE does
/// not fabricate finer distinctions (e.g. "external SSD" vs "internal") it cannot detect reliably.</summary>
public enum WorkspaceStorageKind { Internal, Removable, Network, Optical, Unknown }

/// <summary>Traffic-light storage status for an operation or the dashboard panel.</summary>
public enum StorageHealth { Ready, Low, Insufficient, Unavailable }

/// <summary>A large-file operation whose temporary/destination storage must be estimated up front.</summary>
public enum ImageOperation
{
    ImportIso,
    ExtractImage,
    MountImage,
    IntegrateDrivers,
    ApplyOptimizations,
    ComponentRemoval,
    ExportImage,
    GenerateMedia,
    FullBuild
}

/// <summary>A drive WMBE could host a workspace on, with its real, detected capacity and filesystem.</summary>
public sealed class DriveCandidate
{
    public string Root { get; set; } = "";          // "E:\"
    public string DisplayName { get; set; } = "";    // "E: — Samsung T7 (Removable)"
    public string? VolumeLabel { get; set; }
    public string DriveType { get; set; } = "";      // Fixed / Removable / Network / CDRom
    public WorkspaceStorageKind Kind { get; set; } = WorkspaceStorageKind.Unknown;
    public string FileSystem { get; set; } = "";     // NTFS / exFAT / FAT32
    public bool IsReady { get; set; }
    public double TotalGb { get; set; }
    public double FreeGb { get; set; }

    /// <summary>NTFS is preferred for WIM servicing (no 4 GB file-size limit, ACLs, hardlinks).</summary>
    public bool IsNtfs => FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase);

    /// <summary>FAT32 caps a single file at 4 GB — unusable for most install.wim/esd files.</summary>
    public bool HasFileSizeLimit => FileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Result of checking whether a workspace can host a specific operation.</summary>
public sealed class StorageAssessment
{
    public string WorkspacePath { get; set; } = "";
    public string DriveRoot { get; set; } = "";
    public ImageOperation Operation { get; set; }
    public double TotalGb { get; set; }
    public double AvailableGb { get; set; }
    public double RequiredGb { get; set; }
    public double AdditionalNeededGb => Math.Max(0, Math.Round(RequiredGb - AvailableGb, 1));
    public StorageHealth Status { get; set; } = StorageHealth.Unavailable;
    public string Message { get; set; } = "";

    /// <summary>Ready or Low both allow proceeding; Insufficient/Unavailable do not.</summary>
    public bool CanProceed => Status is StorageHealth.Ready or StorageHealth.Low;
}

/// <summary>Result of validating a candidate workspace path before using or relocating to it.</summary>
public sealed class WorkspaceValidation
{
    public bool IsValid { get; set; }
    public bool IsWritable { get; set; }
    public string FileSystem { get; set; } = "";
    public bool PrefersNtfsOk { get; set; }
    public List<string> Warnings { get; set; } = new();
    public string? Error { get; set; }
}

/// <summary>Outcome of relocating the workspace to a new location.</summary>
public sealed class RelocationResult
{
    public bool Success { get; set; }
    public string OldPath { get; set; } = "";
    public string NewPath { get; set; } = "";
    public int FilesCopied { get; set; }
    public long BytesCopied { get; set; }
    public string Message { get; set; } = "";
}
