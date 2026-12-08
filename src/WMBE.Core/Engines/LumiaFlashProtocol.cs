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
    //  Secure-FFU flash framing (NOKXFS) — pure, unit-tested
    //
    //  The real wire format of a signed-FFU flash, reconstructed from the documented framing of
    //  WPinternals' LumiaFlashAppModel.FlashFFU (byte offsets only, no code copied); see
    //  docs/features/LUMIA_FLASH.md. All multi-byte fields are BIG-ENDIAN; the reply result code is a
    //  big-endian u16 at bytes 6-7 (0 = OK). This is a *signed* flash — no exploit or signature-skip
    //  bit is set (every option byte is 0), exactly as WPinternals and thor2 do it. These builders
    //  replace the earlier guessed FFU framing; they remain NOT hardware-tested.
    // ===================================================================================

    /// <summary>Secure-FFU flash command signature.</summary>
    public const string SecureFlashSignature = "NOKXFS";

    // SecureFfuSupportedProtocolMask bits (reported in the NOKV info readout, subblock 0x10).
    public const int ProtocolSyncV1 = 1;
    public const int ProtocolAsyncV1 = 2;
    public const int ProtocolSyncV2 = 4;
    public const int ProtocolAsyncV2 = 8;
    public const int ProtocolAsyncV3 = 16;

    /// <summary>
    /// The FFU header packet (WPinternals' SendFfuHeaderV1 — used for every protocol version). Total
    /// 0x20 + <paramref name="ffuHeaderBytes"/>.Length; carries the first H bytes of the FFU file.
    /// </summary>
    public static byte[] BuildFfuHeaderV1(byte[] ffuHeaderBytes)
    {
        if (ffuHeaderBytes is null) throw new ArgumentNullException(nameof(ffuHeaderBytes));
        int h = ffuHeaderBytes.Length;
        var p = new byte[0x20 + h];
        WriteAscii(p, SecureFlashSignature);        // 0x00
        WriteUInt16BE(p, 0x06, (ushort)ProtocolSyncV1); // 0x06 protocol = SyncV1 (1)
        p[0x08] = 0;                                 // progress
        p[0x0B] = 1;                                 // subblock count
        WriteUInt32BE(p, 0x0C, 0x0B);                // subblock type
        WriteUInt32BE(p, 0x10, (uint)(h + 0x0C));    // subblock length
        WriteUInt32BE(p, 0x14, 0);                   // header type
        WriteUInt32BE(p, 0x18, (uint)h);             // payload (header) length
        p[0x1C] = 0;                                 // options (0 — no skip)
        Buffer.BlockCopy(ffuHeaderBytes, 0, p, 0x20, h);
        return p;
    }

    /// <summary>The V1 payload-chunk packet (SyncV1 phones). Total 0x1C + data.Length.</summary>
    public static byte[] BuildFfuPayloadV1(byte[] data, int progressPercent)
    {
        if (data is null) throw new ArgumentNullException(nameof(data));
        int n = data.Length;
        var p = new byte[0x1C + n];
        WriteAscii(p, SecureFlashSignature);
        WriteUInt16BE(p, 0x06, (ushort)ProtocolSyncV1);
        p[0x08] = ClampProgress(progressPercent);
        p[0x0B] = 1;
        WriteUInt32BE(p, 0x0C, 0x0C);                // subblock type
        WriteUInt32BE(p, 0x10, (uint)(n + 8));       // subblock length
        WriteUInt32BE(p, 0x14, (uint)n);             // payload length
        p[0x18] = 0;                                 // data options (bit0 = verify; off)
        Buffer.BlockCopy(data, 0, p, 0x1C, n);
        return p;
    }

    /// <summary>The V2 payload-chunk packet (SyncV2 phones). Total 0x20 + data.Length.</summary>
    public static byte[] BuildFfuPayloadV2(byte[] data, int progressPercent)
    {
        if (data is null) throw new ArgumentNullException(nameof(data));
        int n = data.Length;
        var p = new byte[0x20 + n];
        WriteAscii(p, SecureFlashSignature);
        WriteUInt16BE(p, 0x06, (ushort)ProtocolSyncV2); // 4
        p[0x08] = ClampProgress(progressPercent);
        p[0x0B] = 1;
        WriteUInt32BE(p, 0x0C, 0x1B);                // subblock type
        WriteUInt32BE(p, 0x10, (uint)(n + 0x0C));    // subblock length
        WriteUInt32BE(p, 0x14, (uint)n);             // payload length
        p[0x18] = 0;                                 // data options
        Buffer.BlockCopy(data, 0, p, 0x20, n);
        return p;
    }

    /// <summary>
    /// The V2 FFU-header packet (WPinternals' SendFfuHeaderV2). Total 0x3C + part.Length. Unlike the V1
    /// header this carries a <em>declared</em> total header length plus a byte offset, so a header can be
    /// streamed in parts. The Spec B custom-flash exploit abuses exactly that: declaring a larger total
    /// than the data sent keeps the phone from processing the header, while the writes at increasing
    /// offsets overrun the partial-header pool buffer into the already-validated hash/descriptor tables.
    /// Subblock type 0x21; options at 0x1C; offset at 0x1D; part length at 0x21; no-erase at 0x25.
    /// </summary>
    public static byte[] BuildFfuHeaderV2(uint totalHeaderLength, uint offset, byte[] part, byte options = 0)
    {
        if (part is null) throw new ArgumentNullException(nameof(part));
        int n = part.Length;
        var p = new byte[0x3C + n];
        WriteAscii(p, SecureFlashSignature);
        WriteUInt16BE(p, 0x06, (ushort)ProtocolSyncV2);
        p[0x08] = 0;                                 // progress
        p[0x0B] = 1;                                 // subblock count
        WriteUInt32BE(p, 0x0C, 0x21);                // subblock type (header v2)
        WriteUInt32BE(p, 0x10, (uint)(n + 0x28));    // subblock length
        WriteUInt32BE(p, 0x14, 0);                   // header type
        WriteUInt32BE(p, 0x18, totalHeaderLength);   // declared total header length
        p[0x1C] = options;                           // options (SkipSignatureCheck etc.)
        WriteUInt32BE(p, 0x1D, offset);              // offset of this part within the header
        WriteUInt32BE(p, 0x21, (uint)n);             // part length
        p[0x25] = 0;                                 // no erase
        Buffer.BlockCopy(part, 0, p, 0x3C, n);
        return p;
    }

    /// <summary>"NOKXFFS" — start async flash mode (allocates the phone's USB async buffers; 14 bytes).</summary>
    public static byte[] BuildAsyncFlashStart()
    {
        var p = new byte[14];
        WriteAscii(p, SecureFlashSignature + "FS");  // NOKXF + "FS"
        p[8] = 1;                                    // protocol version
        p[9] = 0;                                    // protocol type
        return p;
    }

    /// <summary>"NOKXFFE" — end async flash mode (7 bytes). Needed on some phones (e.g. Lumia 640) before replies arrive.</summary>
    public static byte[] BuildAsyncFlashEnd() => Encoding.ASCII.GetBytes(SecureFlashSignature + "FE");

    /// <summary>"NOKD" — disable the flash app's reboot timeout, so the phone stays put between exploit attempts.</summary>
    public static byte[] BuildDisableTimeout() => Encoding.ASCII.GetBytes("NOKD");

    /// <summary>"NOKT" — read the GPT chunk (the MBR + GPT at the start of the eMMC).</summary>
    public static byte[] BuildGetGpt() => Encoding.ASCII.GetBytes("NOKT");

    /// <summary>
    /// Parses a NOKT reply into a chunk-sized GPT buffer: the reply carries the first 0x4400 bytes of the
    /// disk (MBR + GPT header + entries) starting at offset 8; the rest of the chunk is zero-filled.
    /// Throws <see cref="UsbTransferException"/> on a short reply or a non-zero device error.
    /// </summary>
    public static byte[] ParseGptChunk(byte[]? reply, int chunkSize)
    {
        if (chunkSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSize));
        if (reply is null || reply.Length < 0x4408)
            throw new UsbTransferException("The phone didn't return a GPT chunk (short or empty NOKT reply).");
        var (code, error) = ParseFlashReply(reply);
        if (code != 0) throw new UsbTransferException("GPT read failed: " + error);
        var chunk = new byte[chunkSize];
        Buffer.BlockCopy(reply, 8, chunk, 0, Math.Min(0x4400, chunk.Length));
        return chunk;
    }

    /// <summary>
    /// Reads the result of a flash reply: big-endian u16 at bytes 6-7 (0 = OK). A 4-byte reply to a
    /// header means "not supported". Returns (code, human-error-or-null).
    /// </summary>
    public static (ushort Code, string? Error) ParseFlashReply(byte[]? reply)
    {
        if (reply is null || reply.Length == 0) return (0xFFFF, "The phone didn't reply (the connection may have dropped).");
        if (reply.Length == 4) return (0xFFFF, "The phone rejected the request as not supported.");
        if (reply.Length < 8) return (0xFFFF, $"Short flash reply ({reply.Length} bytes).");
        ushort code = (ushort)((reply[6] << 8) | reply[7]);
        return (code, code == 0 ? null : DescribeFlashError(code));
    }

    /// <summary>True when a flash reply reports success (result code 0).</summary>
    public static bool IsFlashOk(byte[]? reply) => ParseFlashReply(reply).Code == 0;

    /// <summary>Human text for a flash-app error code (from the documented NOKXFS error set).</summary>
    public static string DescribeFlashError(ushort code) => code switch
    {
        0x0000 => "OK",
        0x0012 => "Authentication required (the bootloader wouldn't accept this flash).",
        0x1100 => "Invalid signature — the FFU isn't signed for this phone.",
        0x1106 => "Security-header validation failed.",
        0x1003 => "Hash mismatch — the FFU data didn't verify.",
        0x1004 => "Security-header import missing.",
        0x0004 => "Flash write failed on the device.",
        0x000D => "Flash verify failed on the device.",
        0x100B => "Too much payload data.",
        0x1007 => "The payload didn't contain all the expected data.",
        _ => $"Flash error 0x{code:X4}."
    };

    private static byte ClampProgress(int p) => (byte)Math.Clamp(p, 0, 100);
    private static void WriteAscii(byte[] buf, string s) => Encoding.ASCII.GetBytes(s).CopyTo(buf, 0);
    private static void WriteUInt16BE(byte[] buf, int off, ushort v) { buf[off] = (byte)(v >> 8); buf[off + 1] = (byte)v; }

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
    /// Flashes a signed FFU to the device's flash application over the real secure-flash protocol
    /// (<c>NOKXFS</c>): send the FFU header packet, then stream the chunk payload with synchronous acks,
    /// choosing the V1 or V2 payload framing from the phone's advertised protocol mask. This is a
    /// <b>signed</b> flash — no exploit or signature-skip bit is set — exactly what WPinternals and thor2
    /// do; it does not require an unlocked bootloader. The FFU file is read-only.
    ///
    /// <para><b>DESTRUCTIVE and NOT hardware-tested.</b> The framing is reconstructed from WPinternals'
    /// documented byte layout, not confirmed against a live capture. Each packet's reply is checked
    /// (<see cref="IsFlashOk"/>); a non-OK reply aborts with the device's error text. Callers gate this
    /// behind a typed confirmation and verify by re-reading device state afterward. Does not reboot the
    /// phone — the caller verifies first, then reboots via <see cref="Signatures.RebootNormal"/>.</para>
    /// </summary>
    public void FlashFfu(string ffuPath, IProgress<FlashProgress>? progress = null, CancellationToken ct = default, int timeoutMs = 120_000)
    {
        if (string.IsNullOrEmpty(ffuPath)) throw new ArgumentException("FFU path required.", nameof(ffuPath));

        var layout = FfuFlashPlanner.Plan(ffuPath);
        if (!layout.Ok) throw new UsbTransferException("Cannot flash this FFU: " + layout.Error);

        // Which secure-flash protocol does the phone accept? (NOKV subblock 0x10.)
        _usb.Write(BuildCommand(Signatures.Version), timeoutMs);
        var info = LumiaUefiProtocol.ParseInfo(_usb.Read(0x4000, timeoutMs));
        ushort mask = info.SecureFfuProtocolMask ?? (ushort)ProtocolSyncV1; // older flash apps: assume V1
        bool useV2 = (mask & ProtocolSyncV2) != 0;
        if ((mask & (ProtocolSyncV1 | ProtocolSyncV2)) == 0)
            throw new UsbTransferException($"The phone doesn't advertise a supported secure-flash protocol (mask 0x{mask:X4}).");

        _log?.Info("Flash", $"Native FFU flash: {layout.TotalChunkCount} × {layout.ChunkSize}-byte chunks, " +
                            $"{(useV2 ? "SyncV2" : "SyncV1")} framing, platform {layout.PlatformId}.");

        using var fs = File.OpenRead(ffuPath);
        long total = layout.FlashBytes;

        // 1) FFU header packet — the first H bytes of the file.
        var header = ReadExactly(fs, layout.HeaderLength);
        SendAndCheck(BuildFfuHeaderV1(header), "FFU header", timeoutMs);
        long sent = header.Length;
        progress?.Report(new FlashProgress { Stage = "Flashing FFU", BytesSent = sent, TotalBytes = total });

        // 2) Chunk payload — one chunk per packet, each acknowledged before the next.
        var chunk = new byte[layout.ChunkSize];
        for (int n = 0; n < layout.TotalChunkCount; n++)
        {
            ct.ThrowIfCancellationRequested();
            FillExactly(fs, chunk);
            int pct = (int)((long)(n + 1) * 100 / layout.TotalChunkCount);
            var packet = useV2 ? BuildFfuPayloadV2(chunk, pct) : BuildFfuPayloadV1(chunk, pct);
            SendAndCheck(packet, $"chunk {n + 1}/{layout.TotalChunkCount}", timeoutMs);
            sent += chunk.Length;
            progress?.Report(new FlashProgress { Stage = "Flashing FFU", BytesSent = sent, TotalBytes = total });
        }
    }

    /// <summary>Writes a packet and throws with the device's error text if its reply isn't OK.</summary>
    private void SendAndCheck(byte[] packet, string what, int timeoutMs)
    {
        _usb.Write(packet, timeoutMs);
        var reply = _usb.Read(0x1000, timeoutMs);
        var (code, error) = ParseFlashReply(reply);
        if (code != 0) throw new UsbTransferException($"Flash failed at {what}: {error}");
    }

    private static byte[] ReadExactly(Stream s, long count)
    {
        var buf = new byte[checked((int)count)];
        FillExactly(s, buf);
        return buf;
    }

    private static void FillExactly(Stream s, byte[] buf)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = s.Read(buf, read, buf.Length - read);
            if (n <= 0) throw new UsbTransferException("The FFU file ended before the expected number of bytes was read.");
            read += n;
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
