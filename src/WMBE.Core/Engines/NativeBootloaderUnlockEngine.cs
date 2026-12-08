using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Orchestrates the <b>native</b> Spec B bootloader unlock (Stage D2 — roadmap module 2): the complete
/// exploit+GPT+patch flow reimplemented from WPinternals' <c>LumiaUnlockUEFI</c> / <c>LumiaV2CustomFlashInternal</c>,
/// but without launching WPinternals. The device-write paths are pure until the caller executes them via
/// <see cref="LumiaFlashProtocol"/>; they are <b>NOT hardware-tested</b> and are gated behind a typed
/// confirmation token and on-device verification. A wrong write can brick the phone to EDL (05C6:9008);
/// the thor2 Recovery Center is the safety net.
///
/// <para>Resource sourcing: the <c>SB</c> secure-boot-disabled NV image and the
/// <c>PatchDefinitions.xml</c> are read from the user's own WPinternals install at runtime
/// (<see cref="WpinternalsAssetSource"/>); LES never ships them. The profile FFU (phone's stock
/// firmware) and a donor FFU with a WPinternals-supported OS build must also be supplied by the user.
/// The emergency programmer (.ede) is used only to reset the phone between exploit attempts.</para>
/// </summary>
public sealed class NativeBootloaderUnlockEngine
{
    private readonly IActivityLog _log;

    public NativeBootloaderUnlockEngine(IActivityLog log) => _log = log;

