using Wmbe.Core.Classification;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Module C — Windows Service Analyzer. Enumerates live services with dependencies and the
/// backing executable/DLL, then attaches a conservative, evidence-based recommendation via
/// <see cref="ServiceClassifier"/>. Never disables anything.
/// </summary>
public sealed class ServiceEngine
{
    private readonly PowerShellRunner _ps;
    private readonly IActivityLog _log;

    public ServiceEngine(PowerShellRunner ps, IActivityLog log)
    {
        _ps = ps;
        _log = log;
    }

    private sealed class ServiceDto
    {
        public string? Name { get; set; }
        public string? DisplayName { get; set; }
        public string? Description { get; set; }
        public string? StartMode { get; set; }
        public string? State { get; set; }
        public string? PathName { get; set; }
        public string? ServiceType { get; set; }
        public string? ServiceDll { get; set; }
        public List<string>? DependsOn { get; set; }
        public List<string>? Dependents { get; set; }
    }

    public async Task<List<ServiceInfo>> GetServicesAsync(CancellationToken ct = default)
    {
        _log.Info("Services", "Enumerating live services with dependencies…");

        const string pipeline = """
            $cimMap = @{}
            Get-CimInstance Win32_Service | ForEach-Object { $cimMap[$_.Name] = $_ }
            Get-Service | ForEach-Object {
                $c = $cimMap[$_.Name]
                $dll = $null
                try { $dll = (Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\$($_.Name)\Parameters" -Name ServiceDll -ErrorAction SilentlyContinue).ServiceDll } catch {}
                [pscustomobject]@{
                    Name        = $_.Name
                    DisplayName = $_.DisplayName
                    Description = if ($c) { $c.Description } else { $null }
                    StartMode   = if ($c) { $c.StartMode } else { $_.StartType.ToString() }
                    State       = $_.Status.ToString()
                    PathName    = if ($c) { $c.PathName } else { $null }
                    ServiceType = if ($c) { $c.ServiceType } else { $null }
                    ServiceDll  = $dll
                    DependsOn   = @($_.ServicesDependedOn | ForEach-Object { $_.Name })
                    Dependents  = @($_.DependentServices  | ForEach-Object { $_.Name })
                }
            }
            """;

        var dtos = await _ps.QueryListAsync<ServiceDto>(pipeline, depth: 4, timeout: TimeSpan.FromMinutes(3), ct: ct)
            .ConfigureAwait(false);

        var list = dtos.Select(d =>
        {
            var name = d.Name ?? "(unknown)";
            var (hw, action, risk, reason) = ServiceClassifier.Classify(name);
            return new ServiceInfo
            {
                Name = name,
                DisplayName = d.DisplayName ?? name,
                Description = d.Description,
                StartType = d.StartMode ?? "",
                State = d.State ?? "",
                ExecutablePath = d.PathName,
                ServiceType = d.ServiceType,
                AssociatedDlls = d.ServiceDll is { Length: > 0 } ? new List<string> { d.ServiceDll } : new(),
                Dependencies = d.DependsOn ?? new(),
                Dependents = d.Dependents ?? new(),
                HardwareRelated = hw,
                Recommendation = action,
                RecommendationReason = reason,
                Risk = risk,
            };
        }).OrderBy(s => s.DisplayName).ToList();

        _log.Info("Services", $"{list.Count} services; preserve={list.Count(s => s.Recommendation == RecommendationAction.Preserve)}, " +
                              $"test-disable candidates={list.Count(s => s.Recommendation == RecommendationAction.DisableUnderTesting)}.");
        return list;
    }
}
