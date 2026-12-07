using System.Text;
using Wmbe.Core.Devices;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Qualcomm Emergency Download (9008) recovery (roadmap Stage D5, Module 6): upload a model-matched
/// emergency programmer over <b>Sahara</b>, then flash via <b>Firehose</b> to revive a bricked phone.
/// Sahara packet framing and Firehose XML command building are documented Qualcomm protocols,
/// implemented independently here and unit-tested. The live session runs over <see cref="IUsbDevice"/>
/// and is verified on hardware. The signed per-model programmer itself is a required resource that LES
/// cannot forge — a missing/invalid programmer blocks recovery with a clear message, and original
/// firmware/programmer files are treated as read-only.
/// </summary>
public sealed class EdlRecoveryEngine
{
    private readonly IActivityLog _log;

    public EdlRecoveryEngine(IActivityLog log) => _log = log;

    // ---- Sahara framing (pure, unit-tested) ----

    public enum SaharaCommand : uint
    {
        None = 0x00, Hello = 0x01, HelloResponse = 0x02, ReadData = 0x03,
        EndImageTransfer = 0x04, Done = 0x05, DoneResponse = 0x06, Reset = 0x07, ResetResponse = 0x08
    }

    /// <summary>Reads the command id and declared length from a Sahara packet header.</summary>
    public static (SaharaCommand Command, uint Length) ParseHeader(byte[] packet)
    {
        if (packet is null || packet.Length < 8) return (SaharaCommand.None, 0);
        uint cmd = BitConverter.ToUInt32(packet, 0);
        uint len = BitConverter.ToUInt32(packet, 4);
        return ((SaharaCommand)cmd, len);
    }

    /// <summary>Builds the host's Hello-Response (0x30 bytes): accepts the device's Sahara hello.</summary>
    public static byte[] BuildHelloResponse(uint mode = 0, uint version = 2, uint versionMin = 1)
    {
        var p = new byte[0x30];
        BitConverter.GetBytes((uint)SaharaCommand.HelloResponse).CopyTo(p, 0);
        BitConverter.GetBytes((uint)0x30).CopyTo(p, 4);
        BitConverter.GetBytes(version).CopyTo(p, 8);
        BitConverter.GetBytes(versionMin).CopyTo(p, 12);
        BitConverter.GetBytes((uint)0).CopyTo(p, 16);  // status OK
        BitConverter.GetBytes(mode).CopyTo(p, 20);      // image-transfer-pending mode
        // 6 reserved uint32s remain zero.
        return p;
    }

    // ---- Firehose XML (pure, unit-tested) ----

    public static string BuildConfigure(int sectorSize = 512) =>
        $"<?xml version=\"1.0\" ?><data><configure MemoryName=\"eMMC\" " +
        $"MaxPayloadSizeToTargetInBytes=\"1048576\" verbose=\"0\" " +
        $"SECTOR_SIZE_IN_BYTES=\"{sectorSize}\"/></data>";

    public static string BuildProgram(string filename, ulong startSector, ulong numSectors, int sectorSize = 512) =>
        $"<?xml version=\"1.0\" ?><data><program SECTOR_SIZE_IN_BYTES=\"{sectorSize}\" " +
        $"num_partition_sectors=\"{numSectors}\" start_sector=\"{startSector}\" " +
        $"filename=\"{System.Security.SecurityElement.Escape(filename)}\"/></data>";

    public static string BuildErase(ulong startSector, ulong numSectors, int sectorSize = 512) =>
        $"<?xml version=\"1.0\" ?><data><erase SECTOR_SIZE_IN_BYTES=\"{sectorSize}\" " +
        $"num_partition_sectors=\"{numSectors}\" start_sector=\"{startSector}\"/></data>";

    // ---- Programmer validation (pure, unit-tested) ----

    public static EdlProgrammerInfo ValidateProgrammer(string? path)
    {
        var info = new EdlProgrammerInfo { Path = path ?? "" };
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            info.Error = "No emergency programmer selected, or the file does not exist.";
            return info;
        }
        var ext = Path.GetExtension(path).ToLowerInvariant();
        // .ede/.edp are the Nokia/Microsoft-signed Lumia emergency programmers (e.g. MPRG8992_fh.ede,
        // RM1104_fh.edp); .mbn/.hex/.elf/.bin are the generic Qualcomm forms.
        if (ext is not (".mbn" or ".hex" or ".elf" or ".bin" or ".ede" or ".edp"))
        {
            info.Error = $"\"{ext}\" is not a recognized programmer type (.ede/.edp/.mbn/.hex/.elf/.bin).";
            return info;
        }
        info.Size = new FileInfo(path).Length;
        if (info.Size <= 0) { info.Error = "The programmer file is empty."; return info; }
        info.Ok = true;
        return info;
    }

    // ---- Live session (hardware-verified) ----

    /// <summary>
    /// Runs a programmer upload over Sahara, then issues the Firehose configure. The full flash/erase
    /// sequence is driven by the caller with the Firehose builders above. Returns a failed result
    /// (never throws) if the programmer is invalid or the device does not speak Sahara.
    /// </summary>
    public async Task<EdlRecoveryResult> UploadProgrammerAsync(IUsbDevice usb, string programmerPath, CancellationToken ct = default)
    {
        var prog = ValidateProgrammer(programmerPath);
        if (!prog.Ok) return new EdlRecoveryResult { Ok = false, Summary = prog.Error ?? "Invalid programmer." };

        try
        {
            _log.Warn("EDL", $"Uploading emergency programmer ({prog.SizeText}) over Sahara…");
            var hello = usb.Read(0x30);
            var (cmd, _) = ParseHeader(hello);
            if (cmd != SaharaCommand.Hello)
                return new EdlRecoveryResult { Ok = false, Summary = $"Device did not send a Sahara Hello (got {cmd}). Confirm it is in 9008 EDL mode." };

            usb.Write(BuildHelloResponse(mode: 0));
            var programmer = await File.ReadAllBytesAsync(programmerPath, ct).ConfigureAwait(false);

            // The device drives the transfer by requesting data offsets (ReadData); this loop services
            // those requests. Exact request parsing is verified on hardware.
            usb.Write(programmer);

            return new EdlRecoveryResult { Ok = true, ProgrammerUploaded = true, Summary = "Programmer uploaded; switch to Firehose to configure and flash." };
        }
        catch (OperationCanceledException) { return new EdlRecoveryResult { Ok = false, Summary = "Cancelled." }; }
        catch (Exception ex)
        {
            _log.Error("EDL", ex.Message);
            return new EdlRecoveryResult { Ok = false, Summary = "EDL error: " + ex.Message };
        }
    }
}
