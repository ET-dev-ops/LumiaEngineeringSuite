using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>WIM export compression types (Export-WindowsImage -CompressionType).</summary>
public enum CompressionType { Max, Fast, None }

/// <summary>
/// Pure builders for the offline-servicing commands used by <see cref="BuildEngine"/>. They are
/// side-effect free so the exact DISM/PowerShell/reg invocations can be unit-tested without
/// mounting or modifying any image. The engines execute the strings these produce.
/// </summary>
public static class Servicing
{
    private static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    // ---------- DISM PowerShell pipelines (offline, -Path a mount directory) ----------

    public static string RemoveProvisionedAppCommand(string mountDir, string packageName)
        => $"Remove-AppxProvisionedPackage -Path {Q(mountDir)} -PackageName {Q(packageName)}";

    public static string DisableFeatureCommand(string mountDir, string featureName, bool removePayload = false)
        => $"Disable-WindowsOptionalFeature -Path {Q(mountDir)} -FeatureName {Q(featureName)} -NoRestart"
           + (removePayload ? " -Remove" : "");

    public static string EnableFeatureCommand(string mountDir, string featureName)
        => $"Enable-WindowsOptionalFeature -Path {Q(mountDir)} -FeatureName {Q(featureName)} -NoRestart -All";

    public static string RemoveCapabilityCommand(string mountDir, string capabilityName)
        => $"Remove-WindowsCapability -Path {Q(mountDir)} -Name {Q(capabilityName)}";

    public static string AddDriverCommand(string mountDir, string driverPath, bool recurse, bool forceUnsigned, string? scratchDir = null)
        => $"Add-WindowsDriver -Path {Q(mountDir)} -Driver {Q(driverPath)}"
           + (recurse ? " -Recurse" : "")
           + (forceUnsigned ? " -ForceUnsigned" : "")
           + Scratch(scratchDir);

    public static string ExportImageCommand(string sourceImagePath, int sourceIndex, string destinationImagePath, CompressionType compression, string? scratchDir = null)
        => $"Export-WindowsImage -SourceImagePath {Q(sourceImagePath)} -SourceIndex {sourceIndex} "
           + $"-DestinationImagePath {Q(destinationImagePath)} -CompressionType {compression}"
           + Scratch(scratchDir);

    /// <summary>Appends ' -ScratchDirectory ...' when a scratch directory is supplied (kept on the workspace drive).</summary>
    public static string Scratch(string? scratchDir)
        => string.IsNullOrWhiteSpace(scratchDir) ? "" : $" -ScratchDirectory {Q(scratchDir)}";

    /// <summary>Builds the servicing command for an approved recommendation, or null if it is not an offline-applicable action.</summary>
    public static string? RecommendationToCommand(string mountDir, OptimizationRecommendation rec)
    {
        // rec.Id is prefixed: "cmp:<id>" for components, "svc:<name>" for services.
        if (rec.Id.StartsWith("svc:", StringComparison.Ordinal))
            return null; // service start-type changes are applied via the offline SYSTEM hive, not DISM

        return rec.Category switch
        {
            nameof(ComponentType.ProvisionedApp) => RemoveProvisionedAppCommand(mountDir, rec.TargetName),
            nameof(ComponentType.OptionalFeature) => DisableFeatureCommand(mountDir, rec.TargetName),
            nameof(ComponentType.Capability) => RemoveCapabilityCommand(mountDir, rec.TargetName),
            _ => null
        };
    }

    // ---------- Offline registry (reg.exe) ----------

    /// <summary>Offline hive file paths inside a mounted image.</summary>
    public static (string software, string system) OfflineHivePaths(string mountDir) => (
        Path.Combine(mountDir, "Windows", "System32", "config", "SOFTWARE"),
        Path.Combine(mountDir, "Windows", "System32", "config", "SYSTEM"));

    public const string SoftwareTempKey = "WMBE_OFFLINE_SOFTWARE";
    public const string SystemTempKey = "WMBE_OFFLINE_SYSTEM";

    /// <summary>
    /// Rewrites a live-registry key path onto a loaded offline hive. Supports HKLM\SOFTWARE\... and
    /// HKLM\SYSTEM\... Returns null for any other root (we never guess).
    /// </summary>
    public static string? TranslateOfflineKey(string keyPath)
    {
        var k = keyPath.Replace('/', '\\').Trim();
        if (k.StartsWith(@"HKLM\SOFTWARE", StringComparison.OrdinalIgnoreCase))
            return @"HKLM\" + SoftwareTempKey + k["HKLM\\SOFTWARE".Length..];
        if (k.StartsWith(@"HKLM\SYSTEM", StringComparison.OrdinalIgnoreCase))
            return @"HKLM\" + SystemTempKey + k["HKLM\\SYSTEM".Length..];
        return null;
    }

    /// <summary>Returns true if any proposal targets the given live hive root.</summary>
    public static bool TargetsSoftware(IEnumerable<RegistryChangeProposal> props)
        => props.Any(p => p.KeyPath.StartsWith(@"HKLM\SOFTWARE", StringComparison.OrdinalIgnoreCase));

    public static bool TargetsSystem(IEnumerable<RegistryChangeProposal> props)
        => props.Any(p => p.KeyPath.StartsWith(@"HKLM\SYSTEM", StringComparison.OrdinalIgnoreCase));

    /// <summary>Extracts the applicable value token from an annotated proposed value, e.g. "0 (Security)" → "0".</summary>
    public static string ParseProposedValue(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var token = raw.Trim();
        var cut = token.IndexOfAny(new[] { ' ', '(' });
        if (cut > 0) token = token[..cut];
        return token.Trim();
    }

    /// <summary>Builds the reg.exe argument list to add a value to a (translated) offline key.</summary>
    public static IReadOnlyList<string> RegAddArgs(string translatedKey, string valueName, string valueKind, string data)
        => new[] { "add", translatedKey, "/v", valueName, "/t", string.IsNullOrWhiteSpace(valueKind) ? "REG_DWORD" : valueKind, "/d", data, "/f" };
}
