using System.Text;
using Wmbe.Core.Devices;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// The read-only part of the Lumia UEFI USB protocol: the info query, firmware-version and product-code
/// reads, and the mode switches between the boot manager, the flash app and the phone-info app. These
/// are ASCII "NOK…" commands on the "Lumia BootMgr" WinUSB interface.
///
/// <para>Written for LES from the public description of the protocol in the open-source WPinternals
/// project (layout facts only; no code was copied). Every request LES may send is on
/// <see cref="AllowedCommands"/>. Nothing here writes to the phone's storage, changes its security
/// state or flashes it, and <see cref="LumiaUefiSession"/> refuses anything that isn't on the list.</para>
///
/// <para>Not yet verified on hardware except where docs/ON_DEVICE_TEST_PROCEDURES.md says so.</para>
/// </summary>
public static class LumiaUefiProtocol
{
    /// <summary>Interface GUID of the "Lumia BootMgr" device (045E:0A02) on this PC; WPinternals uses the same one.</summary>
    public static readonly Guid InterfaceGuid = new("9E3BD5F7-9690-4FCC-8810-3E2650CD6ECC");

    public const string InfoQuery = "NOKV";
    public const string ReadParamPrefix = "NOKXFR";
    public const string PhoneInfoPrefix = "NOKXPH";
    public const string LegacyPhoneInfo = "NOKH";
    public const string SwitchToFlashApp = "NOKXCBF";
    public const string SwitchToPhoneInfoApp = "NOKXCBP";
    public const string SwitchToWindows = "NOKXCBW";
    public const string ContinueBoot = "NOKA";
    public const string Unsupported = "NOKU";

    /// <summary>
    /// Every request prefix LES may send. Read-only queries plus mode switches; no flash, write, unlock,
    /// relock, emergency-mode or security-provisioning command is here, and none may be added without a
    /// documented safety review.
    /// </summary>
    public static readonly IReadOnlyList<string> AllowedCommands = new[]
    {
        InfoQuery, ReadParamPrefix, PhoneInfoPrefix, LegacyPhoneInfo,
        SwitchToFlashApp, SwitchToPhoneInfoApp, SwitchToWindows, ContinueBoot
    };

    /// <summary>Flash-app parameters LES reads (all read-only).</summary>
    public static readonly IReadOnlyList<string> ReadableParams = new[] { "FVER" };

    /// <summary>Phone-info variables LES reads. IMEI is deliberately not read.</summary>
    public static readonly IReadOnlyList<string> PhoneInfoVariables = new[] { "TYPE", "CTR" };

    // ---------------------------------------------------------------- requests

    public static byte[] InfoRequest() => Encoding.ASCII.GetBytes(InfoQuery);

    /// <summary>11 bytes: "NOKXFR", a zero byte, then the 4-character parameter name, zero-padded.</summary>
    public static byte[] ReadParamRequest(string name)
    {
        if (!ReadableParams.Contains(name)) throw new ArgumentException($"LES doesn't read parameter \"{name}\".", nameof(name));
        var req = new byte[11];
        Encoding.ASCII.GetBytes(ReadParamPrefix).CopyTo(req, 0);
        var n = Encoding.ASCII.GetBytes(name);
        Array.Copy(n, 0, req, 7, Math.Min(4, n.Length));
        return req;
    }

    /// <summary>16 bytes: "NOKXPH", the variable name, a terminating zero, zero-padded.</summary>
    public static byte[] PhoneInfoRequest(string variable)
    {
        if (!PhoneInfoVariables.Contains(variable)) throw new ArgumentException($"LES doesn't read variable \"{variable}\".", nameof(variable));
        var req = new byte[16];
        Encoding.ASCII.GetBytes(PhoneInfoPrefix).CopyTo(req, 0);
        var n = Encoding.ASCII.GetBytes(variable);
        Array.Copy(n, 0, req, 6, Math.Min(9, n.Length));
        return req;
    }

