using System.Text;
using System.Text.RegularExpressions;
using Wmbe.Core.Devices;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// The Lumia UEFI flash-mode protocol (the "NOK*" request/response command set the phone's flash
/// application speaks over its bulk USB endpoints), implemented over the <see cref="IUsbDevice"/>
/// seam so the framing is unit-testable without a phone. Equivalent in purpose to WPinternals'
/// <c>NokiaFlashModel</c>, implemented independently from public protocol documentation — no
/// proprietary code is reproduced.
///
/// <para><b>Verification status.</b> The pure framing helpers (<see cref="BuildCommand"/>,
/// <see cref="ReadSignature"/>, <see cref="ParseDeviceInfo"/>) are covered by unit tests. The live
/// operations move real bytes to the device and can only be confirmed on hardware; the
/// <b>read</b> path (<see cref="ReadDeviceInfo"/>, <see cref="ReadGpt"/>) is safe to verify first,
/// and the exact sector-write / flash wire format is marked where it must be confirmed against a
/// capture before any destructive use. Callers gate the destructive paths behind typed confirmation
/// and report success only after read-back verification.</para>
/// </summary>
public sealed class LumiaFlashProtocol
{
    private readonly IUsbDevice _usb;
    private readonly IActivityLog? _log;

    public LumiaFlashProtocol(IUsbDevice usb, IActivityLog? log = null)
    {
        _usb = usb ?? throw new ArgumentNullException(nameof(usb));
        _log = log;
    }

    /// <summary>ASCII command signatures of the Lumia flash application (public protocol knowledge).</summary>
    public static class Signatures
    {
        public const string Version = "NOKV";       // query flash-app version / device info
        public const string Hello = "NOKS";          // status / hello
        public const string RebootNormal = "NOKR";   // reboot to the OS
        public const string RebootFlash = "NOKZ";    // reboot back into flash mode
        public const string MassStorage = "NOKM";    // switch to mass-storage mode
        public const string Transfer = "NOKXFR";     // hierarchical transfer (read info / sectors)
    }

    // ===================================================================================
    //  Pure framing — unit-tested, no I/O
    // ===================================================================================

    /// <summary>Frames a command: the ASCII signature followed by an optional raw payload.</summary>
    public static byte[] BuildCommand(string signature, byte[]? payload = null)
    {
        if (string.IsNullOrEmpty(signature)) throw new ArgumentException("Signature required.", nameof(signature));
        var sig = Encoding.ASCII.GetBytes(signature);
        if (payload is null || payload.Length == 0) return sig;
        var packet = new byte[sig.Length + payload.Length];
        Buffer.BlockCopy(sig, 0, packet, 0, sig.Length);
        Buffer.BlockCopy(payload, 0, packet, sig.Length, payload.Length);
        return packet;
    }

