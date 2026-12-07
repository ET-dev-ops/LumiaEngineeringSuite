using Wmbe.Core.Classification;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>Where a component inventory is taken from.</summary>
public sealed class AnalysisTarget
{
    public bool Online { get; init; }
    public string? ImagePath { get; init; }   // mount directory for offline analysis

    public static AnalysisTarget LiveSystem { get; } = new() { Online = true };
    public static AnalysisTarget Offline(string mountDir) => new() { Online = false, ImagePath = mountDir };

    internal string Scope => Online ? "-Online" : $"-Path {ImageEngine.Q(ImagePath!)}";
    public override string ToString() => Online ? "Live system (online)" : $"Offline image: {ImagePath}";
}

/// <summary>
/// Module B — Windows Component Analyzer. Inventories provisioned apps, optional features,
/// capabilities and packages (online or offline) and classifies each with evidence via
/// <see cref="ComponentClassifier"/>. Dependencies are only recorded where evidence exists;
/// unknowns are left UNKNOWN, never invented.
/// </summary>
public sealed class ComponentEngine
{
    private readonly PowerShellRunner _ps;
    private readonly IActivityLog _log;

    public ComponentEngine(PowerShellRunner ps, IActivityLog log)
    {
        _ps = ps;
        _log = log;
    }

    private sealed class ProvisionedDto { public string? DisplayName { get; set; } public string? PackageName { get; set; } public string? Version { get; set; } }
    private sealed class FeatureDto { public string? FeatureName { get; set; } public string? State { get; set; } }
    private sealed class CapabilityDto { public string? Name { get; set; } public string? State { get; set; } }
    private sealed class PackageDto { public string? PackageName { get; set; } public string? PackageState { get; set; } public string? ReleaseType { get; set; } }

    /// <summary>
    /// Full component inventory for the target. Each sub-query is independent and failure-isolated:
    /// one failing query (e.g. needs elevation) does not abort the rest; it is logged and skipped.
    /// </summary>
    public async Task<List<ComponentInfo>> AnalyzeAsync(AnalysisTarget target, CancellationToken ct = default)
    {
        _log.Info("Components", $"Analyzing components for {target}…");
        if (target.Online && !Platform.IsElevated())
            _log.Warn("Components", "Not elevated — online provisioned-app/package queries typically require administrator and may return nothing.");

        var result = new List<ComponentInfo>();
        result.AddRange(await Safe(() => GetProvisionedAppsAsync(target, ct), "provisioned apps"));
        result.AddRange(await Safe(() => GetOptionalFeaturesAsync(target, ct), "optional features"));
        result.AddRange(await Safe(() => GetCapabilitiesAsync(target, ct), "capabilities"));
        result.AddRange(await Safe(() => GetPackagesAsync(target, ct), "packages"));

        _log.Info("Components", $"Inventory complete: {result.Count} component(s) " +
                               $"({result.Count(c => c.Category == ComponentCategory.Unknown)} UNKNOWN).");
        return result;
    }

    public async Task<List<ComponentInfo>> GetProvisionedAppsAsync(AnalysisTarget t, CancellationToken ct = default)
    {
        var dtos = await _ps.QueryListAsync<ProvisionedDto>(
            $"Get-AppxProvisionedPackage {t.Scope} | Select-Object DisplayName,PackageName,Version",
            depth: 3, timeout: TimeSpan.FromMinutes(3), ct: ct).ConfigureAwait(false);

        return dtos.Select(d =>
        {
            var name = d.DisplayName ?? d.PackageName ?? "(unknown app)";
            var c = ComponentClassifier.Classify(d.PackageName ?? name, ComponentType.ProvisionedApp);
            return new ComponentInfo
            {
                Id = d.PackageName ?? name,
                Name = name,
                Description = $"Provisioned Appx package (v{d.Version}).",
                Type = ComponentType.ProvisionedApp,
                Status = InstallStatus.Installed,
                Category = c.Category,
                RemovalRisk = c.Risk,
                Reversible = c.Reversible,
                RemovalSupported = c.Support,
                ClassificationEvidence = c.Evidence,
                EstimatedImpact = "Provisioned app (per-image). Removal affects new user profiles.",
                IsOffline = !t.Online,
            };
        }).ToList();
    }

    public async Task<List<ComponentInfo>> GetOptionalFeaturesAsync(AnalysisTarget t, CancellationToken ct = default)
    {
        var dtos = await _ps.QueryListAsync<FeatureDto>(
            $"Get-WindowsOptionalFeature {t.Scope} | Select-Object FeatureName,@{{n='State';e={{$_.State.ToString()}}}}",
            depth: 3, timeout: TimeSpan.FromMinutes(3), ct: ct).ConfigureAwait(false);

        return dtos.Select(d =>
        {
            var name = d.FeatureName ?? "(unknown feature)";
            var c = ComponentClassifier.Classify(name, ComponentType.OptionalFeature);
            return new ComponentInfo
            {
                Id = name,
                Name = name,
                Description = "Windows optional feature.",
                Type = ComponentType.OptionalFeature,
                Status = MapFeatureState(d.State),
                Category = c.Category,
                RemovalRisk = c.Risk,
                Reversible = c.Reversible,
                RemovalSupported = c.Support,
                ClassificationEvidence = c.Evidence,
                EstimatedImpact = "Optional feature; can be enabled/disabled via DISM.",
                IsOffline = !t.Online,
            };
        }).ToList();
    }

