using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Storage intelligence for the workspace system: enumerates real drives and their free space,
/// estimates how much space each image operation needs (from the actual source size, not a fixed
/// guess), and reports whether a workspace can host an operation. It never formats, deletes or
/// chooses a drive on its own — it only measures and recommends.
/// </summary>
public sealed class StorageEngine
{
    private const double Gib = 1024d * 1024d * 1024d;

    private readonly IActivityLog _log;

    public StorageEngine(IActivityLog log) => _log = log;

    // ---------------- Drive detection ----------------

    /// <summary>Enumerates all drives with their real capacity/free space/filesystem (optical skipped).</summary>
    public List<DriveCandidate> EnumerateDrives(bool includeOptical = false)
    {
        var list = new List<DriveCandidate>();
        foreach (var d in DriveInfo.GetDrives())
        {
            if (!includeOptical && d.DriveType == DriveType.CDRom) continue;
            var c = new DriveCandidate { Root = d.Name, DriveType = d.DriveType.ToString(), Kind = Classify(d.DriveType) };
            try
            {
                c.IsReady = d.IsReady;
                if (d.IsReady)
                {
                    c.VolumeLabel = string.IsNullOrWhiteSpace(d.VolumeLabel) ? null : d.VolumeLabel;
                    c.FileSystem = d.DriveFormat;
                    c.TotalGb = Math.Round(d.TotalSize / Gib, 1);
                    c.FreeGb = Math.Round(d.AvailableFreeSpace / Gib, 1);
                }
            }
            catch (Exception ex)
            {
                _log.Warn("Storage", $"Drive {d.Name} not accessible: {ex.Message}");
                c.IsReady = false;
            }
            c.DisplayName = BuildDisplayName(c);
            list.Add(c);
        }
        return list;
    }

    /// <summary>Drives that are ready and have at least <paramref name="requiredGb"/> free, largest first.</summary>
    public List<DriveCandidate> SuitableDrives(double requiredGb) =>
        EnumerateDrives()
            .Where(d => d.IsReady && d.Kind != WorkspaceStorageKind.Network && d.FreeGb >= requiredGb)
            .OrderByDescending(d => d.FreeGb)
            .ToList();

