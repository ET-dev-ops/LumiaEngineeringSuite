namespace Wmbe.Core.Models;

/// <summary>How strongly the available evidence pins the connected device to one catalogued model.</summary>
public enum ModelMatchConfidence
{
    /// <summary>No usable evidence — the model is unidentified; candidates may still be offered.</summary>
    None = 0,
    /// <summary>Weak/ambiguous evidence (e.g. a shared USB descriptor) — a guess, not a determination.</summary>
    Low,
    /// <summary>A single reliable auto-signal matched (e.g. SoC platform token or codename readout).</summary>
    Medium,
    /// <summary>The authoritative product/RM code matched — WPinternals-grade identification.</summary>
    High,
    /// <summary>The user explicitly confirmed the model. Treated as authoritative for deployment.</summary>
    Confirmed
}

/// <summary>The kind of signal a single piece of model evidence came from.</summary>
public enum ModelEvidenceKind
{
    /// <summary>A product/RM code (e.g. "RM-1085") — ideally read from the phone in flash/label mode.</summary>
    ProductCode,
    /// <summary>An engineering codename (Talkman/Cityman).</summary>
    Codename,
    /// <summary>A SoC platform token (MSM8992/MSM8994).</summary>
    SocPlatform,
    /// <summary>A USB descriptor (VID/PID/name). On Lumia this cannot distinguish 950 from 950 XL.</summary>
    UsbDescriptor,
    /// <summary>An explicit model choice made by the user.</summary>
    UserSelection
}

/// <summary>
/// One piece of evidence about which model is connected. Pure value — assembled by the caller from
/// whatever is available (a readout string, a USB descriptor, a user pick) and fed to
/// <see cref="Wmbe.Core.Engines.DeviceIdentityEngine"/>.
/// </summary>
public sealed class ModelEvidence
{
    public ModelEvidenceKind Kind { get; init; }
    public string Value { get; init; } = "";

    public static ModelEvidence ProductCode(string value) => new() { Kind = ModelEvidenceKind.ProductCode, Value = value };
    public static ModelEvidence Codename(string value) => new() { Kind = ModelEvidenceKind.Codename, Value = value };
    public static ModelEvidence SocPlatform(string value) => new() { Kind = ModelEvidenceKind.SocPlatform, Value = value };
    public static ModelEvidence UsbDescriptor(string value) => new() { Kind = ModelEvidenceKind.UsbDescriptor, Value = value };
    public static ModelEvidence UserSelection(string value) => new() { Kind = ModelEvidenceKind.UserSelection, Value = value };
}

/// <summary>
/// The outcome of model identification: the resolved model (if any), how confident that is, the
/// human-readable reasons, and the candidate set when the evidence is ambiguous. Never claims a model
/// it did not actually match — an empty/weak result is reported honestly so the UI can ask the user
/// to confirm rather than show a fabricated "detected" model.
/// </summary>
public sealed class ModelIdentification
{
    public LumiaModelDescriptor? Model { get; init; }
    public ModelMatchConfidence Confidence { get; init; } = ModelMatchConfidence.None;

    /// <summary>Plain-language reasons for the result (what matched, or why nothing did).</summary>
    public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Candidate models to offer the user when identification is not conclusive. When a single model is
    /// resolved with Medium+ confidence this is just that model; when nothing matched it is the whole
    /// catalogue so the user can pick.
    /// </summary>
    public IReadOnlyList<LumiaModelDescriptor> Candidates { get; init; } = Array.Empty<LumiaModelDescriptor>();

    /// <summary>True when a specific model was resolved with at least Medium confidence.</summary>
    public bool IsIdentified => Model is not null && Confidence >= ModelMatchConfidence.Medium;

    public string ConfidenceText => Confidence switch
    {
        ModelMatchConfidence.Confirmed => "Confirmed by user",
        ModelMatchConfidence.High => "High (product code)",
        ModelMatchConfidence.Medium => "Medium (auto signal)",
        ModelMatchConfidence.Low => "Low (ambiguous)",
        _ => "Unidentified"
    };

    public string Summary => Model is null
        ? "Model not identified from the available evidence."
        : $"{Model.FriendlyName} — {ConfidenceText}.";
}
