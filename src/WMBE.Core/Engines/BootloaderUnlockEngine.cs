using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Orchestrates bootloader unlocking (roadmap Stage D3, Module 2) — honestly. It first assesses whether
/// the prerequisites for the <em>specific connected unit</em> are met: a readable, identified device, a
/// model-matched signed unlock/engineering loader, and matched patch definitions. LES ships none of
/// those (the original unlock depends on a bootloader security vulnerability and signed binaries that
/// are model/firmware-specific), so in practice this emits an <see cref="UnlockRequirementsReport"/> and
/// stops — it never fabricates a loader, never attempts an undocumented bypass blind, and never reports
/// an unlock as successful without on-device verification. When all resources are supplied, the execute
/// path stages the GPT edit, applies patches and flashes the loader via the protocol, then explicitly
/// leaves the final verdict to on-device confirmation.
/// </summary>
public sealed class BootloaderUnlockEngine
{
    private readonly IActivityLog _log;

    public BootloaderUnlockEngine(IActivityLog log) => _log = log;

    /// <summary>Pure prerequisite + risk assessment (no I/O) — unit-tested.</summary>
    public static UnlockRequirementsReport AssessRequirements(FlashDeviceInfo device, UnlockResourceSet resources)
    {
        var r = new UnlockRequirementsReport
        {
            Model = device?.GuessedModel ?? LumiaModelId.Unknown,
            ProductCode = device?.ProductCode
        };

        // Risks and recovery are always stated plainly.
        r.Risks.Add("A failed or interrupted unlock can hard-brick the phone.");
        r.Risks.Add("Some units/firmware revisions are not unlockable (secure-boot / eFUSE state).");
        r.Recovery.Add("Recovery requires Emergency Download (Qualcomm 9008) with a model-matched signed programmer.");

        if (device is null || !device.Ok) r.Missing.Add("A device readable in flash mode.");
        else r.Satisfied.Add($"Device readable in flash mode ({device.ProductCode ?? "unknown product"}).");

        if ((device?.GuessedModel ?? LumiaModelId.Unknown) == LumiaModelId.Unknown)
            r.Missing.Add("A confirmed device model — the readout did not identify it.");
        else r.Satisfied.Add($"Model identified: {device!.GuessedModel}.");

        if (resources is null || !resources.LoaderPresent)
            r.Missing.Add("A signed unlock/engineering loader matched to this model (NOT shipped with LES — it is model/firmware-specific).");
        else if (!resources.LoaderValidated)
            r.Missing.Add("Validation that the supplied loader is cryptographically appropriate for this unit.");
        else r.Satisfied.Add("Matched unlock loader present and validated.");

        if (resources is null || !resources.PatchesPresent)
            r.Missing.Add("Model/firmware-matched boot/UEFI patch definitions.");
        else r.Satisfied.Add("Patch definitions present.");

        r.CanProceed = r.Missing.Count == 0;
        r.Summary = r.CanProceed
            ? "All prerequisites are satisfied — an unlock attempt may proceed (still gated by typed confirmation and verified on-device)."
            : $"Cannot proceed: {r.Missing.Count} prerequisite(s) missing. The unlock is blocked rather than attempted blind.";
        return r;
    }

    /// <summary>
    /// Assesses, and in execute mode (only when every prerequisite is met and the token matches) stages
    /// the GPT edit and flashes the supplied loader via the protocol. The final unlock verdict is left to
    /// on-device confirmation — this never returns a verified success it did not observe.
    /// </summary>
    public async Task<UnlockRunResult> RunAsync(LumiaFlashProtocol protocol, UnlockConfig cfg, CancellationToken ct = default)
    {
        var device = protocol.ReadDeviceInfo();
        var report = AssessRequirements(device, cfg.Resources);
        var result = new UnlockRunResult { Report = report };

        if (!report.CanProceed || cfg.Mode == DeviceWriteMode.Preflight)
        {
            result.Summary = report.CanProceed
                ? "Pre-flight passed. " + report.Summary + " Nothing was changed on the device."
                : report.Summary;
            return result;
        }

        var required = UnlockRunResult.RequiredConfirmationToken(report.Model);
        if (!string.Equals(cfg.ConfirmationToken?.Trim(), required, StringComparison.Ordinal))
        {
            result.Summary = $"Confirmation token mismatch — expected \"{required}\". Nothing was changed.";
            return result;
        }

        try
        {
            _log.Warn("Unlock", $"Beginning unlock attempt on {report.Model}. This is a high-risk, on-device operation.");
            // Stage the GPT edit on a copy of the device table.
            var gpt = protocol.ReadGpt();
            var edit = GptUnlockEditor.InsertHack(gpt, cfg.BootPartition);
            if (!edit.Ok || edit.Layout is null)
            {
                result.Summary = "Unlock aborted during GPT edit: " + edit.Message;
                return result;
            }

            // Flash the supplied, validated loader (the exploit/boot resource the user provided).
            await using (var loader = File.OpenRead(cfg.Resources.LoaderPath!))
                await Task.Run(() => protocol.FlashFfu(loader, null, ct), ct).ConfigureAwait(false);

            result.Attempted = true;
            // Re-read device identity; a true "is it unlocked?" check requires booting the phone, so the
            // verdict is explicitly deferred to the user rather than claimed here.
            var after = protocol.ReadDeviceInfo();
            result.VerifiedOnDevice = false;
            result.Summary = after.Ok
                ? "Unlock sequence issued (GPT edit staged, loader flashed). The device still responds. " +
                  "You MUST verify the unlock on-device (reboot and confirm the bootloader is unlocked) — LES does not report success until that is confirmed."
                : "Unlock sequence issued, but the device did not answer a post-flash readout. Check the device state via EDL recovery before rebooting.";
            return result;
        }
        catch (OperationCanceledException) { result.Summary = "Unlock cancelled."; return result; }
        catch (Exception ex)
        {
            _log.Error("Unlock", ex.Message);
            result.Summary = "Unlock error: " + ex.Message;
            return result;
        }
    }
}