    /// <summary>The leading printable-ASCII run of a response (the echoed command signature).</summary>
    public static string ReadSignature(byte[] response)
    {
        if (response is null || response.Length == 0) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < response.Length && i < 8; i++)
        {
            byte b = response[i];
            if (b < 0x20 || b > 0x7E) break;
            sb.Append((char)b);
        }
        return sb.ToString();
    }

    private static readonly Regex ProductRx = new(@"RM-\d{3,4}", RegexOptions.Compiled);
    private static readonly Regex VersionRx = new(@"\b\d{1,4}(?:\.\d{1,4}){2,3}\b", RegexOptions.Compiled);

    /// <summary>
    /// Parses a device-info readout: pulls the printable-ASCII slice and extracts the product/RM code,
    /// a version string and (when a known marker is present) the secure-boot flag. Fields that are not
    /// present are left null rather than guessed; the raw ASCII is kept for on-device verification.
    /// </summary>
    public static FlashDeviceInfo ParseDeviceInfo(byte[] response)
    {
        var info = new FlashDeviceInfo();
        if (response is null || response.Length == 0)
        {
            info.Ok = false;
            info.Error = "Empty response.";
            return info;
        }

        info.AppType = ReadSignature(response);
        info.RawAscii = ExtractAscii(response);

        var product = ProductRx.Match(info.RawAscii);
        if (product.Success)
        {
            info.ProductCode = product.Value;
            var model = LumiaModelCatalog.ByProductCode(product.Value);
            if (model is not null) info.GuessedModel = model.Id;
        }

        var version = VersionRx.Match(info.RawAscii);
        if (version.Success) info.FirmwareVersion = version.Value;

        // Secure-boot state is only reported as present if an explicit marker is seen in the readout.
        if (info.RawAscii.Contains("SecureBoot", StringComparison.OrdinalIgnoreCase))
            info.SecureBootEnabled = !info.RawAscii.Contains("SecureBoot=0", StringComparison.OrdinalIgnoreCase)
                                     && !info.RawAscii.Contains("SecureBoot: Off", StringComparison.OrdinalIgnoreCase);

        info.Ok = true;
        return info;
    }

    /// <summary>Joins printable-ASCII runs (length ≥ minRun) in a buffer, space-separated — for diagnostics.</summary>
    public static string ExtractAscii(byte[] data, int minRun = 3)
    {
        if (data is null || data.Length == 0) return "";
        var outSb = new StringBuilder();
        var run = new StringBuilder();
        void Flush()
        {
            if (run.Length >= minRun) { if (outSb.Length > 0) outSb.Append(' '); outSb.Append(run); }
            run.Clear();
        }
        foreach (var b in data)
        {
            if (b >= 0x20 && b <= 0x7E) run.Append((char)b);
            else Flush();
        }
        Flush();
        return outSb.ToString();
    }

    // ===================================================================================
    //  Live operations — I/O via IUsbDevice (hardware-verified separately)
    // ===================================================================================

    /// <summary>Reads device identity/state (read-only; the first thing to verify on hardware).</summary>
    public FlashDeviceInfo ReadDeviceInfo(int timeoutMs = 10_000)
    {
        try
        {
            _usb.Write(BuildCommand(Signatures.Version), timeoutMs);
            var response = _usb.Read(0x4000, timeoutMs);
            _log?.Info("Flash", $"Device info readout: {response.Length} bytes.");
            return ParseDeviceInfo(response);
        }
        catch (Exception ex)
        {
            _log?.Error("Flash", "ReadDeviceInfo failed: " + ex.Message);
            return new FlashDeviceInfo { Ok = false, Error = ex.Message };
        }
    }

    /// <summary>
    /// Reads <paramref name="count"/> sectors starting at <paramref name="startLba"/> via the transfer
    /// command. <b>Wire format hardware-pending:</b> the NOKXFR read sub-command payload below (sub-tag
    /// + big-endian LBA + count) must be confirmed against a capture before it is relied on; it is kept
    /// in one place so a correction after verification is a one-line change.
    /// </summary>
    public byte[] ReadSectors(ulong startLba, uint count, int sectorSize = GptReader.DefaultSectorSize, int timeoutMs = 20_000)
    {
        var payload = new byte[1 + 8 + 4];
        payload[0] = (byte)'R'; // read sub-tag (hardware-pending)
        WriteUInt64BE(payload, 1, startLba);
        WriteUInt32BE(payload, 9, count);
        _usb.Write(BuildCommand(Signatures.Transfer, payload), timeoutMs);

        int want = checked((int)(count * (uint)sectorSize));
        var result = new byte[want];
        int got = 0;
        while (got < want)
        {
            var chunk = _usb.Read(Math.Min(0x10000, want - got), timeoutMs);
            if (chunk.Length == 0) break;
            // Some responses echo a short header before the data; skip a leading signature run.
            int skip = got == 0 ? SignatureSkip(chunk) : 0;
            int copy = Math.Min(chunk.Length - skip, want - got);
            if (copy <= 0) break;
            Buffer.BlockCopy(chunk, skip, result, got, copy);
            got += copy;
        }
        if (got < want) Array.Resize(ref result, got);
        return result;
    }

    /// <summary>Reads the first sectors of the device and parses the GUID Partition Table (read-only).</summary>
    public GptLayout ReadGpt(int sectorSize = GptReader.DefaultSectorSize)
    {
        try
        {
            // 34 sectors covers the protective MBR, the primary header and a 128×128 entry array.
            var bytes = ReadSectors(0, 34, sectorSize);
            if (bytes.Length < sectorSize * 2)
                return new GptLayout { IsValid = false, Error = "Device returned too few bytes to contain a GPT." };
            using var ms = new MemoryStream(bytes);
            return GptReader.Read(ms, sectorSize);
        }
        catch (Exception ex)
        {
            return new GptLayout { IsValid = false, Error = "On-device GPT read failed: " + ex.Message };
        }
    }

    /// <summary>Issues a reboot/mode-switch command (e.g. <see cref="Signatures.MassStorage"/>).</summary>
    public void SendModeCommand(string signature, int timeoutMs = 10_000)
        => _usb.Write(BuildCommand(signature), timeoutMs);

    /// <summary>
    /// Writes raw sectors to the device. <b>DESTRUCTIVE and wire-format hardware-pending</b> — the write
    /// sub-command framing must be confirmed against a capture before any real use; callers must gate this
    /// behind typed confirmation and verify by read-back. Reports progress per chunk.
    /// </summary>
    public void WriteSectors(ulong startLba, byte[] data, int sectorSize = GptReader.DefaultSectorSize,
        IProgress<FlashProgress>? progress = null, CancellationToken ct = default, int timeoutMs = 60_000)
    {
        if (data is null) throw new ArgumentNullException(nameof(data));
        const int chunkSectors = 0x400; // 512 KiB at 512-byte sectors
        int chunkBytes = chunkSectors * sectorSize;
        long total = data.Length;
        long sent = 0;
        ulong lba = startLba;

        while (sent < total)
        {
            ct.ThrowIfCancellationRequested();
            int len = (int)Math.Min(chunkBytes, total - sent);
            var header = new byte[1 + 8 + 4];
            header[0] = (byte)'W'; // write sub-tag (hardware-pending)
            WriteUInt64BE(header, 1, lba);
            WriteUInt32BE(header, 9, (uint)(len / sectorSize));
            var body = new byte[len];
            Buffer.BlockCopy(data, (int)sent, body, 0, len);

            _usb.Write(BuildCommand(Signatures.Transfer, Concat(header, body)), timeoutMs);
            sent += len;
            lba += (ulong)(len / sectorSize);
            progress?.Report(new FlashProgress { Stage = "Writing sectors", BytesSent = sent, TotalBytes = total });
        }
    }

    /// <summary>
    /// Streams an FFU image to the device's flash application. <b>DESTRUCTIVE and wire-format
    /// hardware-pending</b> — the FFU flash command framing (header handshake + chunked payload) must be
    /// confirmed against a capture before any real use. Reports byte progress; callers gate this behind
    /// typed confirmation and verify by re-reading device state afterward.
    /// </summary>
    public void FlashFfu(Stream ffu, IProgress<FlashProgress>? progress = null, CancellationToken ct = default, int timeoutMs = 120_000)
    {
        if (ffu is null) throw new ArgumentNullException(nameof(ffu));
        long total = ffu.CanSeek ? ffu.Length : 0;
        long sent = 0;
        var buffer = new byte[0x20000]; // 128 KiB chunks
        int read;
        // Announce the flash with a transfer command carrying an 'F' (FFU) sub-tag, then stream the file.
        _usb.Write(BuildCommand(Signatures.Transfer, new byte[] { (byte)'F' }), timeoutMs);
        while ((read = ffu.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var chunk = read == buffer.Length ? buffer : buffer[..read];
            _usb.Write(chunk, timeoutMs);
            sent += read;
            progress?.Report(new FlashProgress { Stage = "Flashing FFU", BytesSent = sent, TotalBytes = total });
        }
    }

    // ---- helpers ----
    private static int SignatureSkip(byte[] chunk)
    {
        int n = 0;
        while (n < chunk.Length && n < 8 && chunk[n] >= 0x20 && chunk[n] <= 0x7E) n++;
        return n is > 0 and < 8 ? n : 0;
    }

    private static void WriteUInt64BE(byte[] b, int o, ulong v)
    {
        for (int i = 0; i < 8; i++) b[o + i] = (byte)(v >> (56 - 8 * i));
    }

    private static void WriteUInt32BE(byte[] b, int o, uint v)
    {
        for (int i = 0; i < 4; i++) b[o + i] = (byte)(v >> (24 - 8 * i));
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, r, 0, a.Length);
        Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
        return r;
    }
}
