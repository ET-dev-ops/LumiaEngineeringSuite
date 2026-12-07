using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Pure planner for the Advanced tab's SPACE ALLOCATION choice (LES equivalent of WOA Deployer's
/// <c>DefaultSpaceAllocator.TryAllocate</c>/<c>HasEnoughSpace</c> and the Wipe/Keep disk-layout
/// preparers). Given the disk/partition sizes and the user's choice, it computes how much space
/// Windows-on-ARM would get and whether the request is feasible — with no device I/O, so the result can
/// be reviewed before anything is written.
/// </summary>
public static class SpaceAllocationPlanner
{
    private const double BytesPerGb = 1024d * 1024 * 1024;

    /// <summary>
    /// Plans the allocation.
    /// </summary>
    /// <param name="options">The chosen mode and (for Keep) the GB to reserve for Windows.</param>
    /// <param name="totalDiskBytes">Total size of the phone's storage.</param>
    /// <param name="mobilePartitionBytes">
    /// Combined size of the Windows 10 Mobile OS + Data partitions — the region that is either wiped
    /// (reclaimed in full) or shrunk (Keep mode takes the reserve from here).
    /// </param>
    public static SpaceAllocationPlan Plan(AdvancedDeploymentOptions options, long totalDiskBytes, long mobilePartitionBytes)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));

        if (totalDiskBytes <= 0)
            return new SpaceAllocationPlan
            {
                Mode = options.SpaceAllocation,
                AllocatedBytes = 0,
                Feasible = false,
                Summary = "Disk size is unknown — connect the phone and read its storage layout first."
            };

        if (options.SpaceAllocation == SpaceAllocationMode.WipeMobile)
        {
            // Wiping Windows 10 Mobile reclaims its OS + Data region for Windows-on-ARM.
            var allocated = Math.Max(0, mobilePartitionBytes);
            var feasible = allocated >= SpaceAllocationPlan.MinimumWindowsBytes;
            return new SpaceAllocationPlan
            {
                Mode = SpaceAllocationMode.WipeMobile,
                AllocatedBytes = allocated,
                Feasible = feasible,
                Summary = feasible
                    ? $"Wipe Windows 10 Mobile → {Gb(allocated):N1} GB reclaimed for Windows-on-ARM."
                    : $"Wiping Windows 10 Mobile frees only {Gb(allocated):N1} GB — below the {Gb(SpaceAllocationPlan.MinimumWindowsBytes):N0} GB minimum for Windows-on-ARM."
            };
        }

        // Keep Windows 10 Mobile — reserve the requested GB out of the mobile Data region.
        var reserveBytes = (long)Math.Round(options.SizeReservedForWindowsGb * BytesPerGb);

        if (reserveBytes <= 0)
            return new SpaceAllocationPlan
            {
                Mode = SpaceAllocationMode.KeepMobile,
                AllocatedBytes = 0,
                Feasible = false,
                Summary = "Reserve size must be greater than zero when keeping Windows 10 Mobile."
            };

        if (reserveBytes < SpaceAllocationPlan.MinimumWindowsBytes)
            return new SpaceAllocationPlan
            {
                Mode = SpaceAllocationMode.KeepMobile,
                AllocatedBytes = reserveBytes,
                Feasible = false,
                Summary = $"Reserve of {Gb(reserveBytes):N1} GB is below the {Gb(SpaceAllocationPlan.MinimumWindowsBytes):N0} GB minimum for Windows-on-ARM."
            };

        // The reserve is taken from the mobile region; leave headroom so Windows 10 Mobile still fits.
        // Require that the reserve does not consume the entire mobile region (keep at least 8 GB for W10M).
        const long mobileFloor = 8L * 1024 * 1024 * 1024;
        var available = mobilePartitionBytes - mobileFloor;
        var feasibleKeep = reserveBytes <= available;

        return new SpaceAllocationPlan
        {
            Mode = SpaceAllocationMode.KeepMobile,
            AllocatedBytes = reserveBytes,
            Feasible = feasibleKeep,
            Summary = feasibleKeep
                ? $"Keep Windows 10 Mobile → reserve {Gb(reserveBytes):N1} GB for Windows-on-ARM from the Data partition."
                : $"Cannot reserve {Gb(reserveBytes):N1} GB while keeping Windows 10 Mobile — only {Gb(Math.Max(0, available)):N1} GB can be freed from the Data partition."
        };
    }

    private static double Gb(long bytes) => bytes / BytesPerGb;
}
