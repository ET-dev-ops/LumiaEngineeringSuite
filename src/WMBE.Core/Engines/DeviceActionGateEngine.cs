using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Decides, from the current connection context, which Dual Boot / Advanced actions are available and —
/// when they are not — exactly why. Pure logic (no I/O), so the UI can bind to honest enabled/disabled
/// states with real reasons instead of placeholder buttons. On-device actions stay disabled until a
/// phone is connected in mass-storage mode and LES's on-device write transport exists (both gated here).
/// </summary>
public static class DeviceActionGateEngine
{
    private const string NeedPhone = "Requires a connected phone in mass-storage mode.";
    private const string NeedTransport = "Requires a connected phone and LES's on-device write transport (staged, not yet implemented).";

    public static DeviceActionGate Evaluate(DeviceActionKind kind, DeviceActionContext ctx)
    {
        var (label, destructive) = Describe(kind);

        // Host-side housekeeping: only needs the local folder, no phone.
        if (kind == DeviceActionKind.DeleteDownloadedFolder)
        {
            return new DeviceActionGate
            {
                Kind = kind,
                Label = label,
                IsDestructive = destructive,
                Enabled = ctx.DownloadedFolderExists,
                DisabledReason = ctx.DownloadedFolderExists ? "" : "No 'Downloaded' resources folder in the active workspace."
            };
        }

        // Check Status is a read — available as soon as a phone is present in mass storage.
        if (kind == DeviceActionKind.DualBootCheckStatus)
        {
            return new DeviceActionGate
            {
                Kind = kind,
                Label = label,
                IsDestructive = false,
                Enabled = ctx.PhoneInMassStorage,
                DisabledReason = ctx.PhoneInMassStorage ? "" : NeedPhone
            };
        }

        // Collect phone logs is a read from the device — needs a connected phone but not the write transport.
        if (kind == DeviceActionKind.CollectPhoneLogs)
        {
            return new DeviceActionGate
            {
                Kind = kind,
                Label = label,
                IsDestructive = false,
                Enabled = ctx.PhoneInMassStorage,
                DisabledReason = ctx.PhoneInMassStorage ? "" : NeedPhone
            };
        }

        // Everything else writes to the device: needs a connected phone AND the on-device transport.
        var ready = ctx.PhoneInMassStorage && ctx.OnDeviceTransportReady;
        string reason;
        if (ready) reason = "";
        else if (!ctx.PhoneInMassStorage) reason = NeedPhone;
        else reason = NeedTransport;

        return new DeviceActionGate
        {
            Kind = kind,
            Label = label,
            IsDestructive = destructive,
            Enabled = ready,
            DisabledReason = reason
        };
    }

    /// <summary>Evaluates every action for the given context (stable order), for binding the whole panel.</summary>
    public static IReadOnlyList<DeviceActionGate> EvaluateAll(DeviceActionContext ctx) =>
        Enum.GetValues<DeviceActionKind>().Select(k => Evaluate(k, ctx)).ToList();

    private static (string Label, bool Destructive) Describe(DeviceActionKind kind) => kind switch
    {
        DeviceActionKind.DualBootEnable => ("Enable Dual Boot", true),
        DeviceActionKind.DualBootDisable => ("Disable Dual Boot", true),
        DeviceActionKind.DualBootCheckStatus => ("Check Status", false),
        DeviceActionKind.ForceDualBoot => ("Force Dual Boot", true),
        DeviceActionKind.ForceSingleBoot => ("Force Single Boot", true),
        DeviceActionKind.CollectPhoneLogs => ("Collect phone logs", false),
        DeviceActionKind.WoaBackup => ("Backup", false),
        DeviceActionKind.WoaRestore => ("Restore", true),
        DeviceActionKind.DeleteDownloadedFolder => ("Delete 'Downloaded' folder", true),
        _ => (kind.ToString(), false)
    };
}