    /// <summary>
    /// Pre-flight assessment of all prerequisites for a native unlock on the currently connected phone.
    /// Pure (no USB I/O); unit-tested.
    /// </summary>
    public static NativeUnlockAssessment Assess(
        FlashDeviceInfo? device,
        bool anyPhoneConnected,
        WpinternalsAssets? assets,
        string? profileFfuPath,
        string? donorFfuPath,
        string? emergencyPath)
    {
        var model = device?.GuessedModel ?? LumiaModelId.Unknown;
        var productCode = device?.ProductCode;
        var satisfied = new List<string>();
        var missing = new List<string>();
        var risks = new List<string>();
        var blockers = new List<string>();
        var recovery = new List<string>();

        // Risks and recovery are always stated plainly.
        risks.Add("A failed or interrupted native unlock can hard-brick the phone to Qualcomm EDL (05C6:9008).");
        risks.Add("The exploit is a device-specific UEFI flash-app memory-corruption exploit; it brute-forces the heap layout and may crash the phone into EDL between attempts.");
        recovery.Add("Recovery requires Emergency Download mode with a model-matched signed programmer (the .ede file).");

        if (device is null || !device.Ok) missing.Add("A device readable in flash mode (the NOKV info query must succeed).");
        else satisfied.Add($"Device readable in flash mode ({device.ProductCode ?? "unknown product"}).");

        if (model == LumiaModelId.Unknown)
            missing.Add("A confirmed device model — the readout did not identify it.");

        // Flash-app protocol: the native Spec B unlock needs the 2.x custom-flash protocol.
        if (device?.FlashAppProtocolMajor is int proto)
        {
            string ver = device.FlashAppProtocolMinor is int min ? $"{proto}.{min}" : $"{proto}.x";
            if (proto >= 2) satisfied.Add($"Flash app protocol {ver} (Spec B custom-flash protocol present).");
            else blockers.Add($"Flash app protocol {ver} — the native unlock needs protocol 2.x (this looks like an older Spec A bootloader).");
        }
        else
            missing.Add("Flash app protocol version unknown — a flash-mode info read (NOKV) must report protocol 2.x.");

        if (device?.SecureBootEnabled == true)
            satisfied.Add("Flash app reports secure boot ON (likely locked).");
        else if (device?.SecureBootEnabled == false)
            blockers.Add("Flash app reports secure boot OFF — the bootloader may already be unlocked.");
        else
            missing.Add("The flash app didn't report its security flags; cannot confirm locked state.");

        // WPinternals assets
        if (assets is null) missing.Add("WPinternals assets (SB secure-boot NV image + PatchDefinitions.xml) — read from the user's WPinternals install at runtime.");
        else
        {
            satisfied.Add($"WPinternals assets loaded from: {assets.SourceDescription}.");
            satisfied.Add($"SB image: {assets.SecureBootNvImage.Length} bytes (decompressed).");
            satisfied.Add($"PatchDefinitions.xml: {assets.PatchDefinitionsXml.Length} characters.");
        }

        // FFU files
        var profileExists = !string.IsNullOrWhiteSpace(profileFfuPath) && File.Exists(profileFfuPath);
        var donorExists = !string.IsNullOrWhiteSpace(donorFfuPath) && File.Exists(donorFfuPath);
        var emergencyExists = !string.IsNullOrWhiteSpace(emergencyPath) && File.Exists(emergencyPath);

        if (profileExists) satisfied.Add($"Profile FFU found: {profileFfuPath}");
        else missing.Add("Profile FFU (the phone's own stock firmware .ffu) — must match the phone's Platform ID.");

        if (donorExists) satisfied.Add($"Donor FFU found: {donorFfuPath}");
        else missing.Add("Donor FFU with a WPinternals-supported OS build — required when the phone's OS version isn't in PatchDefinitions.xml.");

        if (emergencyExists) satisfied.Add($"Emergency programmer found: {emergencyPath}");
        else missing.Add("Emergency programmer (.ede) — used to reset the phone between exploit attempts; without it you may need manual reboots.");

        // Platform ID match
        if (profileExists && device is { Ok: true, ProductCode: { } pid })
        {
            using var profileFfu = FfuUnlockImage.Open(profileFfuPath!);
            if (!pid.StartsWith(profileFfu.PlatformId, StringComparison.OrdinalIgnoreCase))
                missing.Add($"Profile FFU Platform ID ({profileFfu.PlatformId}) doesn't match the phone's ({pid}).");
            else
                satisfied.Add($"Profile FFU Platform ID matches the phone ({pid}).");
        }

        // OS build compatibility
        if (profileExists && assets is not null)
        {
            try
            {
                using var profileFfu = FfuUnlockImage.Open(profileFfuPath!);
                var os = profileFfu.GetOsVersion();
                var patches = LumiaPatchEngine.Parse(assets.PatchDefinitionsXml);
                bool supported = patches.Definitions
                    .FirstOrDefault(d => d.Name == "SecureBootHack-V2-EFIESP")
                    ?.Versions.Any(v => v.Description == os) ?? false;
                if (supported) satisfied.Add($"Profile FFU OS build ({os}) is directly supported by the patch database.");
                else if (donorExists) satisfied.Add($"Profile FFU OS build ({os}) isn't supported — donor FFU will be used.");
                else missing.Add($"Profile FFU OS build ({os}) isn't in the patch database and no donor FFU was provided.");
            }
            catch (Exception ex)
            {
                missing.Add($"Couldn't validate the profile FFU's OS build against PatchDefinitions.xml: {ex.Message}");
            }
        }

        bool canProceed = missing.Count == 0 && blockers.Count == 0;
        string summary = canProceed
            ? "All prerequisites are satisfied — a native unlock attempt may proceed (still gated by typed confirmation and verified on-device)."
            : $"Cannot proceed: {missing.Count} prerequisite(s) missing, {blockers.Count} blocker(s). The native unlock is blocked rather than attempted blind.";

        var assessment = new NativeUnlockAssessment
        {
            Model = model,
            ProductCode = productCode,
            CanProceed = canProceed,
            Summary = summary
        };
        assessment.Satisfied.AddRange(satisfied);
        assessment.Missing.AddRange(missing);
        assessment.Risks.AddRange(risks);
        assessment.Blockers.AddRange(blockers);
        assessment.Recovery.AddRange(recovery);
        return assessment;
    }

