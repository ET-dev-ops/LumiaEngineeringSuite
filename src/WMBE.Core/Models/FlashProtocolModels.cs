namespace Wmbe.Core.Models;

/// <summary>
/// Device identity/state read from a Lumia in UEFI flash mode (the NOKV/NOKXFR readout). Fields that
/// could not be parsed from a given unit's response stay null rather than being guessed.
/// </summary>
public sealed class FlashDeviceInfo
{
    public bool Ok { get; set; }
    public string? Error { get; set; }

    /// <summary>The flash-app signature echoed in the response (e.g. the command acknowledgement).</summary>
    public string? AppType { get; set; }
    public string? ProtocolVersion { get; set; }

    /// <summary>Flash-app protocol version from the NOKV info readout (major.minor). Spec B phones report
    /// 2.x, which the native bootloader unlock requires. Null when the source didn't parse it.</summary>
    public int? FlashAppProtocolMajor { get; set; }
    public int? FlashAppProtocolMinor { get; set; }

    /// <summary>Product/RM code if present in the readout (e.g. "RM-1085").</summary>
    public string? ProductCode { get; set; }
    public string? FirmwareVersion { get; set; }

    /// <summary>Secure-boot state if the readout reported it; null when unknown.</summary>
    public bool? SecureBootEnabled { get; set; }

    /// <summary>Model inferred from <see cref="ProductCode"/> via the catalog; Unknown if not matched.</summary>
    public LumiaModelId GuessedModel { get; set; } = LumiaModelId.Unknown;

    /// <summary>The raw printable-ASCII slice of the response, for diagnostics/on-device verification.</summary>
    public string RawAscii { get; set; } = "";

    public string Summary => Ok
        ? $"{(ProductCode ?? "unknown product")}" +
          (FirmwareVersion is null ? "" : $" · fw {FirmwareVersion}") +
          (SecureBootEnabled is null ? "" : $" · secure boot {(SecureBootEnabled.Value ? "ON" : "OFF")}")
        : $"Readout failed: {Error}";
}

/// <summary>Progress of a long device transfer (FFU flash, sector write).</summary>
public sealed class FlashProgress
{
    public string Stage { get; set; } = "";
    public long BytesSent { get; set; }
    public long TotalBytes { get; set; }
    public int Percent => TotalBytes <= 0 ? 0 : (int)Math.Clamp(BytesSent * 100 / TotalBytes, 0, 100);
}
