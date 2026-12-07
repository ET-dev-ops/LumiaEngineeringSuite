using Microsoft.Win32;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;

namespace Wmbe.Core.Engines;

/// <summary>A reviewable, reversible registry change proposal (Module G). Never auto-applied.</summary>
public sealed class RegistryChangeProposal
{
    public string KeyPath { get; set; } = "";
    public string ValueName { get; set; } = "";
    public string ValueKind { get; set; } = "REG_DWORD";
    public string? CurrentValue { get; set; }
    public string ProposedValue { get; set; } = "";
    public string Purpose { get; set; } = "";
    public string RollbackProcedure { get; set; } = "";
    public bool Experimental { get; set; }
}

/// <summary>
/// Module G — Windows Registry Analyzer. Supports offline hive load/unload/export/backup and
/// live value reads. It proposes changes with purpose + rollback but never applies them silently;
/// undocumented tweaks are always flagged <see cref="RegistryChangeProposal.Experimental"/>.
/// Offline hive operations use reg.exe and require elevation.
/// </summary>
public sealed class RegistryEngine
{
    private readonly ProcessRunner _runner;
    private readonly IActivityLog _log;

    public RegistryEngine(ProcessRunner runner, IActivityLog log)
    {
        _runner = runner;
        _log = log;
    }

    /// <summary>Loads an offline hive file under HKLM\&lt;mountKey&gt;. Requires elevation.</summary>
    public async Task LoadHiveAsync(string hiveFilePath, string mountKey, CancellationToken ct = default)
    {
        if (!File.Exists(hiveFilePath))
            throw new FileNotFoundException("Hive file not found.", hiveFilePath);
        RequireElevation("load an offline registry hive");

        _log.Info("Registry", $"Loading hive '{hiveFilePath}' → HKLM\\{mountKey}");
        var res = await _runner.RunAsync("reg.exe", new[] { "load", $"HKLM\\{mountKey}", hiveFilePath },
            timeout: TimeSpan.FromMinutes(2), cancellationToken: ct).ConfigureAwait(false);
        if (!res.Success)
            throw new InvalidOperationException($"reg load failed: {res.StandardError.Trim()} {res.StandardOutput.Trim()}");
    }

    /// <summary>Unloads a previously loaded offline hive.</summary>
    public async Task UnloadHiveAsync(string mountKey, CancellationToken ct = default)
    {
        RequireElevation("unload an offline registry hive");
        _log.Info("Registry", $"Unloading hive HKLM\\{mountKey}");
        var res = await _runner.RunAsync("reg.exe", new[] { "unload", $"HKLM\\{mountKey}" },
            timeout: TimeSpan.FromMinutes(2), cancellationToken: ct).ConfigureAwait(false);
        if (!res.Success)
            throw new InvalidOperationException($"reg unload failed: {res.StandardError.Trim()}");
    }

    /// <summary>Exports a registry key tree to a .reg file.</summary>
    public async Task ExportKeyAsync(string keyPath, string outFile, CancellationToken ct = default)
    {
        _log.Info("Registry", $"Exporting '{keyPath}' → {outFile}");
        var dir = Path.GetDirectoryName(outFile);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var res = await _runner.RunAsync("reg.exe", new[] { "export", keyPath, outFile, "/y" },
            timeout: TimeSpan.FromMinutes(2), cancellationToken: ct).ConfigureAwait(false);
        if (!res.Success)
            throw new InvalidOperationException($"reg export failed: {res.StandardError.Trim()}");
    }

    /// <summary>Backs up a hive file by copying it (originals are never modified in place).</summary>
    public Task BackupHiveAsync(string hiveFilePath, string backupPath, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(backupPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _log.Info("Registry", $"Backing up hive '{hiveFilePath}' → {backupPath}");
        File.Copy(hiveFilePath, backupPath, overwrite: false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Applies approved registry change proposals to a mounted offline image (Milestone 7).
    /// Loads the image's SOFTWARE/SYSTEM hives, applies each change with reg.exe, then unloads.
    /// Only HKLM\SOFTWARE\... and HKLM\SYSTEM\... proposals are applied; others are skipped (never
    /// guessed). Requires elevation. Returns the number of changes applied.
    /// </summary>
    public async Task<int> ApplyOfflineChangesAsync(string mountDir, IReadOnlyList<RegistryChangeProposal> proposals, CancellationToken ct = default)
    {
        RequireElevation("apply offline registry changes");
        if (proposals.Count == 0) return 0;

        var (softwareHive, systemHive) = Servicing.OfflineHivePaths(mountDir);
        var loadedSoftware = false;
        var loadedSystem = false;
        var applied = 0;
        try
        {
            if (Servicing.TargetsSoftware(proposals))
            {
                await LoadHiveAsync(softwareHive, Servicing.SoftwareTempKey, ct).ConfigureAwait(false);
                loadedSoftware = true;
            }
            if (Servicing.TargetsSystem(proposals))
            {
                await LoadHiveAsync(systemHive, Servicing.SystemTempKey, ct).ConfigureAwait(false);
                loadedSystem = true;
            }

            foreach (var p in proposals)
            {
                ct.ThrowIfCancellationRequested();
                var translated = Servicing.TranslateOfflineKey(p.KeyPath);
                if (translated is null)
                {
                    _log.Warn("Registry", $"Skipped unsupported offline key: {p.KeyPath}");
                    continue;
                }
                var data = Servicing.ParseProposedValue(p.ProposedValue);
                var args = Servicing.RegAddArgs(translated, p.ValueName, p.ValueKind, data);
                var res = await _runner.RunAsync("reg.exe", args, timeout: TimeSpan.FromMinutes(1), cancellationToken: ct).ConfigureAwait(false);
                if (res.Success)
                {
                    applied++;
                    _log.Info("Registry", $"Applied offline: {p.KeyPath}\\{p.ValueName} = {data}");
                }
                else
                {
                    _log.Warn("Registry", $"Offline reg add failed for {p.KeyPath}\\{p.ValueName}: {res.StandardError.Trim()}");
                }
            }
        }
        finally
        {
            if (loadedSoftware) try { await UnloadHiveAsync(Servicing.SoftwareTempKey, ct).ConfigureAwait(false); } catch (Exception ex) { _log.Warn("Registry", $"Unload SOFTWARE failed: {ex.Message}"); }
            if (loadedSystem) try { await UnloadHiveAsync(Servicing.SystemTempKey, ct).ConfigureAwait(false); } catch (Exception ex) { _log.Warn("Registry", $"Unload SYSTEM failed: {ex.Message}"); }
        }
        return applied;
    }

    /// <summary>Reads a live registry value (read-only).</summary>
    public object? ReadLiveValue(string hive, string subKey, string valueName)
    {
        using var root = hive.ToUpperInvariant() switch
        {
            "HKLM" or "HKEY_LOCAL_MACHINE" => Registry.LocalMachine,
            "HKCU" or "HKEY_CURRENT_USER" => Registry.CurrentUser,
            "HKCR" or "HKEY_CLASSES_ROOT" => Registry.ClassesRoot,
            "HKU" or "HKEY_USERS" => Registry.Users,
            _ => throw new ArgumentException($"Unknown hive '{hive}'.", nameof(hive))
        };
        using var key = root.OpenSubKey(subKey);
        return key?.GetValue(valueName);
    }

    private static void RequireElevation(string action)
    {
        if (!Platform.IsElevated())
            throw new UnauthorizedAccessException($"Administrator rights are required to {action}. Relaunch WMBE elevated.");
    }
}
