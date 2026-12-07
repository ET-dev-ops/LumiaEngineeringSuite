using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Decides what a brick recovery will do (spec §4–§6), without touching anything. Pure and unit-tested:
/// (detected devices, package, thor2, running processes) → a <see cref="RecoveryPlan"/>. An EDL phone
/// starts at the emergency stage, a flash-mode phone at the FFU flash, a booted or mass-storage phone gets
/// a manual "boot into flash mode" step, and anything unsafe — no phone, two phones, a bad package, a
/// blocking process — is a refusal with a plain reason.
/// </summary>
public static class RecoveryPlanner
{
    /// <summary>Process names (without .exe) that hold the phone's USB connection or run their own flash.</summary>
    public static readonly IReadOnlyDictionary<string, RecoveryBlocker> BlockingProcesses =
        new Dictionary<string, RecoveryBlocker>(StringComparer.OrdinalIgnoreCase)
        {
            ["WPinternals"] = new("WPinternals is running.", "Close it — it holds the phone's USB connection."),
            ["WindowsDeviceRecoveryTool"] = new("Windows Device Recovery Tool is running.", "Close it — it can take over the phone."),
            ["thor2"] = new("Another thor2 is already running.", "Wait for it to finish, or close the program that started it."),
        };

    /// <summary>The typed confirmation for a run, e.g. "RECOVER RM-1104".</summary>
    public static string RequiredToken(string? rmCode) => $"RECOVER {(rmCode ?? "").ToUpperInvariant()}";

