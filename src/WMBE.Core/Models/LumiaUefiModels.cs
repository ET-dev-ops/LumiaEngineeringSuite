using System.Text.RegularExpressions;

namespace Wmbe.Core.Models;

/// <summary>
/// Which UEFI application answers on the phone's "Lumia BootMgr" USB interface. The value is byte 5 of
/// the reply to the info query (NOKV).
/// </summary>
public enum LumiaUefiApp
{
    Unknown = 0,
    /// <summary>The boot manager: present for a moment on every boot, then it carries on into Windows.</summary>
    BootManager = 1,
    /// <summary>The flash application: "flash mode", where the phone stays until told otherwise.</summary>
    FlashApp = 2,
    /// <summary>The phone-info application, which answers product type and product code.</summary>
    PhoneInfoApp = 3
}

/// <summary>The security block (subblock 0x0F) of the flash app's info reply. One byte per flag.</summary>
public sealed class LumiaSecurityState
{
    public bool PlatformSecureBoot { get; init; }
    public bool SecureFfu { get; init; }
    public bool JtagDisabled { get; init; }
    public bool RdcPresent { get; init; }
    public bool Authenticated { get; init; }
    public bool UefiSecureBoot { get; init; }
    public bool SecondaryHardwareKey { get; init; }

    /// <summary>
    /// WPinternals' "effective bootloader security": on unless the phone is authenticated, has an RDC
    /// certificate, or has secure FFU turned off.
    /// </summary>
    public bool BootloaderSecure => !(Authenticated || RdcPresent || !SecureFfu);
}

/// <summary>What the phone's UEFI application reported to the info query (read-only).</summary>
public sealed class LumiaUefiInfo
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    /// <summary>The application answered "NOKU" (it doesn't know the command).</summary>
    public bool Unsupported { get; set; }

    public LumiaUefiApp App { get; set; }
    public int ProtocolMajor { get; set; }
    public int ProtocolMinor { get; set; }
    public int AppMajor { get; set; }
    public int AppMinor { get; set; }

    public uint? TransferSize { get; set; }
    public uint? WriteBufferSize { get; set; }
    /// <summary>
    /// SecureFfuSupportedProtocolMask (NOKV subblock 0x10): which secure-FFU flash protocols the phone
    /// accepts. Bits: 1=SyncV1, 2=AsyncV1, 4=SyncV2, 8=AsyncV2, 16=AsyncV3. Null when the phone didn't
    /// report it (older flash app) — then a V1 flash is the safe assumption.
    /// </summary>
    public ushort? SecureFfuProtocolMask { get; set; }
    /// <summary>True when the phone advertises the SyncV2 secure-FFU flash protocol (mask bit 4).</summary>
    public bool SupportsSecureFlashV2 => (SecureFfuProtocolMask & 0x04) != 0;
    public uint? EmmcSectors { get; set; }
    public uint? SdCardSectors { get; set; }
    /// <summary>e.g. "Microsoft.MSM8992.P6218.1.1".</summary>
    public string? PlatformId { get; set; }
    public bool? AsyncSupport { get; set; }
    public bool? MmosOverUsb { get; set; }
    public LumiaSecurityState? Security { get; set; }
    /// <summary>Boot manager only: the flash app version it carries ("protocol major.minor / app major.minor").</summary>
    public string? FlashAppVersion { get; set; }
    /// <summary>Firmware version (flash-app parameter FVER), when it was read.</summary>
    public string? FirmwareVersion { get; set; }
    /// <summary>Subblock IDs LES saw but doesn't decode, for the log.</summary>
    public List<byte> OtherSubblocks { get; } = new();

    private static readonly Regex SocRx = new(@"MSM\d{4}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>"MSM8992" (Lumia 950) or "MSM8994" (Lumia 950 XL), from the platform ID.</summary>
    public string? Soc => PlatformId is { } id && SocRx.Match(id) is { Success: true } m ? m.Value.ToUpperInvariant() : null;

    /// <summary>The model the platform ID's SoC belongs to. Tells a 950 from a 950 XL, not single from dual SIM.</summary>
    public LumiaModelDescriptor? Model => LumiaModelCatalog.BySocPlatform(Soc);

    public long? EmmcBytes => EmmcSectors is uint s ? (long)s * 512 : null;

    public string AppText => App switch
    {
        LumiaUefiApp.BootManager => "Boot manager",
        LumiaUefiApp.FlashApp => "Flash app",
        LumiaUefiApp.PhoneInfoApp => "Phone-info app",
        _ => "Unknown app"
    };

    public string VersionText => $"protocol {ProtocolMajor}.{ProtocolMinor}, app {AppMajor}.{AppMinor}";

    public string BootloaderText => Security is null
        ? "not reported in this mode"
        : Security.BootloaderSecure ? "Enabled (bootloader locked)" : "Disabled (bootloader unlocked)";

    public string Summary => !Ok
        ? $"Info query failed: {Error}"
        : $"{AppText} ({VersionText})" +
          (PlatformId is null ? "" : $" · {PlatformId}") +
          (Security is null ? "" : $" · bootloader security {(Security.BootloaderSecure ? "enabled" : "disabled")}");
}

/// <summary>Product type and code, read from the phone-info application.</summary>
public sealed class LumiaProductReadout
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    /// <summary>"RM-1104" etc. (variable TYPE).</summary>
    public string? ProductType { get; set; }
    /// <summary>The product code, e.g. "059X4S9" (variable CTR).</summary>
    public string? ProductCode { get; set; }
    public LumiaModelDescriptor? Model { get; set; }
    /// <summary>A note about the phone's state afterwards (e.g. it didn't return to flash mode).</summary>
    public string? Note { get; set; }
}

/// <summary>Outcome of interrupt-boot, restart or another boot-manager action.</summary>
public sealed class LumiaBootActionResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public LumiaUefiInfo? Info { get; init; }
}
