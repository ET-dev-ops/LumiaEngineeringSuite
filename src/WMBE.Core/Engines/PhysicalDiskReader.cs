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

    private static readonly byte[] GptSignature = "EFI PART"u8.ToArray();

    /// <summary>
    /// Read-only identification probe: reads the first 8 KB of the raw device, looks for the GPT header
    /// signature at LBA 1 for 512-byte or 4096-byte sectors, then parses the GPT. Unlike
    /// <see cref="ReadGpt(int,int)"/> it reports separately whether the device was readable at all, so a
    /// caller about to erase the disk can fail closed when it cannot tell what is on it.
    /// </summary>
    public static DiskProbeResult Probe(int diskNumber)
    {
        if (diskNumber < 0) return new DiskProbeResult(false, false, Fail("Invalid disk number."), "Invalid disk number.");
        try
        {
            using var fs = new FileStream(DevicePath(diskNumber), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var head = new byte[8192];
            int read = 0;
            while (read < head.Length)
            {
                int n = fs.Read(head, read, head.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < head.Length)
                return new DiskProbeResult(false, false, Fail("Short read."), $"Could not read the first sectors of disk {diskNumber}.");

            int sectorSize = head.AsSpan(512, 8).SequenceEqual(GptSignature) ? 512
                           : head.AsSpan(4096, 8).SequenceEqual(GptSignature) ? 4096
                           : 0;
            if (sectorSize == 0)
                return new DiskProbeResult(true, false, Fail("No GPT signature."), null);

            fs.Seek(0, SeekOrigin.Begin);
            var layout = GptReader.Read(fs, sectorSize);
            return new DiskProbeResult(true, true, layout, layout.IsValid ? null : layout.Error);
        }
        catch (UnauthorizedAccessException)
        {
            return new DiskProbeResult(false, false, Fail("Access denied."),
                "Access denied — reading a physical disk requires running LES as Administrator.");
        }
        catch (FileNotFoundException)
        {
            return new DiskProbeResult(false, false, Fail("Not found."),
                $"Physical disk {diskNumber} was not found (it may have been disconnected).");
        }
        catch (Exception ex)
        {
            return new DiskProbeResult(false, false, Fail(ex.Message), $"Could not read physical disk {diskNumber}: {ex.Message}");
        }
    }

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
