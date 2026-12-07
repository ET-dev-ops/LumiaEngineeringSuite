namespace Wmbe.Core.Models;

/// <summary>
/// Stable identifier for a known Lumia model that Windows-on-ARM can target. Only the models LES
/// actually has grounded profiles for are enumerated; <see cref="Unknown"/> is the honest default
/// when the evidence does not resolve to a single catalogued model.
/// </summary>
public enum LumiaModelId
{
    Unknown = 0,
    Lumia950,      // "Talkman"  — MSM8992 / Snapdragon 808
    Lumia950Xl     // "Cityman"  — MSM8994 / Snapdragon 810
}

/// <summary>
/// A grounded hardware/identity descriptor for one Lumia model. The identifying attributes
/// (codename, SoC platform token, product/RM codes) are the same ones WOA Deployer's deployment
/// scripts and WPinternals' flash-mode readout key on, so a descriptor can be matched from whichever
/// evidence is available. Immutable catalogue data — never a live device state.
/// </summary>
public sealed class LumiaModelDescriptor
{
    public LumiaModelId Id { get; init; } = LumiaModelId.Unknown;

    /// <summary>Marketing name, e.g. "Microsoft Lumia 950 XL".</summary>
    public string FriendlyName { get; init; } = "";

    /// <summary>Engineering codename used across the WOA tooling, e.g. "Cityman" (950 XL) / "Talkman" (950).</summary>
    public string Codename { get; init; } = "";

    /// <summary>Human SoC name, e.g. "Qualcomm Snapdragon 810".</summary>
    public string Soc { get; init; } = "";

    /// <summary>
    /// SoC platform token the deployment scripts/driver packages key on, e.g. "MSM8994" (950 XL) or
    /// "MSM8992" (950). Distinguishing the two is the whole point of 950 vs 950 XL identification.
    /// </summary>
    public string SocPlatform { get; init; } = "";

    /// <summary>
    /// Nokia/Microsoft product (RM-) codes for this model. The authoritative model fingerprint; this
    /// is what WPinternals reads from the phone in flash/label mode. Upper-case, e.g. "RM-1085".
    /// </summary>
    public IReadOnlyList<string> ProductCodes { get; init; } = Array.Empty<string>();

    /// <summary>
    /// USB vendor IDs the phone enumerates under across its modes (Nokia 0x0421, Microsoft 0x045E,
    /// Qualcomm EDL 0x05C6). NOTE: these are shared across the Lumia range and do NOT distinguish
    /// 950 from 950 XL — kept for completeness/filtering only, never used as a model discriminator.
    /// </summary>
    public IReadOnlyList<string> UsbVids { get; init; } = Array.Empty<string>();

    /// <summary>WOA UEFI package name used when deploying, e.g. "MSM8994.UEFI.Lumia.950.XL".</summary>
    public string UefiPackage { get; init; } = "";

    /// <summary>Driver-package family token, e.g. "CITYMAN" / "TALKMAN" (as in DEVICE.SOC_QC899X.CITYMAN).</summary>
    public string DriverFamily { get; init; } = "";

    public double RamGb { get; init; }
    public double StorageGb { get; init; }
    public string Display { get; init; } = "";

    public override string ToString() => $"{FriendlyName} ({Codename})";
}

/// <summary>
/// The catalogue of Lumia models LES can identify and deploy to. Comparisons are deliberately
/// tolerant of punctuation/case so a code like "rm 1085", "RM-1085" or "RM1085" all match.
/// </summary>
public static class LumiaModelCatalog
{
    public static LumiaModelDescriptor Lumia950 { get; } = new()
    {
        Id = LumiaModelId.Lumia950,
        FriendlyName = "Microsoft Lumia 950",
        Codename = "Talkman",
        Soc = "Qualcomm Snapdragon 808 (MSM8992)",
        SocPlatform = "MSM8992",
        ProductCodes = new[] { "RM-1104", "RM-1105", "RM-1118" },
        UsbVids = new[] { "0421", "045E", "05C6" },
        UefiPackage = "MSM8992.UEFI.Lumia.950",
        DriverFamily = "TALKMAN",
        RamGb = 3,
        StorageGb = 32,
        Display = "5.2\" AMOLED, 2560×1440 (QHD)"
    };

    public static LumiaModelDescriptor Lumia950Xl { get; } = new()
    {
        Id = LumiaModelId.Lumia950Xl,
        FriendlyName = "Microsoft Lumia 950 XL",
        Codename = "Cityman",
        Soc = "Qualcomm Snapdragon 810 (MSM8994)",
        SocPlatform = "MSM8994",
        ProductCodes = new[] { "RM-1085", "RM-1116" },
        UsbVids = new[] { "0421", "045E", "05C6" },
        UefiPackage = "MSM8994.UEFI.Lumia.950.XL",
        DriverFamily = "CITYMAN",
        RamGb = 3,
        StorageGb = 32,
        Display = "5.7\" AMOLED, 2560×1440 (QHD)"
    };

    /// <summary>All catalogued models, in a stable order.</summary>
    public static IReadOnlyList<LumiaModelDescriptor> All { get; } = new[] { Lumia950, Lumia950Xl };

    /// <summary>Returns the descriptor for an id, or null for <see cref="LumiaModelId.Unknown"/>/unmapped.</summary>
    public static LumiaModelDescriptor? ById(LumiaModelId id) => All.FirstOrDefault(m => m.Id == id);

    /// <summary>
    /// Normalises a token for comparison: upper-case, with spaces/underscores/dots/hyphens removed, so
    /// "RM-1085", "rm_1085" and "RM 1085" collapse to "RM1085". Returns "" for null/blank.
    /// </summary>
    public static string Normalize(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return "";
        Span<char> buf = stackalloc char[token.Length];
        int n = 0;
        foreach (var ch in token)
        {
            if (ch is ' ' or '-' or '_' or '.' or '\t') continue;
            buf[n++] = char.ToUpperInvariant(ch);
        }
        return new string(buf[..n]);
    }

    /// <summary>
    /// Finds the model whose product/RM codes contain <paramref name="productCode"/> (tolerant match),
    /// or whose code appears as a substring of a longer readout string. Null when nothing matches.
    /// </summary>
    public static LumiaModelDescriptor? ByProductCode(string? productCode)
    {
        var norm = Normalize(productCode);
        if (norm.Length == 0) return null;
        // Exact (normalised) match first, then containment (readout may embed the code in a longer string).
        return All.FirstOrDefault(m => m.ProductCodes.Any(c => Normalize(c) == norm))
            ?? All.FirstOrDefault(m => m.ProductCodes.Any(c => norm.Contains(Normalize(c))));
    }

    /// <summary>Finds the model by engineering codename (Talkman/Cityman), tolerant of case. Null when unmatched.</summary>
    public static LumiaModelDescriptor? ByCodename(string? codename)
    {
        var norm = Normalize(codename);
        if (norm.Length == 0) return null;
        return All.FirstOrDefault(m => Normalize(m.Codename) == norm)
            ?? All.FirstOrDefault(m => norm.Contains(Normalize(m.Codename)) && Normalize(m.Codename).Length >= 5);
    }

    /// <summary>Finds the model by SoC platform token (MSM8992/MSM8994). Null when unmatched.</summary>
    public static LumiaModelDescriptor? BySocPlatform(string? platform)
    {
        var norm = Normalize(platform);
        if (norm.Length == 0) return null;
        return All.FirstOrDefault(m => Normalize(m.SocPlatform) == norm)
            ?? All.FirstOrDefault(m => norm.Contains(Normalize(m.SocPlatform)));
    }
}
