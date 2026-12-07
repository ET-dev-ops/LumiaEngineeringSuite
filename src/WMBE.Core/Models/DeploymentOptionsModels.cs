namespace Wmbe.Core.Models;

/// <summary>
/// How the deployment should use the phone's existing storage, mirroring WOA Deployer's
/// SPACE ALLOCATION dropdown. Either wipe Windows 10 Mobile to reclaim all space, or keep it and carve
/// a reserved region out of the Data partition for Windows-on-ARM (the dual-boot-friendly option).
/// </summary>
public enum SpaceAllocationMode
{
    /// <summary>"Overwrite (Wipe) Windows 10 Mobile" — remove the mobile OS and use the whole space.</summary>
    WipeMobile = 0,
    /// <summary>"Keep Windows 10 Mobile" — reserve <see cref="AdvancedDeploymentOptions.SizeReservedForWindowsGb"/> for WOA.</summary>
    KeepMobile = 1
}

/// <summary>
/// The deployment options exposed on the Advanced tab's DEPLOYMENT section (LES equivalent of WOA
/// Deployer's <c>DeploymentOptions</c> / <c>AdvancedViewModel</c>). Plain settings — the engine reads
/// them; the planner validates the space-allocation choice.
/// </summary>
public sealed class AdvancedDeploymentOptions
{
    /// <summary>DISM /Compact — compact WIM apply. On by default (phones have little storage).</summary>
    public bool UseCompactDeployment { get; set; } = true;

    /// <summary>Clean the local 'Downloaded' resources folder before deploying.</summary>
    public bool CleanDownloadedBeforeDeployment { get; set; }

    public SpaceAllocationMode SpaceAllocation { get; set; } = SpaceAllocationMode.WipeMobile;

    /// <summary>
    /// GB to reserve for Windows-on-ARM when keeping Windows 10 Mobile (taken from the Data partition as
    /// needed). Ignored when <see cref="SpaceAllocation"/> is <see cref="SpaceAllocationMode.WipeMobile"/>.
    /// </summary>
    public double SizeReservedForWindowsGb { get; set; } = 20;
}

/// <summary>
/// The computed, reviewable outcome of a space-allocation choice: how many bytes Windows-on-ARM gets,
/// whether the request fits, and why. This is the LES equivalent of WOA Deployer's
/// <c>DefaultSpaceAllocator.TryAllocate</c> / <c>HasEnoughSpace</c> — pure, so it can be shown before
/// any disk is touched.
/// </summary>
public sealed class SpaceAllocationPlan
{
    public SpaceAllocationMode Mode { get; init; }

    /// <summary>Bytes that will be made available to Windows-on-ARM.</summary>
    public long AllocatedBytes { get; init; }

    /// <summary>Whether the request can be satisfied on the given disk/partition sizes.</summary>
    public bool Feasible { get; init; }

    public string Summary { get; init; } = "";

    /// <summary>Minimum bytes a usable Windows-on-ARM install needs (sanity floor for the planner).</summary>
    public const long MinimumWindowsBytes = 16L * 1024 * 1024 * 1024; // 16 GB
}
