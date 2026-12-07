using System.Diagnostics;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Module D — Windows Process Analyzer. Live snapshot of running processes with memory, CPU,
/// thread count, image path and associated services. Never terminates processes.
/// </summary>
public sealed class ProcessEngine
{
    private readonly PowerShellRunner _ps;
    private readonly IActivityLog _log;

    public ProcessEngine(PowerShellRunner ps, IActivityLog log)
    {
        _ps = ps;
        _log = log;
    }

    private sealed class SvcPidDto { public int ProcessId { get; set; } public string? Name { get; set; } }

    /// <summary>
    /// Takes a process snapshot. CPU% is measured over <paramref name="sampleMs"/> by diffing
    /// total processor time, normalized by logical CPU count.
    /// </summary>
    public async Task<List<ProcessInfo>> SnapshotAsync(int sampleMs = 500, CancellationToken ct = default)
    {
        _log.Debug("Processes", $"Taking process snapshot (CPU sample {sampleMs} ms)…");

        var pidToServices = await GetServicePidMapAsync(ct).ConfigureAwait(false);

        var cpuCount = Math.Max(1, Environment.ProcessorCount);
        var t0 = DateTime.UtcNow;
        var first = new Dictionary<int, TimeSpan>();
        foreach (var p in Process.GetProcesses())
        {
            try { first[p.Id] = p.TotalProcessorTime; } catch { /* access denied */ }
            finally { p.Dispose(); }
        }

        await Task.Delay(sampleMs, ct).ConfigureAwait(false);

        var elapsed = (DateTime.UtcNow - t0).TotalMilliseconds;
        var list = new List<ProcessInfo>();

        foreach (var p in Process.GetProcesses())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                double cpu = 0;
                if (first.TryGetValue(p.Id, out var prev))
                {
                    try
                    {
                        var now = p.TotalProcessorTime;
                        var deltaMs = (now - prev).TotalMilliseconds;
                        cpu = Math.Clamp(deltaMs / (elapsed * cpuCount) * 100.0, 0, 100);
                    }
                    catch { /* ignore */ }
                }

                string? path = null;
                string arch = "Unknown";
                try
                {
                    path = p.MainModule?.FileName;
                    if (path is not null)
                        arch = path.Contains(@"\SysWOW64\", StringComparison.OrdinalIgnoreCase) ? "x86" : Platform.OsArchitecture;
                }
                catch { /* protected/system/cross-bitness process */ }

                int session = -1;
                try { session = p.SessionId; } catch { }

                list.Add(new ProcessInfo
                {
                    Pid = p.Id,
                    Name = p.ProcessName,
                    WorkingSetBytes = SafeWorkingSet(p),
                    CpuPercent = Math.Round(cpu, 1),
                    ExecutablePath = path,
                    Architecture = arch,
                    ThreadCount = SafeThreads(p),
                    IsSystem = session == 0,
                    AssociatedServices = pidToServices.TryGetValue(p.Id, out var svcs) ? svcs : new(),
                });
            }
            catch { /* process exited during enumeration */ }
            finally { p.Dispose(); }
        }

        var ordered = list.OrderByDescending(x => x.WorkingSetBytes).ToList();
        _log.Info("Processes", $"Snapshot: {ordered.Count} processes, total working set {ordered.Sum(x => x.WorkingSetBytes) / 1024.0 / 1024.0:N0} MB.");
        return ordered;
    }

    private async Task<Dictionary<int, List<string>>> GetServicePidMapAsync(CancellationToken ct)
    {
        var map = new Dictionary<int, List<string>>();
        try
        {
            var dtos = await _ps.QueryListAsync<SvcPidDto>(
                "Get-CimInstance Win32_Service | Where-Object { $_.ProcessId -gt 0 } | Select-Object ProcessId,Name",
                depth: 2, ct: ct).ConfigureAwait(false);
            foreach (var d in dtos)
            {
                if (d.Name is null) continue;
                if (!map.TryGetValue(d.ProcessId, out var l)) map[d.ProcessId] = l = new();
                l.Add(d.Name);
            }
        }
        catch (Exception ex)
        {
            _log.Warn("Processes", $"Service/PID map unavailable: {ex.Message}");
        }
        return map;
    }

    private static long SafeWorkingSet(Process p) { try { return p.WorkingSet64; } catch { return 0; } }
    private static int SafeThreads(Process p) { try { return p.Threads.Count; } catch { return 0; } }
}