    /// <summary>
    /// True for an entry that is a whole USB device rather than one interface of it or a software node,
    /// so one phone is counted once (a composite phone also lists "&amp;MI_xx" interfaces and an MTP node).
    /// </summary>
    public static bool IsPhysicalUsbDevice(DetectedDevice d) =>
        d.InstanceId.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) &&
        !d.InstanceId.Contains("&MI_", StringComparison.OrdinalIgnoreCase);

    /// <summary>Phones in <paramref name="mode"/>, counted once per physical USB device.</summary>
    public static int CountPhones(IEnumerable<DetectedDevice> devices, LumiaConnectionMode mode) =>
        devices.Where(d => d.Mode == mode && IsPhysicalUsbDevice(d))
               .Select(d => d.InstanceId.ToUpperInvariant())
               .Distinct()
               .Count();

    /// <summary>The blockers among the running processes, plus the tool and driver checks.</summary>
    public static List<RecoveryBlocker> FindBlockers(IEnumerable<string> runningProcessNames, Thor2Install? thor2,
        IEnumerable<DetectedDevice>? devices = null)
    {
        var list = new List<RecoveryBlocker>();
        foreach (var name in runningProcessNames.Distinct(StringComparer.OrdinalIgnoreCase))
            if (BlockingProcesses.TryGetValue(name, out var b) && !list.Contains(b)) list.Add(b);

        if (thor2 is null || !thor2.Found)
            list.Add(new("thor2.exe was not found.", "Install Windows Device Recovery Tool, or choose thor2.exe yourself."));
        if (thor2 is { EmergencyDriverInstalled: false })
            list.Add(new("WDRT's emergency driver (emergencydownload.inf) is not installed.",
                "Install Windows Device Recovery Tool — it provides the WinUSB driver thor2 needs for a phone in EDL."));

        // An EDL phone on Qualcomm's serial driver shows up as a COM port; thor2 needs the WinUSB driver.
        if (devices is not null && devices.Any(d => d.Mode == LumiaConnectionMode.EmergencyDownload &&
                                                   d.Name.Contains("(COM", StringComparison.OrdinalIgnoreCase)))
            list.Add(new("The phone in EDL is bound to Qualcomm's serial (COM port) driver.",
                "In Device Manager, update its driver to \"Care Suite Emergency Connectivity\" (installed with WDRT)."));
        return list;
    }

    /// <summary>Builds the plan. <paramref name="logFolder"/> is where each thor2 run writes its log.</summary>
    public static RecoveryPlan Plan(IReadOnlyCollection<DetectedDevice> devices, RecoveryPackage? package,
        IReadOnlyList<RecoveryBlocker> blockers, string logFolder)
    {
        var plan = new RecoveryPlan();
        plan.Blockers.AddRange(blockers);
        plan.RequiredToken = RequiredToken(package?.RmCode);

        // EDL and flash counts are exact (one entry per physical USB device) — they are what a write targets.
        // Booted / mass-storage phones only need to be noticed: a mass-storage phone can list both a USB
        // parent and a USBSTOR disk, so it is never counted, only detected.
        int edl = CountPhones(devices, LumiaConnectionMode.EmergencyDownload);
        int flash = CountPhones(devices, LumiaConnectionMode.Flash);
        bool normal = devices.Any(d => d.Mode == LumiaConnectionMode.Normal);
        bool storage = devices.Any(d => d.Mode == LumiaConnectionMode.MassStorage);
        int targets = edl + flash;

        // ---- Phone state → start stage (or a manual step / refusal) ----
        if (targets == 0)
        {
            if (normal || storage)
            {
                plan.PhoneState = storage ? "The phone is in mass-storage mode." : "The phone is running Windows (045E:0A00).";
                plan.ManualStep = "Turn the phone off, then hold Volume Up while you connect USB. A lightning-bolt screen means flash mode. Then refresh.";
                plan.Refusal = "Recovery starts from emergency or flash mode. Boot the phone into flash mode first.";
                return plan;
            }
            plan.PhoneState = "No phone found.";
            plan.Refusal = "No Lumia is connected. Connect the phone by USB and refresh.";
            return plan;
        }
        if (targets > 1 || normal || storage)
        {
            plan.PhoneState = "More than one phone is connected.";
            plan.Refusal = "Unplug every phone except the one to recover. LES sends nothing unless exactly one phone is present.";
            return plan;
        }

        if (edl == 1)
        {
            plan.PhoneState = "Hard-bricked: the phone is in Qualcomm emergency mode (05C6:9008).";
            plan.StartStage = RecoveryStage.Emergency;
        }
        else
        {
            plan.PhoneState = "Soft-bricked or ready to reflash: the phone is in flash mode (045E:0A02).";
            plan.StartStage = RecoveryStage.FfuFlash;
        }

        // ---- Package ----
        if (package is null)
        {
            plan.Refusal = "Choose the firmware folder (FFU + .ede + .edp).";
            return plan;
        }
        if (!package.IsValid)
        {
            plan.Refusal = "The firmware files did not pass the checks: " + string.Join(" ", package.Problems);
            return plan;
        }

        // ---- Steps (built even when blocked, so the user sees exactly what would run) ----
        string rm = package.RmCode ?? "phone";
        if (plan.StartStage == RecoveryStage.Emergency)
            plan.Steps.Add(Thor2Commands.Emergency(package, Path.Combine(logFolder, "thor2-emergency.log")));
        plan.Steps.Add(Thor2Commands.UefiFlash(package, Path.Combine(logFolder, "thor2-uefiflash.log")));
        plan.Steps.Add(Thor2Commands.Reboot(Path.Combine(logFolder, "thor2-reboot.log")));

        plan.Warnings.Add("Windows 10 Mobile is reinstalled: the phone's apps and data are erased.");
        plan.Warnings.Add("The bootloader ends up locked again (the FFU's GPT has no IS_UNLOCKED). Unlock it with WPinternals again before any Windows-on-ARM deployment.");
        plan.Warnings.Add("Device-unique data (DPP, modem calibration) is kept by the FFU flash's backup to RAM only if it is still intact on the phone.");
        plan.Warnings.Add("Do not unplug the phone or close LES while thor2 is writing. LES never stops thor2 mid-flash.");

        if (blockers.Count > 0)
        {
            plan.Refusal = "Fix these first: " + string.Join(" ", blockers.Select(b => b.ToString()));
            return plan;
        }

        plan.CanRun = true;
        return plan;
    }
}
