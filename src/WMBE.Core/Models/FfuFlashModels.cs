namespace Wmbe.Core.Models;

/// <summary>Configuration for flashing an FFU to a connected device in flash mode.</summary>
public sealed class FfuFlashConfig
{
    public string FfuPath { get; set; } = "";
    public DeviceWriteMode Mode { get; set; } = DeviceWriteMode.Preflight;
    public string? ConfirmationToken { get; set; }
}

/// <summary>Non-destructive assessment of whether an FFU may be flashed to the connected device.</summary>
public sealed class FfuFlashPlan
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public string? DeviceProductCode { get; set; }
    public LumiaModelId DeviceModel { get; set; } = LumiaModelId.Unknown;
    public string? FfuTarget { get; set; }
    public FfuCompatibility Compatibility { get; set; } = FfuCompatibility.Unknown;
    public List<string> Reasons { get; } = new();

    /// <summary>The exact phrase required to authorize the flash.</summary>
    public static string RequiredConfirmationToken(LumiaModelId model) => $"FLASH {model.ToString().ToUpperInvariant()}";
}

/// <summary>Outcome of an executed FFU flash (with post-flash verification).</summary>
public sealed class FfuFlashResult
{
    public bool Ok { get; set; }
    public string Summary { get; set; } = "";
    public bool Verified { get; set; }
    public long BytesSent { get; set; }
}