    public DriveCandidate? DriveForPath(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return null;
            return EnumerateDrives().FirstOrDefault(d => string.Equals(d.Root, root, StringComparison.OrdinalIgnoreCase));
        }
        catch { return null; }
    }

    // ---------------- Space estimation ----------------

    /// <summary>
    /// Estimates the storage an operation needs, from the real source size plus operation-specific
    /// overhead and a configurable safety margin. Full builds account for the cumulative copies a
    /// build makes (working copy + mount scratch + export + backups), not a single image.
    /// </summary>
    public double EstimateRequiredGb(ImageOperation op, long sourceBytes, double safetyMargin = 0.15)
    {
        var sourceGb = Math.Max(0, sourceBytes) / Gib;
        var (factor, overhead) = op switch
        {
            ImageOperation.ImportIso => (1.1, 1.0),
            ImageOperation.ExtractImage => (1.0, 1.0),
            ImageOperation.MountImage => (1.2, 2.0),
            ImageOperation.IntegrateDrivers => (0.15, 1.0),
            ImageOperation.ApplyOptimizations => (0.30, 1.0),
            ImageOperation.ComponentRemoval => (0.30, 1.0),
            ImageOperation.ExportImage => (1.0, 1.0),
            ImageOperation.GenerateMedia => (1.25, 1.5),
            ImageOperation.FullBuild => (3.5, 3.0),
            _ => (1.0, 1.0)
        };
        var raw = sourceGb * factor + overhead;
        return Math.Round(raw * (1 + Math.Max(0, safetyMargin)), 1);
    }

    // ---------------- Assessment ----------------

    public StorageAssessment Assess(string workspacePath, double requiredGb, int minFreeGb)
    {
        var a = new StorageAssessment { WorkspacePath = workspacePath, RequiredGb = requiredGb };
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(workspacePath));
            a.DriveRoot = root ?? "";
            if (string.IsNullOrEmpty(root)) { a.Status = StorageHealth.Unavailable; a.Message = "Workspace path has no drive root."; return a; }

            var di = new DriveInfo(root);
            if (!di.IsReady)
            {
                a.Status = StorageHealth.Unavailable;
                a.Message = $"Drive {root} is not available (disconnected or not ready).";
                return a;
            }

            a.TotalGb = Math.Round(di.TotalSize / Gib, 1);
            a.AvailableGb = Math.Round(di.AvailableFreeSpace / Gib, 1);

            if (a.AvailableGb < requiredGb)
            {
                a.Status = StorageHealth.Insufficient;
                a.Message = $"Needs ~{requiredGb:N1} GB, only {a.AvailableGb:N1} GB free on {root} (short by {a.AdditionalNeededGb:N1} GB).";
            }
            else if (a.AvailableGb - requiredGb < minFreeGb)
            {
                a.Status = StorageHealth.Low;
                a.Message = $"Enough to start (~{requiredGb:N1} GB needed, {a.AvailableGb:N1} GB free) but headroom would drop below the {minFreeGb} GB minimum.";
            }
            else
            {
                a.Status = StorageHealth.Ready;
                a.Message = $"Ready: {a.AvailableGb:N1} GB free on {root}, ~{requiredGb:N1} GB needed.";
            }
        }
        catch (Exception ex)
        {
            a.Status = StorageHealth.Unavailable;
            a.Message = $"Could not assess {workspacePath}: {ex.Message}";
            _log.Warn("Storage", a.Message);
        }
        return a;
    }

    // ---------------- Validation ----------------

    /// <summary>Validates a candidate workspace path: reachable, writable, filesystem suitability.</summary>
    public WorkspaceValidation Validate(string path)
    {
        var v = new WorkspaceValidation();
        try
        {
            if (string.IsNullOrWhiteSpace(path)) { v.Error = "No path specified."; return v; }

            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) { v.Error = "Path has no drive root."; return v; }

            var di = new DriveInfo(root);
            if (!di.IsReady) { v.Error = $"Drive {root} is not ready."; return v; }

            v.FileSystem = di.DriveFormat;
            v.PrefersNtfsOk = v.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
            if (!v.PrefersNtfsOk)
            {
                if (v.FileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase))
                    v.Warnings.Add("FAT32 limits a single file to 4 GB — most install.wim/esd files exceed this. Use an NTFS drive for image servicing.");
                else
                    v.Warnings.Add($"Filesystem is {v.FileSystem}; NTFS is recommended for WIM servicing (ACLs, hardlinks, no 4 GB file-size limit).");
            }

            // Probe writability without deleting anything the user put there.
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, ".wmbe-write-probe.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            v.IsWritable = true;
            v.IsValid = true;
        }
        catch (Exception ex)
        {
            v.Error = ex.Message;
            v.IsValid = false;
        }
        return v;
    }

    // ---------------- Helpers ----------------

    public static WorkspaceStorageKind Classify(DriveType t) => t switch
    {
        DriveType.Fixed => WorkspaceStorageKind.Internal,
        DriveType.Removable => WorkspaceStorageKind.Removable,
        DriveType.Network => WorkspaceStorageKind.Network,
        DriveType.CDRom => WorkspaceStorageKind.Optical,
        _ => WorkspaceStorageKind.Unknown
    };

    private static string BuildDisplayName(DriveCandidate c)
    {
        var letter = c.Root.TrimEnd('\\');
        var kind = c.Kind switch
        {
            WorkspaceStorageKind.Removable => "Removable",
            WorkspaceStorageKind.Network => "Network",
            WorkspaceStorageKind.Internal => "Local",
            WorkspaceStorageKind.Optical => "Optical",
            _ => c.DriveType
        };
        if (!c.IsReady) return $"{letter} — ({kind}, not ready)";
        var label = string.IsNullOrWhiteSpace(c.VolumeLabel) ? "" : $" {c.VolumeLabel}";
        return $"{letter}{label} — {kind}, {c.FreeGb:N1} GB free of {c.TotalGb:N1} GB ({c.FileSystem})";
    }
}