    public static byte[] LegacyPhoneInfoRequest() => Encoding.ASCII.GetBytes(LegacyPhoneInfo);

    /// <summary>7-byte extended switch: "NOKXCB" plus the target letter (F flash app, P phone-info app, W Windows).</summary>
    public static byte[] SwitchRequest(string command)
    {
        if (command is not (SwitchToFlashApp or SwitchToPhoneInfoApp or SwitchToWindows))
            throw new ArgumentException($"\"{command}\" isn't a switch LES sends.", nameof(command));
        return Encoding.ASCII.GetBytes(command);
    }

    public static byte[] ContinueBootRequest() => Encoding.ASCII.GetBytes(ContinueBoot);

    /// <summary>
    /// True only for the exact request shapes LES builds: the 4-byte commands, the three 7-byte switches,
    /// a ReadParam for an allowed parameter and a phone-info read for an allowed variable.
    /// </summary>
    public static bool IsAllowed(byte[]? request)
    {
        if (request is null || request.Length < 4) return false;
        string Head(int n) => request.Length >= n ? Encoding.ASCII.GetString(request, 0, n) : "";
        string Name(int start, int max) => Encoding.ASCII.GetString(request, start, Math.Min(max, request.Length - start)).Split('\0')[0];

        return request.Length switch
        {
            4 => Head(4) is InfoQuery or LegacyPhoneInfo or ContinueBoot,
            7 => Head(7) is SwitchToFlashApp or SwitchToPhoneInfoApp or SwitchToWindows,
            11 => Head(6) == ReadParamPrefix && request[6] == 0 && ReadableParams.Contains(Name(7, 4)),
            16 => Head(6) == PhoneInfoPrefix && PhoneInfoVariables.Contains(Name(6, 10)),
            _ => false
        };
    }

    // ---------------------------------------------------------------- replies

    /// <summary>
    /// Parses the reply to NOKV. Layout: 0–3 "NOKV"; 5 app type; 6–7 protocol version; 8–9 app version;
    /// 10 subblock count; subblocks from 11, each a 1-byte ID, a 2-byte big-endian payload length and the
    /// payload. Subblock IDs mean different things per app, so only the ones LES knows for that app are decoded.
    /// </summary>
    public static LumiaUefiInfo ParseInfo(byte[]? r)
    {
        var info = new LumiaUefiInfo();
        if (r is null || r.Length < 4) { info.Error = "The phone didn't answer the info query."; return info; }
        var sig = Encoding.ASCII.GetString(r, 0, 4);
        if (sig == Unsupported) { info.Unsupported = true; info.Error = "The phone's UEFI app doesn't support the info query."; return info; }
        if (sig != InfoQuery) { info.Error = $"Unexpected reply \"{Printable(r, 8)}\"."; return info; }
        if (r.Length < 10) { info.Error = $"Reply too short ({r.Length} bytes)."; return info; }

        info.App = r[5] is >= 1 and <= 3 ? (LumiaUefiApp)r[5] : LumiaUefiApp.Unknown;
        info.ProtocolMajor = r[6]; info.ProtocolMinor = r[7];
        info.AppMajor = r[8]; info.AppMinor = r[9];
        info.Ok = true;
        if (r.Length < 11) return info;

        int count = r[10], off = 11;
        for (int i = 0; i < count && off + 3 <= r.Length; i++)
        {
            byte id = r[off];
            int len = (r[off + 1] << 8) | r[off + 2];
            int p = off + 3;
            if (p + len > r.Length) break; // truncated reply: keep what was decoded
            var payload = new ReadOnlySpan<byte>(r, p, len);
            if (!Decode(info, id, payload)) info.OtherSubblocks.Add(id);
            off = p + len;
        }
        return info;
    }

