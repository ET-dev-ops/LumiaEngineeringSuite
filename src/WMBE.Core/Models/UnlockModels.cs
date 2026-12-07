namespace Wmbe.Core.Models;

/// <summary>Result of a GPT unlock edit (the InsertHack/RemoveHack equivalent) on a staged layout.</summary>
public sealed class UnlockEditResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    /// <summary>The edited layout (a copy; the original read result is never mutated).</summary>
    public GptLayout? Layout { get; set; }
    public List<string> Changes { get; } = new();
}

/// <summary>
/// The external resources a real bootloader unlock requires for a specific unit. LES does not ship
/// these (they are model/firmware-specific, and the original unlock relies on a bootloader security
/// vulnerability + signed engineering/loader binaries). The unlock engine reports which are present
/// and refuses to proceed when any are missing — it never fabricates them.
/// </summary>
public sealed class UnlockResourceSet
{
    /// <summary>A signed unlock/engineering loader matched to the model (e.g. harvested from firmware).</summary>
    public string? LoaderPath { get; set; }
    /// <summary>Model/firmware-matched patch definitions for the boot/UEFI modules.</summary>
    public string? PatchDefinitionsPath { get; set; }
    /// <summary>Whether the loader is cryptographically appropriate for this unit (validated elsewhere).</summary>
    public bool LoaderValidated { get; set; }

    public bool LoaderPresent => !string.IsNullOrWhiteSpace(LoaderPath);
    public bool PatchesPresent => !string.IsNullOrWhiteSpace(PatchDefinitionsPath);
}

/// <summary>
/// An honest requirements + risk report for unlocking a specific connected unit. This is what the
/// unlock engine emits when it cannot (or should not) proceed — never a fake success.
/// </summary>
public sealed class UnlockRequirementsReport
{
    public LumiaModelId Model { get; set; } = LumiaModelId.Unknown;
    public string? ProductCode { get; set; }

    /// <summary>True only when every prerequisite is satisfied for an attempt (still gated at execute).</summary>
    public bool CanProceed { get; set; }

    public List<string> Satisfied { get; } = new();
    public List<string> Missing { get; } = new();
    public List<string> Risks { get; } = new();
    public List<string> Recovery { get; } = new();

    public string Summary { get; set; } = "";
}

/// <summary>Configuration for an unlock attempt.</summary>
public sealed class UnlockConfig
{
    public UnlockResourceSet Resources { get; set; } = new();
    public DeviceWriteMode Mode { get; set; } = DeviceWriteMode.Preflight;
    public string? ConfirmationToken { get; set; }
    public string BootPartition { get; set; } = "EFIESP";
}

/// <summary>Outcome of an unlock run. Never reports success that has not been verified on the device.</summary>
public sealed class UnlockRunResult
{
    public bool Attempted { get; set; }
    public bool VerifiedOnDevice { get; set; }
    public UnlockRequirementsReport? Report { get; set; }
    public string Summary { get; set; } = "";

    /// <summary>The required phrase to authorize an unlock attempt for a model.</summary>
    public static string RequiredConfirmationToken(LumiaModelId model) => $"UNLOCK {model.ToString().ToUpperInvariant()}";
}
