using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Reads the GUID Partition Table of a <em>connected</em> physical disk (roadmap Stage B1) by opening
/// the raw device read-only and handing the stream to <see cref="GptReader"/>. This is how LES reads
/// a phone presented in Mass Storage mode (or any removable disk) without taking a dump first. It is
/// strictly read-only — the handle is opened with <see cref="FileAccess.Read"/> and nothing is ever
/// written. Reading a raw physical device requires administrator rights; that is reported honestly as
/// an error rather than failing silently.
/// </summary>
public static class PhysicalDiskReader
{
    /// <summary>The Win32 device path for a physical disk number, e.g. <c>\\.\PhysicalDrive2</c>.</summary>
    public static string DevicePath(int diskNumber) => $@"\\.\PhysicalDrive{diskNumber}";

    public static GptLayout ReadGpt(int diskNumber, int sectorSize = GptReader.DefaultSectorSize)
    {
        if (diskNumber < 0) return Fail("Invalid disk number.");
        try
        {
            using var fs = new FileStream(DevicePath(diskNumber), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite);
            return GptReader.Read(fs, sectorSize);
        }
        catch (UnauthorizedAccessException)
        {
            return Fail("Access denied — reading a physical disk requires running LES as Administrator.");
        }
        catch (FileNotFoundException)
        {
            return Fail($"Physical disk {diskNumber} was not found (it may have been disconnected).");
        }
        catch (Exception ex)
        {
            return Fail($"Could not read physical disk {diskNumber}: {ex.Message}");
        }
    }

    private static GptLayout Fail(string error) => new() { IsValid = false, Error = error };

    /// <summary>
    /// Reads <paramref name="length"/> bytes at <paramref name="byteOffset"/> from the raw device,
    /// read-only — used to verify a write by reading the data back. Offset and length must be sector
    /// aligned. Returns null on any failure (access denied, disk gone, short read).
    /// </summary>
    public static byte[]? ReadRange(int diskNumber, long byteOffset, int length,
        int sectorSize = GptReader.DefaultSectorSize)
    {
        if (diskNumber < 0 || length <= 0) return null;
        if (byteOffset % sectorSize != 0 || length % sectorSize != 0) return null;
        try
        {
            using var fs = new FileStream(DevicePath(diskNumber), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(byteOffset, SeekOrigin.Begin);
            var buffer = new byte[length];
            int read = 0;
            while (read < length)
            {
                int n = fs.Read(buffer, read, length - read);
                if (n <= 0) break;
                read += n;
            }
            return read == length ? buffer : null;
        }
        catch
        {
            return null;
        }
    }
}
