using System.Text.RegularExpressions;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Advisory check of a Full Flash Update against a target Lumia model (roadmap Stage B3). It extracts
/// the Qualcomm SoC platform token from the FFU manifest's platform IDs (e.g. "MSM8994" inside
/// "Microsoft.MSM8994.P6211") and compares it with the catalogued model's <see cref="LumiaModelDescriptor.SocPlatform"/>.
/// Pure and read-only. It is a guard to show before any future flash — it never flashes and never
/// claims compatibility it cannot substantiate (no platform token ⇒ Unknown, not a guess).
/// </summary>
public static class FfuCompatibilityChecker
{
    // Qualcomm SoC tokens as they appear in Lumia platform ids / package names.
    private static readonly Regex SocToken =
        new(@"\b((?:MSM|APQ|SDM|QSD|SM)\d{3,5})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Checks an FFU against a catalogued model id.</summary>
    public static FfuCompatibilityResult Check(FfuInfo ffu, LumiaModelId targetId)
    {
        var target = LumiaModelCatalog.ById(targetId);
        return target is null
            ? new FfuCompatibilityResult { Result = FfuCompatibility.Unknown, Reasons = new[] { "No target model selected." } }
            : Check(ffu, target);
    }

    /// <summary>Checks an FFU against a catalogued model descriptor.</summary>
    public static FfuCompatibilityResult Check(FfuInfo ffu, LumiaModelDescriptor target)
    {
        var reasons = new List<string>();

        if (ffu is null || !ffu.IsFfu)
            return new FfuCompatibilityResult
            {
                Result = FfuCompatibility.Unknown,
                CheckedAgainst = target,
                Reasons = new[] { "Not a valid FFU, or the file has not been inspected yet." }
            };

        var soc = ExtractSocPlatform(ffu.PlatformIds);
        if (soc is null)
            return new FfuCompatibilityResult
            {
                Result = FfuCompatibility.Unknown,
                CheckedAgainst = target,
                Reasons = new[] { "The FFU manifest carries no recognizable SoC platform token (e.g. MSM8994)." }
            };

        var ffuModel = LumiaModelCatalog.BySocPlatform(soc);
        bool match = LumiaModelCatalog.Normalize(soc) == LumiaModelCatalog.Normalize(target.SocPlatform);

        reasons.Add($"FFU SoC platform: {soc}" + (ffuModel is not null ? $" ({ffuModel.FriendlyName})" : " (not in catalogue)"));
        reasons.Add($"Target model SoC: {target.SocPlatform} ({target.FriendlyName})");
        reasons.Add(match
            ? "SoC platforms match."
            : "SoC platforms differ — this FFU is built for a different device.");

        return new FfuCompatibilityResult
        {
            Result = match ? FfuCompatibility.Compatible : FfuCompatibility.Incompatible,
            DetectedSocPlatform = soc,
            FfuTargetsModel = ffuModel,
            CheckedAgainst = target,
            Reasons = reasons
        };
    }

    /// <summary>
    /// Pulls the first Qualcomm SoC token (MSM8994, APQ8094, …) out of a set of FFU platform IDs,
    /// upper-cased. Returns null when none is present. Pure; unit-testable.
    /// </summary>
    public static string? ExtractSocPlatform(IEnumerable<string>? platformIds)
    {
        if (platformIds is null) return null;
        foreach (var id in platformIds)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            var m = SocToken.Match(id);
            if (m.Success) return m.Groups[1].Value.ToUpperInvariant();
        }
        return null;
    }
}
