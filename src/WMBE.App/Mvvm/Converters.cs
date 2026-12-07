using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Wmbe.Core.Models;

namespace Wmbe.App.Mvvm;

/// <summary>Resolves a themed brush by resource key, so colors follow the active theme.</summary>
internal static class BrushLookup
{
    public static Brush Resolve(string key, string fallbackKey = "Fg.Secondary")
    {
        var b = Application.Current?.TryFindResource(key) as Brush
             ?? Application.Current?.TryFindResource(fallbackKey) as Brush;
        return b ?? Brushes.Gray;
    }
}

public sealed class RiskToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
        => BrushLookup.Resolve("Risk." + (value is RiskLevel r ? r.ToString() : "Unknown"), "Risk.Unknown");
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

public sealed class HardwareStateToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value is HardwareState s ? s switch
        {
            HardwareState.Working => "State.Good",
            HardwareState.Partial => "State.Warn",
            HardwareState.NotWorking => "State.Bad",
            HardwareState.NotStarted => "Fg.Muted",
            _ => "Risk.Unknown"
        } : "Risk.Unknown";
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

public sealed class RecommendationToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value is RecommendationAction a ? a switch
        {
            RecommendationAction.Preserve => "Risk.Critical",
            RecommendationAction.DisableUnderTesting => "Risk.Low",
            RecommendationAction.PotentialRemovalCandidate => "Risk.Medium",
            _ => "Risk.Unknown"
        } : "Risk.Unknown";
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

public sealed class CategoryToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value is ComponentCategory cat ? cat switch
        {
            ComponentCategory.Essential or ComponentCategory.WindowsCore => "Risk.Critical",
            ComponentCategory.HardwareDependency or ComponentCategory.ApplicationPlatform => "Risk.High",
            ComponentCategory.DesktopExperience => "Risk.Medium",
            ComponentCategory.Optional or ComponentCategory.Legacy or ComponentCategory.MobileCandidate => "Risk.Low",
            _ => "Risk.Unknown"
        } : "Risk.Unknown";
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Formats a byte count as MB/GB.</summary>
public sealed class BytesConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        double bytes = value switch { long l => l, int i => i, double d => d, _ => 0 };
        if (bytes <= 0) return "—";
        if (bytes >= 1024d * 1024 * 1024) return $"{bytes / 1024 / 1024 / 1024:N1} GB";
        return $"{bytes / 1024 / 1024:N0} MB";
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>True → Collapsed (inverse of the built-in BooleanToVisibility).</summary>
public sealed class InverseBoolToVisConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
        => value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

public sealed class LogLevelToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value is Wmbe.Core.Logging.LogLevel l ? l switch
        {
            Wmbe.Core.Logging.LogLevel.Error => "State.Bad",
            Wmbe.Core.Logging.LogLevel.Warn => "State.Warn",
            Wmbe.Core.Logging.LogLevel.Info => "Fg.Secondary",
            _ => "Fg.Muted"
        } : "Fg.Muted";
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Non-empty string → Visible.</summary>
public sealed class StringToVisConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
        => string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Storage traffic-light: Ready→green, Low→amber, Insufficient→red, Unavailable→grey.</summary>
public sealed class StorageHealthToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value is StorageHealth h ? h switch
        {
            StorageHealth.Ready => "State.Good",
            StorageHealth.Low => "State.Warn",
            StorageHealth.Insufficient => "State.Bad",
            _ => "Fg.Muted"
        } : "Fg.Muted";
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>true → good (green), false → warning (amber).</summary>
public sealed class BoolToStateBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
        => BrushLookup.Resolve(value is true ? "State.Good" : "State.Warn");
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Deployment verdict → traffic-light brush.</summary>
public sealed class DeploymentVerdictToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value is DeploymentVerdict v ? v switch
        {
            DeploymentVerdict.Succeeded => "State.Good",
            DeploymentVerdict.FailedEarly => "State.Warn",
            DeploymentVerdict.Unknown => "Fg.Muted",
            _ => "State.Bad"
        } : "Fg.Muted";
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Finding severity → brush: Critical→red, Warning→amber, Info→secondary.</summary>
public sealed class FindingSeverityToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value is FindingSeverity s ? s switch
        {
            FindingSeverity.Critical => "State.Bad",
            FindingSeverity.Warning => "State.Warn",
            _ => "Fg.Secondary"
        } : "Fg.Muted";
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Pipeline-stage status string → brush: Ok→green, Failed→red, else grey.</summary>
public sealed class StageStatusToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = (value as string) switch
        {
            "Ok" => "State.Good",
            "Failed" => "State.Bad",
            _ => "Fg.Muted"
        };
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Enum ⇄ bool for radio buttons: true when the value equals the ConverterParameter.</summary>
public sealed class EnumToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
        => value is not null && p is not null && string.Equals(value.ToString(), p.ToString(), StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object? value, Type t, object? p, CultureInfo c)
        => value is true && p is not null ? Enum.Parse(t, p.ToString()!) : Binding.DoNothing;
}

/// <summary>Deployment pipeline stage status → brush.</summary>
public sealed class DeploymentStageStatusToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value is DeploymentStageStatus s ? s switch
        {
            DeploymentStageStatus.Ok => "State.Good",
            DeploymentStageStatus.Failed => "State.Bad",
            DeploymentStageStatus.Running => "Accent",
            DeploymentStageStatus.Skipped => "Fg.Muted",
            _ => "Fg.Muted"
        } : "Fg.Muted";
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Disk safety → brush: eligible→green, warning→amber, blocked/too-small/phone storage→red.</summary>
public sealed class DiskSafetyToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value is DiskSafety s ? s switch
        {
            DiskSafety.EligibleTarget => "State.Good",
            DiskSafety.EligibleWithWarning => "State.Warn",
            _ => "State.Bad"
        } : "Fg.Muted";
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Deployment outcome → brush: Succeeded/Preflighted→green, Failed/Aborted→red, else grey.</summary>
public sealed class DeploymentOutcomeToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value is DeploymentOutcome o ? o switch
        {
            DeploymentOutcome.Succeeded => "State.Good",
            DeploymentOutcome.Preflighted => "Accent",
            DeploymentOutcome.Failed or DeploymentOutcome.Aborted => "State.Bad",
            _ => "Fg.Muted"
        } : "Fg.Muted";
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Lumia connection mode → brush: EDL→red, Flash→amber, MassStorage→accent, Normal→green.</summary>
public sealed class LumiaModeToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value is LumiaConnectionMode m ? m switch
        {
            LumiaConnectionMode.EmergencyDownload => "State.Bad",
            LumiaConnectionMode.Flash => "State.Warn",
            LumiaConnectionMode.MassStorage => "Accent",
            LumiaConnectionMode.Normal => "State.Good",
            _ => "Fg.Muted"
        } : "Fg.Muted";
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>PE machine → brush: ARM64 (the Lumia target) → green, other known → amber, unknown → grey.</summary>
public sealed class PeMachineToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value is PeMachine m ? m switch
        {
            PeMachine.Arm64 => "State.Good",
            PeMachine.Unknown => "Fg.Muted",
            _ => "State.Warn"
        } : "Fg.Muted";
        return BrushLookup.Resolve(key);
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

