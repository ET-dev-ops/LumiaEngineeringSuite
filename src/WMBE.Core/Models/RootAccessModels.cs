namespace Wmbe.Core.Models;

/// <summary>A reversible plan to enable or disable root / mass-storage access on an unlocked phone.</summary>
public sealed class RootAccessPlan
{
    public bool IsEnable { get; init; }
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public IReadOnlyList<string> Steps { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}
