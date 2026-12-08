using System.Security.Cryptography;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Dumps a single partition of a <em>connected</em> physical disk to an immutable image file (roadmap
/// Stage B2, Module 5). This is the backup counterpart to <see cref="PartitionRestoreEngine"/>: it reads
/// the device GPT, locates the named partition, and streams exactly its sectors to disk read-only,
/// computing a SHA-256 as it goes and writing a <c>.sha256</c> sidecar so the dump can be verified later.
/// It never writes to the device, and it refuses to overwrite an existing output file (dumps are kept
/// immutable). Reading a raw device requires administrator rights, reported honestly.
/// </summary>
public sealed class PartitionDumpEngine
{
    private readonly IActivityLog _log;

    public PartitionDumpEngine(IActivityLog log) => _log = log;

    /// <summary>
    /// Pure, unit-tested streaming copy: copies exactly <paramref name="length"/> bytes from
    /// <paramref name="source"/> to <paramref name="dest"/> in <paramref name="bufferSize"/> chunks,
    /// returning the SHA-256 (upper-case hex) of the bytes copied and reporting progress. Throws
    /// <see cref="EndOfStreamException"/> if the source runs out before <paramref name="length"/>.
    /// </summary>
    public static string CopyWithHash(Stream source, Stream dest, long length, int bufferSize,
        IProgress<FlashProgress>? progress = null, CancellationToken ct = default)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (bufferSize <= 0) bufferSize = 1024 * 1024;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[bufferSize];
        long remaining = length;
        long done = 0;

        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int want = (int)Math.Min(buffer.Length, remaining);
            int n = source.Read(buffer, 0, want);
            if (n <= 0) throw new EndOfStreamException($"Source ended {remaining} byte(s) early.");
            hash.AppendData(buffer, 0, n);
            dest.Write(buffer, 0, n);
            remaining -= n;
            done += n;
            progress?.Report(new FlashProgress { Stage = "Dumping partition", BytesSent = done, TotalBytes = length });
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// Reads the device GPT, finds the named partition and streams it to <see cref="PartitionDumpConfig.OutputPath"/>.
    /// Read-only on the device; returns a failed result (never throws) on any problem. On a partial/failed
    /// write the incomplete output file is deleted so a half-dump is never mistaken for a backup.
    /// </summary>
    public async Task<PartitionDumpResult> RunAsync(PartitionDumpConfig cfg, IProgress<FlashProgress>? progress = null, CancellationToken ct = default)
    {
        try
        {
            if (cfg.Disk is null) return Fail("No source disk selected.");
            if (string.IsNullOrWhiteSpace(cfg.OutputPath)) return Fail("No output file selected.");
            if (File.Exists(cfg.OutputPath)) return Fail("Output file already exists — dumps are immutable; choose a new name.");

            var gpt = PhysicalDiskReader.ReadGpt(cfg.Disk.Number, cfg.SectorSize);
            if (!gpt.IsValid) return Fail("Could not read a valid GPT from the device: " + (gpt.Error ?? "unknown"));

            var part = gpt.Partitions.FirstOrDefault(
                p => string.Equals(p.Name, cfg.PartitionName, StringComparison.OrdinalIgnoreCase));
            if (part is null) return Fail($"No partition named \"{cfg.PartitionName}\" on disk {cfg.Disk.Number}.");

            long byteOffset = checked((long)part.FirstLba * cfg.SectorSize);
            long length = part.SizeBytes;
            if (length <= 0) return Fail("The partition reports a non-positive size.");

            _log.Info("Dump", $"Dumping \"{cfg.PartitionName}\" ({length} bytes) from disk {cfg.Disk.Number} to {cfg.OutputPath}.");

            string hashHex;
            try
            {
                await using var device = new FileStream(PhysicalDiskReader.DevicePath(cfg.Disk.Number),
                    FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                device.Seek(byteOffset, SeekOrigin.Begin);
                await using var outFile = new FileStream(cfg.OutputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                hashHex = await Task.Run(() => CopyWithHash(device, outFile, length, 4 * 1024 * 1024, progress, ct), ct)
                    .ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                TryDelete(cfg.OutputPath);
                return Fail("Access denied — reading a physical disk requires running LES as Administrator.");
            }

            await File.WriteAllTextAsync(cfg.OutputPath + ".sha256", $"{hashHex}  {Path.GetFileName(cfg.OutputPath)}", ct)
                .ConfigureAwait(false);

            return new PartitionDumpResult
            {
                Ok = true,
                OutputPath = cfg.OutputPath,
                Sha256 = hashHex,
                BytesWritten = length,
                Summary = $"Dumped \"{cfg.PartitionName}\" ({length} bytes) to {Path.GetFileName(cfg.OutputPath)}; SHA-256 written alongside."
            };
        }
        catch (OperationCanceledException)
        {
            TryDelete(cfg.OutputPath);
            return Fail("Cancelled; the partial dump was deleted.");
        }
        catch (Exception ex)
        {
            TryDelete(cfg.OutputPath);
            _log.Error("Dump", ex.Message);
            return Fail("Error: " + ex.Message);
        }
    }

    private static void TryDelete(string? path)
    {
        try { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path); } catch { }
    }

    private static PartitionDumpResult Fail(string message) => new() { Ok = false, Summary = message };
}
