using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Flashes a Full Flash Update to a connected Lumia in flash mode (roadmap Stage C2), over
/// <see cref="LumiaFlashProtocol"/>. Pre-flight is non-destructive: it reads the device identity, reads
/// the FFU metadata, and confirms the FFU matches the connected model via <see cref="FfuCompatibilityChecker"/>.
/// Execute is gated on a typed confirmation token and, after streaming, re-reads the device to confirm it
/// is still responsive — success is never claimed on the stream completing alone. An incompatible or
/// unidentifiable device blocks the flash outright: flashing the wrong FFU bricks the phone.
/// </summary>
public sealed class FfuFlashEngine
{
    private readonly IActivityLog _log;

    public FfuFlashEngine(IActivityLog log) => _log = log;

    /// <summary>Pure pre-flight assessment (no I/O) — unit-tested.</summary>
    public static FfuFlashPlan BuildPlan(FfuInfo ffu, FlashDeviceInfo device)
    {
        var plan = new FfuFlashPlan();
        if (ffu is null || !ffu.IsFfu) { plan.Message = "The selected file is not a valid FFU."; return plan; }
        if (device is null || !device.Ok)
        {
            plan.Message = "Could not read the connected device in flash mode: " + (device?.Error ?? "no device");
            return plan;
        }

        plan.DeviceProductCode = device.ProductCode;
        plan.DeviceModel = device.GuessedModel;

        var compat = FfuCompatibilityChecker.Check(ffu, device.GuessedModel);
        plan.Compatibility = compat.Result;
        plan.FfuTarget = compat.DetectedSocPlatform;
        foreach (var r in compat.Reasons) plan.Reasons.Add(r);

        if (device.GuessedModel == LumiaModelId.Unknown)
        {
            plan.Message = "The connected device's model could not be identified from its readout — the FFU match cannot be confirmed, so flashing is blocked.";
            return plan;
        }
        if (compat.Result == FfuCompatibility.Incompatible)
        {
            plan.Message = "FFU is INCOMPATIBLE with the connected device — flashing is blocked. " + compat.Summary;
            return plan;
        }
        if (compat.Result != FfuCompatibility.Compatible)
        {
            plan.Message = "FFU compatibility could not be confirmed — flashing is blocked until it is. " + compat.Summary;
            return plan;
        }

        plan.Ok = true;
        plan.Message = "Pre-flight passed. " + compat.Summary;
        return plan;
    }

    /// <summary>
    /// Runs the flash against a live device via the protocol. Preflight only validates; execute streams
    /// the FFU behind the typed token and re-reads device identity to verify responsiveness.
    /// </summary>
    public async Task<FfuFlashResult> RunAsync(LumiaFlashProtocol protocol, FfuFlashConfig cfg,
        IProgress<FlashProgress>? progress = null, CancellationToken ct = default)
    {
        try
        {
            if (!File.Exists(cfg.FfuPath)) return Fail("FFU file not found.");

            var ffu = FfuReader.Read(cfg.FfuPath);
            var device = protocol.ReadDeviceInfo();
            var plan = BuildPlan(ffu, device);
            if (!plan.Ok) return Fail(plan.Message);

            if (cfg.Mode == DeviceWriteMode.Preflight)
                return new FfuFlashResult { Ok = true, Summary = plan.Message + " Nothing was flashed." };

            // --- Execute: authorization gate ---
            var required = FfuFlashPlan.RequiredConfirmationToken(plan.DeviceModel);
            if (!string.Equals(cfg.ConfirmationToken?.Trim(), required, StringComparison.Ordinal))
                return Fail($"Confirmation token mismatch — expected \"{required}\". Nothing was flashed.");

            _log.Info("Flash", $"Flashing FFU {Path.GetFileName(cfg.FfuPath)} to {plan.DeviceModel}…");
            await using (var fs = File.OpenRead(cfg.FfuPath))
                await Task.Run(() => protocol.FlashFfu(fs, progress, ct), ct).ConfigureAwait(false);

            // --- Verify: device must still answer a readout after the flash ---
            var after = protocol.ReadDeviceInfo();
            bool verified = after.Ok;
            return new FfuFlashResult
            {
                Ok = verified,
                Verified = verified,
                Summary = verified
                    ? $"FFU streamed to {plan.DeviceModel}; device responds to a post-flash readout ({after.ProductCode})."
                    : "FFU streamed, but the device did not answer a post-flash readout — verify the device state before rebooting."
            };
        }
        catch (OperationCanceledException) { return Fail("Cancelled."); }
        catch (Exception ex) { _log.Error("Flash", ex.Message); return Fail("Error: " + ex.Message); }
    }

    private static FfuFlashResult Fail(string message) => new() { Ok = false, Summary = message };
}
