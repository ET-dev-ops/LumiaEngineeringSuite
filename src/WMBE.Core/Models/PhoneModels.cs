namespace Wmbe.Core.Models;

/// <summary>Where LES got a phone's model from. Ordered from strongest to weakest evidence.</summary>
public enum PhoneModelSource
{
    None,
    /// <summary>Read from <c>product.dat</c> on the phone's DPP partition (mass-storage mode).</summary>
    ProductDat,
    /// <summary>The RM code in the phone's USB device name (Windows 10 Mobile running).</summary>
    UsbName,
    /// <summary>Product type read from the phone-info app (flash mode, on request).</summary>
    PhoneInfoApp,
    /// <summary>The chipset in the platform ID the flash app reports: 950 vs 950 XL, not the RM code.</summary>
    PlatformId,
    /// <summary>The last model LES identified on this PC. A hint only: flash and EDL mode don't name the model.</summary>
    LastSeen
}

/// <summary>Identity fields read from a Lumia's <c>product.dat</c>.</summary>
public sealed class LumiaProductInfo
{
    public Dictionary<string, string> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>"RM-1104" etc., from the TYPE field.</summary>
    public string? RmCode { get; set; }
    /// <summary>The product code WPinternals shows, e.g. "059X4S9" (CTR field).</summary>
    public string? ProductCode { get; set; }
    public LumiaModelDescriptor? Model { get; set; }
    public bool DualSim { get; set; }
    public string? Error { get; set; }
    public bool Ok => Model is not null && Error is null;
}

/// <summary>One physical Lumia connected to the PC, as LES sees it right now.</summary>
public sealed class ConnectedPhone
{
    public LumiaConnectionMode Mode { get; set; }
    public string DeviceName { get; set; } = "";
    public string InstanceId { get; set; } = "";
    public LumiaModelDescriptor? Model { get; set; }
    public string? RmCode { get; set; }
    public string? ProductCode { get; set; }
    public bool DualSim { get; set; }
    public PhoneModelSource ModelSource { get; set; }
    /// <summary>Physical disk number, for a phone in mass-storage mode once LES has matched it.</summary>
    public int? DiskNumber { get; set; }
    /// <summary>Why the model is unknown, when it is.</summary>
    public string? ModelNote { get; set; }

    /// <summary>What the phone's UEFI app answered (flash mode / boot manager), when LES asked.</summary>
    public LumiaUefiInfo? Uefi { get; set; }

    /// <summary>True when the model is known from the phone itself (not a last-seen hint).</summary>
    public bool ModelConfirmed => Model is not null && ModelSource is PhoneModelSource.ProductDat or PhoneModelSource.UsbName
        or PhoneModelSource.PhoneInfoApp or PhoneModelSource.PlatformId;

    public bool HasUefi => Uefi is { Ok: true };

    public string ModeText => Mode switch
    {
        LumiaConnectionMode.Normal => "Windows 10 Mobile running",
        LumiaConnectionMode.MassStorage => "Mass-storage mode",
        LumiaConnectionMode.Flash => Uefi?.App switch
        {
            LumiaUefiApp.BootManager => "Boot manager (starting up)",
            LumiaUefiApp.PhoneInfoApp => "Phone-info mode",
            _ => "Flash mode"
        },
        LumiaConnectionMode.EmergencyDownload => "Emergency download (9008)",
        _ => "Unknown mode"
    };

    public string ModelText =>
        Model is null ? "Lumia (model not identified)"
        : ModelSource == PhoneModelSource.LastSeen ? $"{Model.FriendlyName.Replace("Microsoft ", "")} (last seen)"
        : Model.FriendlyName.Replace("Microsoft ", "");

    public string Headline => RmCode is null || ModelSource == PhoneModelSource.LastSeen ? ModelText : $"{ModelText} · {RmCode}";

    public string ModelSourceText => ModelSource switch
    {
        PhoneModelSource.ProductDat => "product.dat on the phone's DPP partition",
        PhoneModelSource.UsbName => "the phone's USB name",
        PhoneModelSource.PhoneInfoApp => "the phone-info app (product type)",
        PhoneModelSource.PlatformId => $"the flash app's platform ID ({Uefi?.Soc ?? "chipset"})",
        PhoneModelSource.LastSeen => "not readable in this mode — last phone LES saw",
        _ => "—"
    };

    public string VariantText => Model is null || RmCode is null ? "" : DualSim ? "Dual SIM" : "Single SIM";
}
