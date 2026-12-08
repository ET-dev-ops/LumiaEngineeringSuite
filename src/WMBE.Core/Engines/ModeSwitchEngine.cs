using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Plans and (where possible) performs connection-mode switches for a connected phone (roadmap Stage C3)
/// — the equivalent of WPinternals' SwitchModeViewModel. The transition table is pure logic and
/// unit-tested; the live switch issues the mapped command via <see cref="LumiaFlashProtocol"/> and then
/// waits for the device to re-enumerate in the new mode (verified by <see cref="DeviceDetectionEngine"/>).
/// Entering flash mode from a booted phone cannot be done over USB and is reported as a manual step with
/// clear instructions rather than a fake automated action.
/// </summary>
public sealed class ModeSwitchEngine
{
    private readonly IActivityLog _log;

    public ModeSwitchEngine(IActivityLog log) => _log = log;

    /// <summary>Pure transition planner (no I/O) — unit-tested.</summary>
    public static ModeSwitchPlan Plan(LumiaConnectionMode current, LumiaConnectionMode target)
    {
        if (current == target)
            return new ModeSwitchPlan { From = current, To = target, Automatable = false, Message = $"Already in {target} mode." };

        // From flash mode LES can command the common switches directly.
        if (current == LumiaConnectionMode.Flash)
        {
            switch (target)
            {
                case LumiaConnectionMode.MassStorage:
                    return Auto(current, target, LumiaFlashProtocol.Signatures.MassStorage,
                        "Switching the phone from flash mode into mass-storage mode.");
                case LumiaConnectionMode.Normal:
                    return Auto(current, target, LumiaFlashProtocol.Signatures.RebootNormal,
                        "Rebooting the phone into its operating system.");
            }
        }

        if (current == LumiaConnectionMode.MassStorage)
        {
            switch (target)
            {
                case LumiaConnectionMode.Flash:
                    return Auto(current, target, LumiaFlashProtocol.Signatures.RebootFlash,
                        "Rebooting the phone back into flash mode.");
                case LumiaConnectionMode.Normal:
                    return Auto(current, target, LumiaFlashProtocol.Signatures.RebootNormal,
                        "Rebooting the phone into its operating system.");
            }
        }

        // Entering flash mode from a booted/normal phone, or anything out of EDL, is a physical step.
        if (target == LumiaConnectionMode.Flash)
            return Manual(current, target,
                "Entering flash mode needs the phone's buttons:",
                "Power the phone off completely.",
                "Hold Volume-Down.",
                "While holding it, connect the USB cable.",
                "Release when the phone shows it is in flash/UEFI mode.");

        if (target == LumiaConnectionMode.EmergencyDownload)
            return Manual(current, target,
                "Emergency Download (9008) is a recovery mode entered by the phone's low-level loader; it cannot be commanded from here.",
                "Follow the model-specific EDL entry (test point or the documented button sequence) only if a normal flash is not possible.");

        return new ModeSwitchPlan
        {
            From = current, To = target, Automatable = false,
            Message = $"No known automatic switch from {current} to {target}; reconnect the phone in the required mode."
        };
    }

    private static ModeSwitchPlan Auto(LumiaConnectionMode from, LumiaConnectionMode to, string sig, string message)
        => new() { From = from, To = to, Automatable = true, CommandSignature = sig, Message = message,
                   Steps = new[] { message, "Wait for the phone to re-appear in the new mode." } };

    private static ModeSwitchPlan Manual(LumiaConnectionMode from, LumiaConnectionMode to, string message, params string[] steps)
        => new() { From = from, To = to, Automatable = false, Message = message, Steps = steps };

    /// <summary>Issues the planned switch command over the protocol (when the plan is automatable).</summary>
    public void Execute(LumiaFlashProtocol protocol, ModeSwitchPlan plan)
    {
        if (!plan.Automatable || plan.CommandSignature is null)
            throw new InvalidOperationException("This mode switch is manual and cannot be issued over USB.");
        _log.Info("Mode", plan.Message);
        protocol.SendModeCommand(plan.CommandSignature);
    }
}