    private static bool Decode(LumiaUefiInfo info, byte id, ReadOnlySpan<byte> v)
    {
        if (id == 0x01 && v.Length >= 4) { info.TransferSize = U32(v); return true; }
        if (id == 0x1F && v.Length >= 1) { info.MmosOverUsb = v[0] == 1; return true; }
        if (id == 0x20) return true; // CRC header info; nothing to show

        if (info.App == LumiaUefiApp.BootManager)
        {
            if (id == 0x04 && v.Length >= 4) { info.FlashAppVersion = $"protocol {v[0]}.{v[1]}, app {v[2]}.{v[3]}"; return true; }
            return false;
        }
        if (info.App != LumiaUefiApp.FlashApp) return false;

        switch (id)
        {
            case 0x02 when v.Length >= 4: info.WriteBufferSize = U32(v); return true;
            case 0x03 when v.Length >= 4: info.EmmcSectors = U32(v); return true;
            case 0x04 when v.Length >= 4: info.SdCardSectors = U32(v); return true;
            case 0x05: info.PlatformId = Encoding.ASCII.GetString(v).Trim(' ', '\0'); return true;
            case 0x0D when v.Length >= 2: info.AsyncSupport = v[1] == 1; return true;
            // SecureFfuSupportedProtocolMask: version byte, then a big-endian u16 mask.
            case 0x10 when v.Length >= 3: info.SecureFfuProtocolMask = (ushort)((v[1] << 8) | v[2]); return true;
            case 0x0F when v.Length >= 8:
                info.Security = new LumiaSecurityState
                {
                    PlatformSecureBoot = v[1] == 1,
                    SecureFfu = v[2] == 1,
                    JtagDisabled = v[3] == 1,
                    RdcPresent = v[4] == 1,
                    Authenticated = v[5] is 1 or 2,
                    UefiSecureBoot = v[6] == 1,
                    SecondaryHardwareKey = v[7] == 1
                };
                return true;
            default: return false;
        }
    }

    /// <summary>Reply to NOKXFR: payload length at 0x10, payload from 0x11. Null when absent or malformed.</summary>
    public static byte[]? ParseReadParam(byte[]? r)
    {
        if (r is null || r.Length < 0x11 || IsUnsupported(r)) return null;
        int len = r[0x10];
        if (0x11 + len > r.Length) return null;
        return r.AsSpan(0x11, len).ToArray();
    }

    /// <summary>Reply to NOKXPH: big-endian length at 6, ASCII value from 8.</summary>
    public static string? ParsePhoneInfoValue(byte[]? r)
    {
        if (r is null || r.Length < 8 || IsUnsupported(r)) return null;
        int len = (r[6] << 8) | r[7];
        if (len == 0 || 8 + len > r.Length) return null;
        var s = Encoding.ASCII.GetString(r, 8, len).Trim(' ', '\0');
        return s.Length == 0 ? null : s;
    }

    /// <summary>Reply to the older NOKH: big-endian length at 4, then "KEY: value" lines from 8.</summary>
    public static Dictionary<string, string> ParseLegacyPhoneInfo(byte[]? r)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (r is null || r.Length < 8 || IsUnsupported(r)) return map;
        int len = Math.Min((r[4] << 8) | r[5], r.Length - 8);
        if (len <= 0) return map;
        foreach (var line in Encoding.ASCII.GetString(r, 8, len).Split('\n', '\r', '\0'))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (key.Length > 0 && value.Length > 0) map[key] = value;
        }
        return map;
    }

    /// <summary>Reply to an extended switch: "NOKU" means unsupported; a non-zero big-endian status at 6–7 is an error.</summary>
    public static (bool Ok, string? Error) ParseSwitchReply(byte[]? r)
    {
        if (r is null || r.Length == 0) return (true, null); // the phone may drop the link as it switches
        if (IsUnsupported(r)) return (false, "The phone doesn't support this switch.");
        if (r.Length >= 8)
        {
            int status = (r[6] << 8) | r[7];
            if (status != 0) return (false, $"The phone refused the switch (status 0x{status:X4}).");
        }
        return (true, null);
    }

    public static bool IsUnsupported(byte[] r) => r.Length >= 4 && Encoding.ASCII.GetString(r, 0, 4) == Unsupported;

    private static uint U32(ReadOnlySpan<byte> v) => (uint)(v[0] << 24 | v[1] << 16 | v[2] << 8 | v[3]);

    private static string Printable(byte[] r, int max)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < r.Length && i < max; i++) sb.Append(r[i] is >= 0x20 and <= 0x7E ? (char)r[i] : '.');
        return sb.ToString();
    }
}

