using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Decision logic for the boot-configuration stage — the stage that silently fails in the diagnosed
/// WOA bug (bcdboot exit 193, no BCD written, yet "Deployment successful" is printed). This type
/// interprets the bcdboot exit code and, crucially, validates that the EFI System Partition actually
/// received the boot files. Deployment success is defined by this validation, not by an exit code,
/// so a deployment can never be reported successful when the boot files are missing. Pure and
/// unit-testable.
/// </summary>
public static class BootConfigAnalyzer
{
    // Relative paths (from the ESP root) required for an ARM64 UEFI boot.
    public const string BcdPath = @"EFI\Microsoft\Boot\BCD";
    public const string BootmgfwPath = @"EFI\Microsoft\Boot\bootmgfw.efi";
    public const string FallbackLoaderPath = @"EFI\Boot\bootaa64.efi";

    /// <summary>Maps a raw bcdboot exit code to a boot-config result. 193 = ERROR_BAD_EXE_FORMAT
    /// (host/target architecture mismatch), the specific failure seen on the Lumia deployments.</summary>
    public static BootConfigResult InterpretExitCode(int exitCode) => exitCode switch
    {
        0 => BootConfigResult.Ok,
        193 => BootConfigResult.FailedBadExeFormat,
        _ => BootConfigResult.FailedOther
    };

    /// <summary>
    /// Validates the files present on the ESP. Boot config is complete only when the BCD store exists
    /// AND a boot manager is present (either the Microsoft bootmgfw.efi or the EFI\Boot\bootaa64.efi
    /// fallback loader). Returns the list of missing items for the evidence trail.
    /// </summary>
    public static (bool Ok, List<string> Missing) ValidateEsp(IEnumerable<string> espRelativePaths)
    {
        var present = new HashSet<string>(
            espRelativePaths.Select(Normalize).Where(s => s.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        var missing = new List<string>();

        bool hasBcd = present.Contains(Normalize(BcdPath));
        bool hasBootmgr = present.Contains(Normalize(BootmgfwPath)) || present.Contains(Normalize(FallbackLoaderPath));

        if (!hasBcd) missing.Add(BcdPath);
        if (!hasBootmgr) missing.Add($"{BootmgfwPath} (or {FallbackLoaderPath})");

        return (hasBcd && hasBootmgr, missing);
    }

    /// <summary>Human-readable, evidence-based explanation + remediation for a boot-config result.</summary>
    public static string Explain(BootConfigResult result) => result switch
    {
        BootConfigResult.Ok =>
            "Boot files written and verified on the ESP.",
        BootConfigResult.FailedBadExeFormat =>
            "bcdboot returned 193 (ERROR_BAD_EXE_FORMAT): the host's bcdboot could not stage ARM64 boot files. "
            + "Retry with an ARM64-matched bcdboot (from the applied image or the matching ADK), or stage the "
            + "ARM64 boot files from the image before building the BCD store.",
        BootConfigResult.MissingBootFiles =>
            "bcdboot reported success but the ESP is missing the BCD store and/or the boot manager — the device "
            + "would not boot. Treated as a failure (this is the exact false-success defect being fixed).",
        _ =>
            "bcdboot failed. The BCD store was not written; the device would not boot."
    };

    private static string Normalize(string p) =>
        (p ?? "").Replace('/', '\\').Trim().TrimStart('\\');
}
