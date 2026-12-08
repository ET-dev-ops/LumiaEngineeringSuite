namespace Wmbe.Core.Models;

/// <summary>Where a copy of WPinternals was found, and whether it is usable. Mirrors <see cref="Thor2Install"/>.</summary>
public sealed class WpinternalsInstall
{
    public bool Found { get; set; }
    public string? Path { get; set; }
    public string? Version { get; set; }
    public string? Error { get; set; }
    /// <summary>True when the source was the user's override rather than a default location.</summary>
    public bool FromOverride { get; set; }
}

/// <summary>What LES can tell about the phone, for the relock assessment.</summary>
public enum RelockPhoneState
{
    /// <summary>No phone is connected (or LES couldn't read it).</summary>
    NoPhone,
    /// <summary>A phone is connected but not in flash mode (running Windows, or mass storage).</summary>
    ConnectedNotFlash,
    /// <summary>Caught in its boot manager (mid-boot), not settled in flash mode.</summary>
    BootManager,
    /// <summary>Flash mode; the flash app reports the bootloader locked (secure).</summary>
    FlashLocked,
    /// <summary>Flash mode; the flash app reports the bootloader unlocked (not secure).</summary>
    FlashUnlocked,
    /// <summary>Flash mode, but the security flags weren't reported, so locked/unlocked is unknown.</summary>
    FlashUnknownSecurity
}

/// <summary>
/// An honest read of whether a WPinternals relock can be driven now, and the steps to do it. LES does not
/// perform the relock itself — that is WPinternals' Spec B custom-flash exploit, which LES does not
/// reproduce (see <c>docs/features/LUMIA_RELOCK.md</c>). LES launches WPinternals, then verifies the
/// result on the device. Pure data produced by <see cref="Engines.RelockPlanner"/>.
/// </summary>
public sealed class RelockAssessment
{
    public RelockPhoneState State { get; init; }
    /// <summary>Short status line (e.g. "Phone reports locked").</summary>
    public string Headline { get; init; } = "";
    /// <summary>Plain-language detail, including the "already locked / stuck in flash" nuance.</summary>
    public string Detail { get; init; } = "";
    /// <summary>Ordered guidance for the user to run WPinternals' relock.</summary>
    public IReadOnlyList<string> Steps { get; init; } = Array.Empty<string>();
    /// <summary>Reasons LES can't launch the relock yet (WPinternals missing, a tool holding the phone).</summary>
    public IReadOnlyList<string> Blockers { get; init; } = Array.Empty<string>();
    /// <summary>The stock/profile FFU to point WPinternals at, if one was given and exists.</summary>
    public string? FfuPath { get; init; }
    public bool FfuExists { get; init; }
    public WpinternalsInstall? Wpinternals { get; init; }

    /// <summary>True when LES can launch WPinternals (it was found and nothing blocks the phone).</summary>
    public bool CanLaunch => Blockers.Count == 0 && Wpinternals is { Found: true };
}

/// <summary>The on-device verdict after a WPinternals relock, decided by <see cref="Engines.RelockPlanner.Verify"/>.</summary>
public sealed class RelockVerdict
{
    public bool Ok { get; init; }
    public string Headline { get; init; } = "";
    public string Detail { get; init; } = "";
}
