using Wmbe.Core.Models;

namespace Wmbe.Core.Profiles;

/// <summary>
/// Built-in optimization/service profiles (Modules C &amp; F). Profiles are descriptive rule-sets
/// that bound which categories and risk levels the optimization engine may flag. They never
/// apply changes by themselves. Profiles are configurable (clone and edit at runtime).
/// </summary>
public static class ProfileCatalog
{
    public static IReadOnlyList<OptimizationProfile> BuiltIn { get; } = new[]
    {
        Standard(), Lightweight(), Mobile(), Continuum(), Diagnostic()
    };

    public static OptimizationProfile Get(ProfileKind kind) =>
        BuiltIn.First(p => p.Kind == kind);

    public static OptimizationProfile Standard() => new()
    {
        Kind = ProfileKind.Standard,
        Name = "Windows 11 Standard",
        Description = "Preserve normal Windows functionality. No removal recommendations beyond obvious retail/demo noise.",
        TargetCategories = new() { },
        MaxRecommendedRisk = RiskLevel.Low,
        Priorities = new() { "Stability", "Full desktop functionality" },
        Preserve = new() { "All services", "All provisioned apps" },
    };

    public static OptimizationProfile Lightweight() => new()
    {
        Kind = ProfileKind.Lightweight,
        Name = "Windows 11 Lightweight",
        Description = "Reduce unnecessary consumer apps and background activity while keeping the full desktop usable.",
        TargetCategories = new() { ComponentCategory.Optional, ComponentCategory.Legacy },
        MaxRecommendedRisk = RiskLevel.Low,
        Priorities = new() { "Lower background activity", "Fewer preinstalled apps", "Reduced telemetry" },
        Preserve = new() { "Hardware services", "Security services", "Application platform" },
    };

    public static OptimizationProfile Mobile() => new()
    {
        Kind = ProfileKind.Mobile,
        Name = "Windows 11 Mobile",
        Description = "Optimize for smartphone hardware (Lumia 950 XL): low RAM, low idle CPU, battery efficiency, touch-first.",
        TargetCategories = new() { ComponentCategory.Optional, ComponentCategory.Legacy, ComponentCategory.DesktopExperience },
        MaxRecommendedRisk = RiskLevel.Medium,
        Priorities = new()
        {
            "Low RAM consumption", "Low idle CPU", "Reduced background activity",
            "Battery efficiency", "Fast boot", "Touchscreen functionality", "Native ARM64 app compatibility"
        },
        Preserve = new()
        {
            "Cellular/phone services", "Radio (Wi-Fi/Bluetooth) services",
            "Display/audio/sensor services", "Security services", "Application platform (Store/WinUI runtimes)"
        },
    };

    public static OptimizationProfile Continuum() => new()
    {
        Kind = ProfileKind.Continuum,
        Name = "Windows 11 Continuum",
        Description = "Optimize for switching between mobile and an external-display desktop experience.",
        TargetCategories = new() { ComponentCategory.Optional, ComponentCategory.Legacy },
        MaxRecommendedRisk = RiskLevel.Low,
        Priorities = new() { "Window management", "Keyboard & mouse", "External display", "Desktop app compatibility" },
        Preserve = new()
        {
            "Window/desktop shell", "Input services", "Display/graphics services",
            "Desktop application compatibility", "Application platform"
        },
    };

    public static OptimizationProfile Diagnostic() => new()
    {
        Kind = ProfileKind.Diagnostic,
        Name = "Diagnostic Mode",
        Description = "Analysis-only profile: recommend nothing, surface everything for investigation.",
        TargetCategories = new() { },
        MaxRecommendedRisk = RiskLevel.Unknown,
        Priorities = new() { "Maximum visibility", "No changes" },
        Preserve = new() { "Everything" },
    };
}
