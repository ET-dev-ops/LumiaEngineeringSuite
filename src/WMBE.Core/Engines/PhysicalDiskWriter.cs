using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Writes raw sectors to a <em>connected</em> physical disk (the mass-storage restore path) — the
/// write counterpart of <see cref="PhysicalDiskReader"/>. It opens <c>\\.\PhysicalDrive{n}</c> for
/// read/write and writes at a sector-aligned byte offset. Strictly guarded:
/// <list type="bullet">
///   <item>it refuses a disk the <see cref="DiskSafetyClassifier"/> marked <see cref="DiskSafety.Blocked"/>
///         (host system/boot/read-only disk) — the one thing that must never be overwritten;</item>
///   <item>it requires administrator rights;</item>
///   <item>offset and length must be whole sectors.</item>
/// </list>
/// Authorization (showing the layout, the typed confirmation token, and read-back verification) is the
/// caller's job — see <c>PartitionRestoreEngine</c>. This type only performs the gated write itself.
///
/// <para><b>Note (hardware-pending):</b> Windows may hold the target's mounted volumes; a raw write to a
/// disk with mounted filesystems generally needs those volumes locked/dismounted first. The restore
/// engine dismounts the affected volumes before calling this; that interaction is verified on hardware.</para>
/// </summary>
public static class PhysicalDiskWriter
{
    public static string DevicePath(int diskNumber) => $@"\\.\PhysicalDrive{diskNumber}";

    public sealed record WriteResult(bool Ok, long BytesWritten, string? Error);

    /// <summary>
    /// Writes <paramref name="data"/> to <paramref name="disk"/> at <paramref name="byteOffset"/>.
    /// Both the offset and the length must be whole multiples of <paramref name="sectorSize"/>.
    /// </summary>
    public static WriteResult Write(PhysicalDiskInfo disk, long byteOffset, byte[] data,
        bool elevated, int sectorSize = GptReader.DefaultSectorSize)
    {
        if (disk is null) return new WriteResult(false, 0, "No target disk.");
        if (data is null || data.Length == 0) return new WriteResult(false, 0, "No data to write.");
        if (!elevated) return new WriteResult(false, 0, "Writing a physical disk requires running LES as Administrator.");
        if (disk.Safety == DiskSafety.Blocked)
            return new WriteResult(false, 0, $"Refusing to write disk {disk.Number}: {disk.SafetyReason}");
        if (byteOffset < 0 || byteOffset % sectorSize != 0)
            return new WriteResult(false, 0, $"Write offset must be a multiple of the {sectorSize}-byte sector size.");
        if (data.Length % sectorSize != 0)
            return new WriteResult(false, 0, $"Write length must be a whole number of {sectorSize}-byte sectors.");

        try
        {
            using var fs = new FileStream(DevicePath(disk.Number), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            fs.Seek(byteOffset, SeekOrigin.Begin);
            fs.Write(data, 0, data.Length);
            fs.Flush();
            return new WriteResult(true, data.Length, null);
        }
        catch (UnauthorizedAccessException)
        {
            return new WriteResult(false, 0, "Access denied — the disk may be in use; its volumes must be locked/dismounted, and LES must run as Administrator.");
        }
        catch (IOException ex)
        {
            return new WriteResult(false, 0, "Write failed (the volume may be mounted/locked by Windows): " + ex.Message);
        }
        catch (Exception ex)
        {
            return new WriteResult(false, 0, "Write failed: " + ex.Message);
        }
    }
}
