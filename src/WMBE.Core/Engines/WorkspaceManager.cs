using System.Text.Json;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Owns the active workspace: its JSON configuration (persisted independently of the install
/// directory and of any drive letter), its on-disk <see cref="WorkspaceLayout"/>, space assessment
/// (via <see cref="StorageEngine"/>), and relocation. It never deletes the old workspace on its own
/// and never formats a drive; the caller decides what to clean up.
/// </summary>
public sealed class WorkspaceManager
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly StorageEngine _storage;
    private readonly IActivityLog _log;
    private readonly string _configPath;
    private WorkspaceConfig _config;

    public WorkspaceManager(StorageEngine storage, IActivityLog log, string configPath, string defaultLocation)
    {
        _storage = storage;
        _log = log;
        _configPath = configPath;
        _config = Load(defaultLocation);
    }

    public WorkspaceConfig Config => _config;
    public string Location => _config.Location;
    public WorkspaceLayout Layout => new(_config.Location);

    /// <summary>Ensures the standard subfolder layout exists at the current location.</summary>
    public void EnsureLayout()
    {
        try { Layout.EnsureAll(); }
        catch (Exception ex) { _log.Warn("Workspace", $"Could not create workspace layout at {Location}: {ex.Message}"); }
    }

    /// <summary>Points the workspace at a new location and persists it. Does not move existing files.</summary>
    public void SetLocation(string path, bool ensureLayout = true)
    {
        _config.Location = path;
        _config.StorageType = ClassifyType(path);
        if (ensureLayout) EnsureLayout();
        Save();
        _log.Info("Workspace", $"Workspace location set to '{path}' ({_config.StorageType}).");
    }

    /// <summary>Mutates and persists the configuration (minimum free space, preserve sources, etc.).</summary>
    public void UpdateConfig(Action<WorkspaceConfig> mutate)
    {
        mutate(_config);
        Save();
    }

    /// <summary>Seeds the location from a legacy value only if no JSON config exists yet (migration).</summary>
    public void SeedIfUnset(string? legacyLocation)
    {
        if (File.Exists(_configPath)) return;
        if (!string.IsNullOrWhiteSpace(legacyLocation)) _config.Location = legacyLocation!;
        _config.StorageType = ClassifyType(_config.Location);
        Save();
    }

    public WorkspaceValidation Validate(string path) => _storage.Validate(path);

    public StorageAssessment Assess(ImageOperation op, long sourceBytes) =>
        _storage.Assess(_config.Location, _storage.EstimateRequiredGb(op, sourceBytes), _config.MinimumFreeSpaceGB);

    public StorageAssessment AssessFree() =>
        _storage.Assess(_config.Location, 0, _config.MinimumFreeSpaceGB);

    /// <summary>True when the current workspace drive is reachable right now (external-drive safe).</summary>
    public bool IsAvailable()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_config.Location));
            return !string.IsNullOrEmpty(root) && new DriveInfo(root).IsReady;
        }
        catch { return false; }
    }

    // ---------------- Relocation ----------------

    /// <summary>
    /// Relocates the workspace to <paramref name="newPath"/>. Validates the destination, optionally
    /// copies existing workspace files, verifies the copy, then updates the persisted location. The
    /// original workspace is left intact — the caller asks the user before removing it. Database path
    /// references are updated by the caller (Core does not depend on the data layer).
    /// </summary>
    public async Task<RelocationResult> RelocateAsync(string newPath, bool copyExisting, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var result = new RelocationResult { OldPath = _config.Location, NewPath = newPath };
        var oldPath = _config.Location;

        if (string.Equals(Path.GetFullPath(oldPath), Path.GetFullPath(newPath), StringComparison.OrdinalIgnoreCase))
        {
            result.Message = "New location is the same as the current one.";
            return result;
        }

        progress?.Report("Validating destination…");
        var val = _storage.Validate(newPath);
        if (!val.IsValid) { result.Message = $"Destination not usable: {val.Error}"; return result; }

        if (copyExisting && Directory.Exists(oldPath))
        {
            progress?.Report("Calculating files to copy…");
            var (files, bytes) = MeasureTree(oldPath);
            var destRoot = Path.GetPathRoot(Path.GetFullPath(newPath));
            try
            {
                var free = new DriveInfo(destRoot!).AvailableFreeSpace;
                if (free < bytes + 256L * 1024 * 1024)
                {
                    result.Message = $"Destination has {free / (1024.0 * 1024 * 1024):N1} GB free; the workspace needs {bytes / (1024.0 * 1024 * 1024):N1} GB to copy.";
                    return result;
                }
            }
            catch (Exception ex) { result.Message = $"Could not check destination space: {ex.Message}"; return result; }

            progress?.Report($"Copying {files} file(s)…");
            try
            {
                var (copied, copiedBytes) = await Task.Run(() => CopyTree(oldPath, newPath, ct), ct).ConfigureAwait(false);
                result.FilesCopied = copied;
                result.BytesCopied = copiedBytes;
            }
            catch (OperationCanceledException) { result.Message = "Relocation cancelled; original workspace untouched."; return result; }
            catch (Exception ex) { result.Message = $"Copy failed: {ex.Message}. Original workspace untouched."; return result; }

            progress?.Report("Verifying copied files…");
            var (vfiles, _) = MeasureTree(newPath);
            if (vfiles < files)
            {
                result.Message = $"Verification failed: expected {files} files at destination, found {vfiles}. Original workspace untouched.";
                return result;
            }
        }

        progress?.Report("Updating workspace configuration…");
        SetLocation(newPath);
        result.Success = true;
        result.Message = copyExisting
            ? $"Workspace relocated to {newPath} ({result.FilesCopied} file(s) copied). The original at {oldPath} was kept."
            : $"Workspace now points at {newPath}. Existing files at {oldPath} were not moved.";
        _log.Info("Workspace", result.Message);
        return result;
    }

    // ---------------- Config persistence ----------------

    private WorkspaceConfig Load(string defaultLocation)
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var c = JsonSerializer.Deserialize<WorkspaceConfig>(File.ReadAllText(_configPath));
                if (c is not null && !string.IsNullOrWhiteSpace(c.Location)) return c;
            }
        }
        catch (Exception ex) { _log.Warn("Workspace", $"Could not read workspace config, using default: {ex.Message}"); }
        return new WorkspaceConfig { Location = defaultLocation, StorageType = ClassifyType(defaultLocation) };
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
            File.WriteAllText(_configPath, JsonSerializer.Serialize(_config, JsonOpts));
        }
        catch (Exception ex) { _log.Error("Workspace", $"Could not save workspace config: {ex.Message}"); }
    }

    private string ClassifyType(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(root))
                return StorageEngine.Classify(new DriveInfo(root).DriveType).ToString();
        }
        catch { /* fall through */ }
        return nameof(WorkspaceStorageKind.Unknown);
    }

    private static (int files, long bytes) MeasureTree(string root)
    {
        int files = 0; long bytes = 0;
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            files++;
            try { bytes += new FileInfo(f).Length; } catch { /* ignore */ }
        }
        return (files, bytes);
    }

    private static (int files, long bytes) CopyTree(string sourceRoot, string destRoot, CancellationToken ct)
    {
        int files = 0; long bytes = 0;
        Directory.CreateDirectory(destRoot);
        foreach (var dir in Directory.EnumerateDirectories(sourceRoot, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(dir.Replace(sourceRoot, destRoot));
        }
        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var dest = file.Replace(sourceRoot, destRoot);
            File.Copy(file, dest, overwrite: true);
            files++;
            try { bytes += new FileInfo(dest).Length; } catch { /* ignore */ }
        }
        return (files, bytes);
    }
}
