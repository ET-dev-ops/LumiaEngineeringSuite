namespace Wmbe.Core.Models;

/// <summary>Whether an FFU firmware package matches a target Lumia model.</summary>
public enum FfuCompatibility
{
    /// <summary>Not enough information to decide (no platform token in the FFU, or not an FFU).</summary>
    Unknown = 0,
    /// <summary>The FFU's SoC platform matches the target model.</summary>
    Compatible,
    /// <summary>The FFU targets a different SoC/model — flashing it would be wrong.</summary>
    Incompatible
}

/// <summary>
/// Result of checking a Full Flash Update against a target device model. Read-only and advisory:
/// it compares the SoC platform token carried in the FFU manifest (e.g. "MSM8994" inside
/// "Microsoft.MSM8994.P6211") against the catalogued model's platform. It never authorises a flash;
/// it reports Unknown honestly when the FFU carries no usable identifier rather than guessing.
/// </summary>
public sealed class FfuCompatibilityResult
{
    public FfuCompatibility Result { get; init; } = FfuCompatibility.Unknown;

    /// <summary>The SoC platform token detected in the FFU (e.g. "MSM8994"), or null.</summary>
    public string? DetectedSocPlatform { get; init; }

    /// <summary>The catalogued model the FFU appears to target (reverse-looked-up from its SoC), if any.</summary>
    public LumiaModelDescriptor? FfuTargetsModel { get; init; }

    /// <summary>The model the FFU was checked against.</summary>
    public LumiaModelDescriptor? CheckedAgainst { get; init; }

    public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();

    public bool IsCompatible => Result == FfuCompatibility.Compatible;

    public string Summary => Result switch
    {
        FfuCompatibility.Compatible =>
            $"Compatible with {CheckedAgainst?.FriendlyName} (SoC {DetectedSocPlatform}).",
        FfuCompatibility.Incompatible =>
            $"NOT compatible with {CheckedAgainst?.FriendlyName}: FFU targets {DetectedSocPlatform}"
            + (FfuTargetsModel is not null ? $" ({FfuTargetsModel.FriendlyName})." : "."),
        _ => "Compatibility unknown — the FFU carries no recognizable platform identifier."
    };
}
