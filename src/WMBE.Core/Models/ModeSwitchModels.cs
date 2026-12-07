namespace Wmbe.Core.Models;

/// <summary>
/// A plan for moving a connected phone from its current connection mode to a target mode. Some
/// transitions are a single USB command the flash app understands; others (notably entering flash
/// mode from a booted phone) require physical button steps and are reported as manual rather than
/// pretended to be automatable.
/// </summary>
public sealed class ModeSwitchPlan
{
    public LumiaConnectionMode From { get; init; }
    public LumiaConnectionMode To { get; init; }

    /// <summary>True when LES can issue a command to perform the switch; false when it needs the user.</summary>
    public bool Automatable { get; init; }

    /// <summary>The flash-protocol command signature to send (when <see cref="Automatable"/>), else null.</summary>
    public string? CommandSignature { get; init; }

    public IReadOnlyList<string> Steps { get; init; } = Array.Empty<string>();
    public string Message { get; init; } = "";
}
