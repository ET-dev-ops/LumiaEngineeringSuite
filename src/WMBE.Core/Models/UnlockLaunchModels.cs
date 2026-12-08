namespace Wmbe.Core.Models;

/// <summary>
/// An honest read of whether a WPinternals <b>unlock</b> can be driven now, and the steps to do it. LES
/// does not perform the unlock write itself — on a locked phone that is WPinternals' UEFI flash-app
/// memory-corruption exploit, which LES does not reproduce (see <c>docs/features/LUMIA_UNLOCK.md</c> layer
/// 3). LES drives the surrounding flow natively and launches WPinternals for that one write, then verifies
/// the result on the device. Pure data produced by <see cref="Engines.UnlockLaunchPlanner"/>.
/// </summary>
public sealed class UnlockLaunchAssessment
{
    public RelockPhoneState State { get; init; }
    /// <summary>Short status line (e.g. "Phone reports LOCKED — can be unlocked").</summary>
    public string Headline { get; init; } = "";
    /// <summary>Plain-language detail about the state and what the unlock will do.</summary>
    public string Detail { get; init; } = "";
    /// <summary>Ordered guidance for running WPinternals' unlock.</summary>
    public IReadOnlyList<string> Steps { get; init; } = Array.Empty<string>();
    /// <summary>Reasons LES can't launch the unlock yet (WPinternals missing, a tool holding the phone, already unlocked).</summary>
    public IReadOnlyList<string> Blockers { get; init; } = Array.Empty<string>();

    /// <summary>The phone's own stock/profile FFU to point WPinternals at.</summary>
    public string? ProfileFfuPath { get; init; }
    public bool ProfileFfuExists { get; init; }
    /// <summary>A donor FFU with a WPinternals-supported OS build (needed when the phone's own FFU build isn't supported).</summary>
    public string? DonorFfuPath { get; init; }
    public bool DonorFfuExists { get; init; }

    public WpinternalsInstall? Wpinternals { get; init; }

    /// <summary>True when LES can launch WPinternals (it was found and nothing blocks the phone).</summary>
    public bool CanLaunch => Blockers.Count == 0 && Wpinternals is { Found: true };
}

/// <summary>The on-device verdict after a WPinternals unlock, decided by <see cref="Engines.UnlockLaunchPlanner.Verify"/>.</summary>
public sealed class UnlockVerdict
{
    public bool Ok { get; init; }
    public string Headline { get; init; } = "";
    public string Detail { get; init; } = "";
}