    public async Task<List<ComponentInfo>> GetCapabilitiesAsync(AnalysisTarget t, CancellationToken ct = default)
    {
        var dtos = await _ps.QueryListAsync<CapabilityDto>(
            $"Get-WindowsCapability {t.Scope} | Select-Object Name,@{{n='State';e={{$_.State.ToString()}}}}",
            depth: 3, timeout: TimeSpan.FromMinutes(3), ct: ct).ConfigureAwait(false);

        return dtos.Select(d =>
        {
            var name = d.Name ?? "(unknown capability)";
            var c = ComponentClassifier.Classify(name, ComponentType.Capability);
            return new ComponentInfo
            {
                Id = name,
                Name = name,
                Description = "Windows capability (Feature on Demand).",
                Type = ComponentType.Capability,
                Status = MapCapabilityState(d.State),
                Category = c.Category,
                RemovalRisk = c.Risk,
                Reversible = c.Reversible,
                RemovalSupported = c.Support,
                ClassificationEvidence = c.Evidence,
                EstimatedImpact = "Capability; removable/addable via DISM FoD.",
                IsOffline = !t.Online,
            };
        }).ToList();
    }

    public async Task<List<ComponentInfo>> GetPackagesAsync(AnalysisTarget t, CancellationToken ct = default)
    {
        var dtos = await _ps.QueryListAsync<PackageDto>(
            $"Get-WindowsPackage {t.Scope} | Select-Object PackageName,@{{n='PackageState';e={{$_.PackageState.ToString()}}}},@{{n='ReleaseType';e={{$_.ReleaseType.ToString()}}}}",
            depth: 3, timeout: TimeSpan.FromMinutes(5), ct: ct).ConfigureAwait(false);

        return dtos.Select(d =>
        {
            var name = d.PackageName ?? "(unknown package)";
            var c = ComponentClassifier.Classify(name, ComponentType.Package);
            return new ComponentInfo
            {
                Id = name,
                Name = name,
                Description = $"Windows package (ReleaseType: {d.ReleaseType}).",
                Type = ComponentType.Package,
                Status = MapPackageState(d.PackageState),
                Category = c.Category,
                RemovalRisk = c.Risk,
                Reversible = c.Reversible,
                RemovalSupported = c.Support,
                ClassificationEvidence = c.Evidence,
                EstimatedImpact = "OS package. Packages are frequently load-bearing.",
                IsOffline = !t.Online,
            };
        }).ToList();
    }

    // ---------------- Offline servicing (Milestone 7) ----------------
    // These modify a MOUNTED offline image. They require elevation and are only invoked by the
    // build pipeline on a working copy — never against the live system or an original source.

    /// <summary>Applies an approved component recommendation to a mounted image. Returns false if the recommendation is not an offline component action.</summary>
    public async Task<bool> ApplyRecommendationAsync(string mountDir, OptimizationRecommendation rec, CancellationToken ct = default, string? scratchDir = null)
    {
        var cmd = Servicing.RecommendationToCommand(mountDir, rec);
        if (cmd is null) return false;
        await RunServicingAsync(cmd, $"{rec.Category} '{rec.TargetName}'", ct, scratchDir).ConfigureAwait(false);
        return true;
    }

    public Task RemoveProvisionedAppAsync(string mountDir, string packageName, CancellationToken ct = default, string? scratchDir = null)
        => RunServicingAsync(Servicing.RemoveProvisionedAppCommand(mountDir, packageName), $"remove provisioned app '{packageName}'", ct, scratchDir);

    public Task DisableFeatureAsync(string mountDir, string featureName, CancellationToken ct = default, string? scratchDir = null)
        => RunServicingAsync(Servicing.DisableFeatureCommand(mountDir, featureName), $"disable feature '{featureName}'", ct, scratchDir);

    public Task RemoveCapabilityAsync(string mountDir, string capabilityName, CancellationToken ct = default, string? scratchDir = null)
        => RunServicingAsync(Servicing.RemoveCapabilityCommand(mountDir, capabilityName), $"remove capability '{capabilityName}'", ct, scratchDir);

    private async Task RunServicingAsync(string pipeline, string what, CancellationToken ct, string? scratchDir = null)
    {
        if (!Platform.IsElevated())
            throw new UnauthorizedAccessException($"Administrator rights are required to {what}.");
        _log.Info("Components", $"Servicing: {what}…");
        var res = await _ps.RunRawAsync($"$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; {pipeline}",
            timeout: TimeSpan.FromMinutes(15), ct: ct, tempDir: scratchDir).ConfigureAwait(false);
        if (!res.Success)
            throw new InvalidOperationException($"Failed to {what}: {PowerShellException.ExtractError(res.StandardError)}");
    }

    private async Task<List<ComponentInfo>> Safe(Func<Task<List<ComponentInfo>>> op, string what)
    {
        try { return await op().ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.Warn("Components", $"Skipped {what}: {ex.Message}");
            return new List<ComponentInfo>();
        }
    }

    private static InstallStatus MapFeatureState(string? s) => s switch
    {
        "Enabled" => InstallStatus.Enabled,
        "Disabled" => InstallStatus.Disabled,
        "DisabledWithPayloadRemoved" => InstallStatus.DisabledWithPayloadRemoved,
        _ => InstallStatus.Unknown
    };

    private static InstallStatus MapCapabilityState(string? s) => s switch
    {
        "Installed" => InstallStatus.Installed,
        "NotPresent" => InstallStatus.NotInstalled,
        "Staged" => InstallStatus.Staged,
        _ => InstallStatus.Unknown
    };

    private static InstallStatus MapPackageState(string? s) => s switch
    {
        "Installed" => InstallStatus.Installed,
        "Staged" => InstallStatus.Staged,
        "Superseded" => InstallStatus.PartiallyInstalled,
        _ => InstallStatus.Unknown
    };
}