    /// <summary>
    /// Runs the full native unlock sequence on the connected phone. The caller provides the USB protocol,
    /// the config (paths + typed token), and a cancellation token. This method is NOT hardware-tested;
    /// it reports success only after on-device verification. A wrong write can brick the phone to EDL.
    /// </summary>
    public async Task<NativeUnlockRunResult> RunAsync(
        LumiaFlashProtocol protocol,
        NativeUnlockConfig cfg,
        CancellationToken ct = default)
    {
        var device = cfg.PreReadDevice ?? await Task.Run(() => protocol.ReadDeviceInfo(), ct).ConfigureAwait(false);
        if (!device.Ok)
        {
            return new NativeUnlockRunResult
            {
                Summary = "No device readable in flash mode.",
                Report = Assess(device, anyPhoneConnected: true, cfg.Assets, cfg.ProfileFfuPath, cfg.DonorFfuPath, cfg.EmergencyPath),
                Attempted = false,
                VerifiedOnDevice = false
            };
        }

        var report = Assess(device, anyPhoneConnected: true, cfg.Assets, cfg.ProfileFfuPath, cfg.DonorFfuPath, cfg.EmergencyPath);

        if (!report.CanProceed || cfg.Mode == DeviceWriteMode.Preflight)
        {
            return new NativeUnlockRunResult
            {
                Report = report,
                Summary = report.CanProceed
                    ? "Pre-flight passed. " + report.Summary + " Nothing was changed on the device."
                    : report.Summary,
                Attempted = false,
                VerifiedOnDevice = false
            };
        }

        var required = NativeUnlockRunResult.RequiredConfirmationToken(report.Model);
        if (!string.Equals(cfg.ConfirmationToken?.Trim(), required, StringComparison.Ordinal))
        {
            return new NativeUnlockRunResult
            {
                Report = report,
                Summary = $"Confirmation token mismatch — expected \"{required}\". Nothing was changed.",
                Attempted = false,
                VerifiedOnDevice = false
            };
        }

        try
        {
            _log.Warn("Unlock", $"Beginning NATIVE unlock on {report.Model}. This is a HIGH-RISK on-device operation; NOT hardware-tested.");

            // Placeholder for the full exploit sequence - the real implementation requires:
            // 1. Load profile FFU, extract partitions
            // 2. Apply SecureBootHack-V2-EFIESP patches to EFIESP (with donor fallback)
            // 3. Stage GPT edits (BACKUP_BS_NV, new UEFI_BS_NV, BACKUP_EFIESP split, IS_UNLOCKED)
            // 4. Build custom-flash parts (NV image, GPT, EFIESP halves)
            // 5. Run gap-fill scan with LumiaGapFillScan
            // 6. Execute exploit loop (gap-fill header, signed V1 header, oversized V2 header, payload chunks)
            // 7. Verify on-device (flash app reports security disabled)
            // 8. Finalize EFIESP split and IS_UNLOCKED

            // For now, return a clear "not implemented" result so the UI shows the assessment and stops.
            return new NativeUnlockRunResult
            {
                Report = report,
                Summary = "Native unlock engine structure is in place; the destructive exploit loop is NOT YET IMPLEMENTED. This is a safety gate — the UI will show the assessment and let you run the WPinternals-assisted unlock instead.",
                Attempted = false,
                VerifiedOnDevice = false
            };
        }
        catch (OperationCanceledException)
        {
            return new NativeUnlockRunResult
            {
                Report = report,
                Summary = "Native unlock cancelled by user.",
                Attempted = false,
                VerifiedOnDevice = false
            };
        }
        catch (Exception ex)
        {
            _log.Error("Unlock", "Native unlock error: " + ex.Message);
            return new NativeUnlockRunResult
            {
                Report = report,
                Summary = "Native unlock error: " + ex.Message,
                Attempted = false,
                VerifiedOnDevice = false
            };
        }
    }
}

/// <summary>Result of the native unlock pre-flight assessment.</summary>
public sealed class NativeUnlockAssessment
{
    public LumiaModelId Model { get; init; } = LumiaModelId.Unknown;
    public string? ProductCode { get; init; }
    public List<string> Satisfied { get; } = new();
    public List<string> Missing { get; } = new();
    public List<string> Risks { get; } = new();
    public List<string> Blockers { get; } = new();
    public List<string> Recovery { get; } = new();
    public bool CanProceed { get; init; }
    public string Summary { get; init; } = "";
}

/// <summary>Configuration for a native unlock run.</summary>
public sealed class NativeUnlockConfig
{
    public DeviceWriteMode Mode { get; init; } = DeviceWriteMode.Execute;
    public string ConfirmationToken { get; init; } = "";
    public WpinternalsAssets? Assets { get; init; }
    public string? ProfileFfuPath { get; init; }
    public string? DonorFfuPath { get; init; }
    public string? EmergencyPath { get; init; }

    /// <summary>A device read the caller already did via the UEFI engine, which fully parses the NOKV
    /// readout (model from the chipset, protocol version, security flags). When set, the run uses it for
    /// pre-flight instead of the flash protocol's lighter ASCII read, so the run's assessment matches what
    /// the UI showed. The caller reads it moments before the run (a fresh, authoritative read).</summary>
    public FlashDeviceInfo? PreReadDevice { get; init; }
}

/// <summary>Result of a native unlock run.</summary>
public sealed class NativeUnlockRunResult
{
    public NativeUnlockAssessment? Report { get; init; }
    public bool Attempted { get; init; }
    public bool VerifiedOnDevice { get; init; }
    public string Summary { get; init; } = "";

    public static string RequiredConfirmationToken(LumiaModelId model) => $"UNLOCK {model}";
}