/// <summary>
/// One open connection to the phone's UEFI app. Only sends requests on <see cref="LumiaUefiProtocol.AllowedCommands"/>.
/// </summary>
public sealed class LumiaUefiSession : IDisposable
{
    private readonly IUsbDevice _usb;
    public LumiaUefiSession(IUsbDevice usb) => _usb = usb ?? throw new ArgumentNullException(nameof(usb));

    public int TimeoutMs { get; set; } = 3000;

    private byte[] Exchange(byte[] request)
    {
        Guard(request);
        _usb.Write(request, TimeoutMs);
        return _usb.Read(0x8000, TimeoutMs);
    }

    private void SendOnly(byte[] request)
    {
        Guard(request);
        _usb.Write(request, TimeoutMs);
    }

    private static void Guard(byte[] request)
    {
        if (!LumiaUefiProtocol.IsAllowed(request))
            throw new InvalidOperationException("LES refused to send a command that isn't on its read-only allow-list.");
    }

    public LumiaUefiInfo QueryInfo()
    {
        try { return LumiaUefiProtocol.ParseInfo(Exchange(LumiaUefiProtocol.InfoRequest())); }
        catch (Exception ex) when (ex is UsbTransferException or IOException)
        { return new LumiaUefiInfo { Error = ex.Message }; }
    }

    /// <summary>Firmware version (flash app only). Null when the phone doesn't answer.</summary>
    public string? ReadFirmwareVersion()
    {
        try
        {
            var v = LumiaUefiProtocol.ParseReadParam(Exchange(LumiaUefiProtocol.ReadParamRequest("FVER")));
            var s = v is null ? null : Encoding.ASCII.GetString(v).Trim(' ', '\0');
            return string.IsNullOrEmpty(s) ? null : s;
        }
        catch (UsbTransferException) { return null; }
    }

    /// <summary>Reads TYPE and CTR from the phone-info app.</summary>
    public LumiaProductReadout ReadProduct(int protocolMajor)
    {
        var result = new LumiaProductReadout();
        try
        {
            if (protocolMajor >= 2)
            {
                result.ProductType = LumiaUefiProtocol.ParsePhoneInfoValue(Exchange(LumiaUefiProtocol.PhoneInfoRequest("TYPE")));
                result.ProductCode = LumiaUefiProtocol.ParsePhoneInfoValue(Exchange(LumiaUefiProtocol.PhoneInfoRequest("CTR")));
            }
            else
            {
                var map = LumiaUefiProtocol.ParseLegacyPhoneInfo(Exchange(LumiaUefiProtocol.LegacyPhoneInfoRequest()));
                result.ProductType = map.GetValueOrDefault("TYPE");
                result.ProductCode = map.GetValueOrDefault("CTR");
            }
        }
        catch (UsbTransferException ex) { result.Error = ex.Message; return result; }

        result.Model = LumiaModelCatalog.ByProductCode(LumiaPhoneIdentity.FindRmCode(result.ProductType));
        result.Ok = result.ProductType is not null;
        if (!result.Ok) result.Error ??= "The phone-info app didn't return a product type.";
        return result;
    }

    public (bool Ok, string? Error) Switch(string command)
    {
        try { return LumiaUefiProtocol.ParseSwitchReply(Exchange(LumiaUefiProtocol.SwitchRequest(command))); }
        catch (UsbTransferException) { return (true, null); } // the link usually drops as the phone switches
    }

    /// <summary>Lets the boot manager or phone-info app carry on booting (no reply expected).</summary>
    public void ContinueBooting() => SendOnly(LumiaUefiProtocol.ContinueBootRequest());

    public void Dispose() => _usb.Dispose();
}
