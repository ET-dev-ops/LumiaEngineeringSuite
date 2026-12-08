using System.Security.Cryptography;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Restores a partition image to a connected device over the mass-storage raw-sector path (roadmap
/// Stage C1). It follows the same safety model as the deployment engine: a non-destructive
/// <see cref="DeviceWriteMode.Preflight"/> that validates target identity, partition identity and
/// size, then a gated <see cref="DeviceWriteMode.Execute"/> that requires admin rights and the exact
/// typed confirmation token, dismounts the affected volumes, writes via <see cref="PhysicalDiskWriter"/>,
/// and <b>verifies by reading the data back and comparing SHA-256</b> — success is never claimed on the
/// write call's return alone. Original images are read-only inputs; the device's other partitions are
/// never touched.
/// </summary>
public sealed class PartitionRestoreEngine
{
    private readonly PowerShellRunner _ps;
    private readonly IActivityLog _log;

    public PartitionRestoreEngine(PowerShellRunner ps, IActivityLog log)
    {
        _ps = ps;
        _log = log;
    }

    /// <summary>The exact phrase the user must type to authorize overwriting a partition.</summary>
    public static string RequiredConfirmationToken(PhysicalDiskInfo disk, string partition)
        => $"RESTORE {partition} ON DISK {disk.Number}";

    /// <summary>
    /// Pure validation of a restore against a device GPT — no I/O, unit-tested. Confirms the target
    /// disk is writable, the named partition exists, and the image fits the partition exactly or smaller.
    /// </summary>
    public static PartitionRestorePlan Validate(GptLayout deviceGpt, PhysicalDiskInfo disk,
        string partitionName, long imageSize, int sectorSize)
    {
        var plan = new PartitionRestorePlan { PartitionName = partitionName, ImageSizeBytes = imageSize };

        if (disk is null) { plan.Message = "No target disk."; return plan; }
        if (disk.Safety == DiskSafety.Blocked) { plan.Message = $"Disk {disk.Number} is blocked: {disk.SafetyReason}"; return plan; }
        if (!deviceGpt.IsValid) { plan.Message = "Could not read a valid GPT from the device: " + (deviceGpt.Error ?? "unknown"); return plan; }
        if (string.IsNullOrWhiteSpace(partitionName)) { plan.Message = "No target partition selected."; return plan; }
        if (imageSize <= 0) { plan.Message = "The image is empty or unreadable."; return plan; }

        var part = deviceGpt.Partitions.FirstOrDefault(
            p => string.Equals(p.Name, partitionName, StringComparison.OrdinalIgnoreCase));
        if (part is null)
        {
            plan.Message = $"No partition named \"{partitionName}\" on disk {disk.Number}.";
            return plan;
        }

        plan.FirstLba = part.FirstLba;
        plan.LastLba = part.LastLba;
        plan.ByteOffset = checked((long)part.FirstLba * sectorSize);
        plan.PartitionSizeBytes = part.SizeBytes;

        if (imageSize > part.SizeBytes)
        {
            plan.Message = $"Image ({plan.ImageSizeText}) is larger than the \"{partitionName}\" partition ({plan.PartitionSizeText}).";
            return plan;
        }
        if (imageSize % sectorSize != 0)
            plan.Warnings.Add($"Image size is not a whole number of {sectorSize}-byte sectors; it will be padded on write.");
        if (part.IsReadOnly)
            plan.Warnings.Add("The target partition is marked read-only in the GPT attributes.");
        if (imageSize < part.SizeBytes)
            plan.Warnings.Add($"Image is smaller than the partition; only the first {plan.ImageSizeText} will be written (the remainder is left unchanged).");

        plan.Ok = true;
        plan.Message = $"Ready to restore {plan.ImageSizeText} into \"{partitionName}\" ({plan.PartitionSizeText}) on disk {disk.Number}.";
        return plan;
    }

    /// <summary>
    /// Reads the device GPT, validates, and in execute mode writes the image to the target partition and
    /// verifies it by read-back. Returns a failed result (never throws) on any problem.
    /// </summary>
    public async Task<PartitionRestoreResult> RunAsync(PartitionRestoreConfig cfg, IProgress<FlashProgress>? progress = null, CancellationToken ct = default)
    {
        try
        {
            if (cfg.Disk is null) return Fail("No target disk selected.");
            if (!File.Exists(cfg.ImagePath)) return Fail("Image file not found.");

            var deviceGpt = PhysicalDiskReader.ReadGpt(cfg.Disk.Number, cfg.SectorSize);
            long imageSize = new FileInfo(cfg.ImagePath).Length;
            var plan = Validate(deviceGpt, cfg.Disk, cfg.PartitionName, imageSize, cfg.SectorSize);
            if (!plan.Ok) return Fail(plan.Message);

            if (cfg.Mode == DeviceWriteMode.Preflight)
                return new PartitionRestoreResult { Ok = true, Summary = "Pre-flight passed. " + plan.Message + " Nothing was written." };

            // --- Execute: authorization gate ---
            if (!cfg.Elevated) return Fail("Administrator rights are required to write to a device partition.");
            var required = RequiredConfirmationToken(cfg.Disk, cfg.PartitionName);
            if (!string.Equals(cfg.ConfirmationToken?.Trim(), required, StringComparison.Ordinal))
                return Fail($"Confirmation token mismatch — expected \"{required}\". Nothing was written.");

            progress?.Report(new FlashProgress { Stage = "Dismounting target volumes", TotalBytes = imageSize });
            await DismountVolumesAsync(cfg.Disk.Number, ct).ConfigureAwait(false);

            var image = await File.ReadAllBytesAsync(cfg.ImagePath, ct).ConfigureAwait(false);
            var padded = PadToSector(image, cfg.SectorSize);
            string sourceHash = Sha256(padded);

            progress?.Report(new FlashProgress { Stage = "Writing partition", TotalBytes = padded.Length });
            var write = PhysicalDiskWriter.Write(cfg.Disk, plan.ByteOffset, padded, cfg.Elevated, cfg.SectorSize);
            if (!write.Ok) return Fail("Write failed: " + write.Error);

            // --- Verify by read-back (authoritative: success is defined here) ---
            progress?.Report(new FlashProgress { Stage = "Verifying (read-back)", BytesSent = padded.Length, TotalBytes = padded.Length });
            var readBack = PhysicalDiskReader.ReadRange(cfg.Disk.Number, plan.ByteOffset, padded.Length, cfg.SectorSize);
            if (readBack is null) return Fail("Wrote the partition but could not read it back to verify.");
            string writtenHash = Sha256(readBack);

            bool verified = string.Equals(sourceHash, writtenHash, StringComparison.OrdinalIgnoreCase);
            return new PartitionRestoreResult
            {
                Ok = verified,
                Verified = verified,
                SourceSha256 = sourceHash,
                WrittenSha256 = writtenHash,
                BytesWritten = write.BytesWritten,
                Summary = verified
                    ? $"Restored and verified \"{cfg.PartitionName}\" on disk {cfg.Disk.Number} ({plan.ImageSizeText}); read-back SHA-256 matches."
                    : "Write completed but read-back verification FAILED — the partition contents do not match the image."
            };
        }
        catch (OperationCanceledException) { return Fail("Cancelled."); }
        catch (Exception ex) { _log.Error("Restore", ex.Message); return Fail("Error: " + ex.Message); }
    }

    private async Task DismountVolumesAsync(int diskNumber, CancellationToken ct)
    {
        // Best-effort: take the disk offline so Windows isn't holding the volumes during the raw write.
        var script =
            $"Get-Partition -DiskNumber {diskNumber} -ErrorAction SilentlyContinue | " +
            "ForEach-Object { if ($_.DriveLetter) { try { Remove-PartitionAccessPath -DiskNumber " + diskNumber +
            " -PartitionNumber $_.PartitionNumber -AccessPath ($_.DriveLetter + ':\\') -ErrorAction SilentlyContinue } catch {} } }";
        try { await _ps.RunRawAsync(script, timeout: TimeSpan.FromMinutes(1), ct: ct).ConfigureAwait(false); }
        catch (Exception ex) { _log.Warn("Restore", "Volume dismount issue: " + ex.Message); }
    }

    private static byte[] PadToSector(byte[] data, int sectorSize)
    {
        if (data.Length % sectorSize == 0) return data;
        int padded = ((data.Length / sectorSize) + 1) * sectorSize;
        var buf = new byte[padded];
        Buffer.BlockCopy(data, 0, buf, 0, data.Length);
        return buf;
    }

    private static string Sha256(byte[] data)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(data));
    }

    private static PartitionRestoreResult Fail(string message) => new() { Ok = false, Summary = message };
}
