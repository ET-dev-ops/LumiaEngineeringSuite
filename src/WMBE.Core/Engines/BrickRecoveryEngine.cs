using System.Diagnostics;
using System.Text;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Runs a brick recovery by driving Microsoft's thor2.exe through the verified recipe (spec §2):
/// emergency flash → FFU flash → reboot → wait for the phone to boot. Safety rules (spec §6) are enforced
/// here, not in the UI: the phone is re-detected and every precondition re-checked right before the run;
/// the typed token is required; each thor2 run gets its own log; firmware files are hashed before and
/// after; thor2 is <b>never</b> killed (no timeout, no cancellation while it runs — cancel only takes effect
/// between stages); and success means the phone re-enumerated in normal mode, never an exit code alone.
/// </summary>
public sealed class BrickRecoveryEngine
{
    private readonly ProcessRunner _runner;
    private readonly DeviceDetectionEngine _detection;
    private readonly IActivityLog _log;

    public static readonly TimeSpan FlashModeWait = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan BootWait = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    public BrickRecoveryEngine(ProcessRunner runner, DeviceDetectionEngine detection, IActivityLog log)
    {
        _runner = runner;
        _detection = detection;
        _log = log;
    }

    /// <summary>A new, timestamped folder for this run's thor2 logs (kept after the run).</summary>
    public static string NewLogFolder(string? rmCode) =>
        Path.Combine(AppPaths.LocalAppData, "Backups", $"Recovery-{rmCode ?? "phone"}-{DateTime.Now:yyyyMMdd-HHmmss}");

    /// <summary>Detects devices and blockers and builds the plan a run would use right now. Read-only.</summary>
    public async Task<(RecoveryPlan Plan, DeviceDetectionResult Devices)> PlanAsync(
        RecoveryPackage? pkg, Thor2Install thor2, string logFolder, CancellationToken ct = default)
    {
        var devices = await _detection.DetectAsync(ct).ConfigureAwait(false);
        var blockers = RecoveryPlanner.FindBlockers(Thor2Locator.RunningProcessNames(), thor2, devices.Devices);
        return (RecoveryPlanner.Plan(devices.Devices, pkg, blockers, logFolder), devices);
    }

    /// <summary>
    /// Runs the recovery. <paramref name="betweenStages"/> is honoured only between stages and while
    /// waiting for the phone to re-appear — never while thor2 is running.
    /// </summary>
    public async Task<RecoveryRunResult> RunAsync(RecoveryPackage pkg, Thor2Install thor2, string? confirmationToken,
        IProgress<RecoveryProgress>? progress = null, CancellationToken betweenStages = default)
    {
        var result = new RecoveryRunResult();

        // ---- Gate: package, thor2, fresh detection + blockers, token ----
        if (!pkg.IsValid) return Fail(result, "The firmware files did not pass the checks.");
        if (!thor2.Found || thor2.Path is null) return Fail(result, "thor2.exe is not available.");

        var folder = NewLogFolder(pkg.RmCode);
        var (plan, _) = await PlanAsync(pkg, thor2, folder, betweenStages).ConfigureAwait(false);
        if (!plan.CanRun) return Fail(result, plan.Refusal ?? "The recovery cannot start.");

        if (!string.Equals(confirmationToken?.Trim(), plan.RequiredToken, StringComparison.Ordinal))
            return Fail(result, $"Confirmation mismatch: type \"{plan.RequiredToken}\" exactly. Nothing was sent to the phone.");

        // ---- Hash the originals (rule 3) ----
        try
        {
            if (pkg.Files.Any(f => f.Sha256 is null))
            {
                Report(progress, plan.Steps[0].Stage, "Hashing the firmware files…");
                await Task.Run(() => RecoveryPackageValidator.HashAll(pkg, null, betweenStages), betweenStages).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { return Fail(result, "Cancelled before anything was sent to the phone."); }
        var before = pkg.Files.ToDictionary(f => f.Path, f => f.Sha256!, StringComparer.OrdinalIgnoreCase);

        Directory.CreateDirectory(folder);
        result.LogFolder = folder;
        _log.Warn("Recovery", $"Starting brick recovery of {pkg.RmCode} at {plan.StartStage}. Logs: {folder}");

        // Stage list for the timeline.
        foreach (var s in plan.Steps) result.Stages.Add(new DeploymentStageResult { Name = s.Title });
        var verify = new DeploymentStageResult { Name = "Phone boots Windows" };
        result.Stages.Add(verify);

        // ---- Run each thor2 stage ----
        for (int i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            var stage = result.Stages[i];

            if (betweenStages.IsCancellationRequested)
                return Cancelled(result, i, "Cancelled between stages. ");

            // Preconditions that depend on the previous stage.
            if (step.Stage == RecoveryStage.Reboot || (step.Stage == RecoveryStage.FfuFlash && i > 0))
            {
                // FFU flash after emergency was already waited for; the reboot needs the phone still in flash mode.
                var flashCount = RecoveryPlanner.CountPhones((await _detection.DetectAsync(CancellationToken.None).ConfigureAwait(false)).Devices,
                    LumiaConnectionMode.Flash);
                if (flashCount != 1)
                {
                    stage.Status = DeploymentStageStatus.Failed;
                    stage.Detail = $"Expected exactly one phone in flash mode, found {flashCount}.";
                    Report(progress, step.Stage, stage.Detail, DeploymentStageStatus.Failed);
                    return Fail(result, $"{step.Title} was not started: {stage.Detail}", skipFrom: i + 1);
                }
            }

            stage.Status = DeploymentStageStatus.Running;
            stage.Detail = "Starting thor2…";
            Report(progress, step.Stage, stage.Detail, expected: step.Expected);

            var (exit, outcome, console) = await RunThor2Async(thor2.Path, step, progress).ConfigureAwait(false);
            await WriteConsoleAsync(folder, step, console).ConfigureAwait(false);

            stage.ExitCode = exit;
            stage.Evidence = step.LogFile;
            if (!Thor2OutputParser.Succeeded(step.Stage, outcome, exit))
            {
                stage.Status = DeploymentStageStatus.Failed;
                stage.Detail = Thor2OutputParser.ExplainFailure(step.Stage, outcome, exit);
                Report(progress, step.Stage, stage.Detail, DeploymentStageStatus.Failed);
                AddDiagnostics(result, step, outcome, console);
                return Fail(result, $"{step.Title} failed: {stage.Detail}", skipFrom: i + 1);
            }

            stage.Detail = SuccessDetail(step.Stage, outcome);

            // ---- Wait for the phone to re-appear where the next stage needs it ----
            if (step.Stage is RecoveryStage.Emergency or RecoveryStage.Reboot)
            {
                var (mode, wait, label) = step.Stage == RecoveryStage.Emergency
                    ? (LumiaConnectionMode.Flash, FlashModeWait, "flash mode (045E:0A02)")
                    : (LumiaConnectionMode.Normal, BootWait, "Windows (045E:0A00)");
                Report(progress, step.Stage, $"Waiting for the phone to appear in {label}…", expected: wait);
                DeviceDetectionResult? seen;
                try { seen = await WaitForModeAsync(mode, wait, step.Stage, progress, betweenStages).ConfigureAwait(false); }
                catch (OperationCanceledException) { return Cancelled(result, i + 1, $"{step.Title} finished; cancelled while waiting for the phone. "); }

                if (seen is null)
                {
                    stage.Status = step.Stage == RecoveryStage.Reboot ? DeploymentStageStatus.Ok : DeploymentStageStatus.Failed;
                    if (step.Stage == RecoveryStage.Emergency)
                    {
                        stage.Detail += $" But the phone did not appear in {label} within {wait.TotalSeconds:0} s.";
                        Report(progress, step.Stage, stage.Detail, DeploymentStageStatus.Failed);
                        result.Diagnostics.Add("Unplug the phone, hold Power + Volume Down for about 10 s, plug it back in, then refresh — it should show as \"Lumia BootMgr\" or in EDL again.");
                        return Fail(result, $"The phone did not reach flash mode after the emergency flash.", skipFrom: i + 1);
                    }
                    verify.Status = DeploymentStageStatus.Failed;
                    verify.Detail = $"The phone did not appear in {label} within {wait.TotalMinutes:0} min.";
                    Report(progress, RecoveryStage.VerifyBoot, verify.Detail, DeploymentStageStatus.Failed);
                    return Fail(result, "thor2 reported success, but the phone has not booted Windows. It is not counted as recovered. " +
                                        "Leave it connected a few more minutes, then refresh; if it stays dark, run the recovery again.");
                }

                if (step.Stage == RecoveryStage.Reboot)
                {
                    var phone = seen.Devices.FirstOrDefault(d => d.Mode == LumiaConnectionMode.Normal);
                    verify.Status = DeploymentStageStatus.Ok;
                    verify.Detail = phone is not null && pkg.RmCode is not null &&
                                    phone.Name.Contains(pkg.RmCode, StringComparison.OrdinalIgnoreCase)
                        ? $"Booted: Windows reports \"{phone.Name}\"."
                        : $"Booted: the phone is back in normal mode ({phone?.Name ?? "045E:0A00"}).";
                    Report(progress, RecoveryStage.VerifyBoot, verify.Detail, DeploymentStageStatus.Ok);
                }
            }

            stage.Status = DeploymentStageStatus.Ok;
            Report(progress, step.Stage, stage.Detail, DeploymentStageStatus.Ok);
        }

        // ---- Originals unchanged (rule 3) ----
        string? changed = null;
        try
        {
            foreach (var f in pkg.Files)
                if (!string.Equals(RecoveryPackageValidator.Sha256File(f.Path), before[f.Path], StringComparison.OrdinalIgnoreCase))
                    changed = f.Name;
        }
        catch (Exception ex) { changed = "(could not re-hash: " + ex.Message + ")"; }
        if (changed is not null)
            return Fail(result, $"The phone booted, but the firmware file {changed} changed during the run. Do not reuse that folder; restore the files from a clean copy.");

        result.Succeeded = verify.Status == DeploymentStageStatus.Ok;
        result.Summary = result.Succeeded
            ? $"Recovered: the {pkg.RmCode} booted Windows 10 Mobile. Firmware files are unchanged."
            : "The run finished without confirming that the phone booted.";
        result.WhatNext = "The bootloader is locked again. Unlock it with WPinternals before deploying Windows on ARM.";
        _log.Info("Recovery", result.Summary);
        return result;
    }

    // -------------------------------------------------------------------------------------------

    private async Task<(int Exit, Thor2Outcome Outcome, string Console)> RunThor2Async(
        string thor2Path, Thor2Step step, IProgress<RecoveryProgress>? progress)
    {
        var live = new Thor2Outcome();
        var sw = Stopwatch.StartNew();
        using var ticker = new CancellationTokenSource();
        object gate = new();
        string lastMessage = "thor2 is running…";

        void Push()
        {
            string msg; int? pct;
            lock (gate) { msg = lastMessage; pct = live.Percent; }
            var overdue = sw.Elapsed > step.Expected + TimeSpan.FromMinutes(step.Stage == RecoveryStage.FfuFlash ? 8 : 2);
            Report(progress, step.Stage, overdue ? msg + " — taking longer than expected; do not unplug the phone." : msg,
                percent: pct, elapsed: sw.Elapsed, expected: step.Expected);
        }

        // Elapsed time keeps moving even when thor2 prints nothing.
        var tick = Task.Run(async () =>
        {
            try { while (true) { await Task.Delay(1000, ticker.Token).ConfigureAwait(false); Push(); } }
            catch (OperationCanceledException) { }
        });

        _log.Info("Recovery", $"Running {step.CommandLine}");
        // No timeout and no cancellation token: ProcessRunner kills the process on either, and thor2 must
        // never be killed mid-flash (spec rule 4).
        var r = await _runner.RunWithProgressAsync(thor2Path, step.Arguments, seg =>
        {
            lock (gate)
            {
                Thor2OutputParser.Apply(live, seg);
                if (live.StateLine is not null) lastMessage = live.StateLine;
                if (live.Percent is int p) lastMessage = $"Writing the FFU — {p}%";
            }
        }, workingDirectory: Path.GetDirectoryName(thor2Path), timeout: null, cancellationToken: CancellationToken.None)
            .ConfigureAwait(false);

        ticker.Cancel();
        await tick.ConfigureAwait(false);

        // The verdict reads both the log file and the console (the console has Percents/platform lines).
        string logText = "";
        try { if (File.Exists(step.LogFile)) logText = await File.ReadAllTextAsync(step.LogFile).ConfigureAwait(false); }
        catch (Exception ex) { _log.Warn("Recovery", "Could not read thor2 log: " + ex.Message); }
        var outcome = Thor2OutputParser.Parse(logText + "\n" + r.StandardOutput);
        var console = r.StandardOutput + (string.IsNullOrWhiteSpace(r.StandardError) ? "" : "\n--- stderr ---\n" + r.StandardError);
        _log.Info("Recovery", $"thor2 {step.Stage} exited {r.ExitCode} after {sw.Elapsed.TotalSeconds:0} s.");
        return (r.ExitCode, outcome, console);
    }

    private async Task<DeviceDetectionResult?> WaitForModeAsync(LumiaConnectionMode mode, TimeSpan wait,
        RecoveryStage stage, IProgress<RecoveryProgress>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < wait)
        {
            ct.ThrowIfCancellationRequested();
            var d = await _detection.DetectAsync(ct).ConfigureAwait(false);
            bool present = mode == LumiaConnectionMode.Normal
                ? d.Devices.Any(x => x.Mode == LumiaConnectionMode.Normal)
                : RecoveryPlanner.CountPhones(d.Devices, mode) == 1;
            if (present) return d;
            Report(progress, stage, $"Waiting for the phone… ({sw.Elapsed.TotalSeconds:0} s)", elapsed: sw.Elapsed, expected: wait);
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
        return null;
    }

    private static string SuccessDetail(RecoveryStage stage, Thor2Outcome o) => stage switch
    {
        RecoveryStage.Emergency => "Programmer and emergency payload written" +
                                   (o.EmmcSectors is long s ? $" (eMMC {s:N0} sectors)." : "."),
        RecoveryStage.FfuFlash => "FFU written; root key hash matched" +
                                  (o.RestoreFromRam ? "; device data restored from RAM." : "."),
        RecoveryStage.Reboot => "Reboot sent.",
        _ => "Done."
    };

    private static void AddDiagnostics(RecoveryRunResult result, Thor2Step step, Thor2Outcome o, string console)
    {
        string tail = "";
        try
        {
            var text = File.Exists(step.LogFile) ? File.ReadAllText(step.LogFile) : console;
            tail = string.Join(Environment.NewLine, text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).TakeLast(15));
        }
        catch { tail = console; }

        foreach (var e in o.Errors.Take(5)) result.Diagnostics.Add("thor2 error: " + e);

        if (step.Stage == RecoveryStage.Emergency)
        {
            result.Diagnostics.Add("Likely causes, most likely first:");
            result.Diagnostics.Add("1. WPinternals or WDRT is holding the phone. Close them.");
            result.Diagnostics.Add("2. Wrong driver: the phone shows as \"Qualcomm HS-USB QDLoader 9008 (COMx)\" instead of the Care Suite WinUSB device.");
            result.Diagnostics.Add("3. Wrong programmer for the phone's SoC.");
            result.Diagnostics.Add("4. The phone left EDL. Unplug it, hold Power + Volume Down about 10 s, and plug it back in.");
        }
        else if (o.RkhMismatch)
        {
            result.Diagnostics.Add("The FFU's root key hash differs from the phone's: it is for another model or variant. Use the FFU for this phone's exact product code.");
        }
        if (tail.Length > 0) result.Diagnostics.Add("Last log lines:" + Environment.NewLine + tail);
    }

    private static async Task WriteConsoleAsync(string folder, Thor2Step step, string console)
    {
        try
        {
            var name = $"thor2-{step.Stage.ToString().ToLowerInvariant()}-console.txt";
            await File.WriteAllTextAsync(Path.Combine(folder, name), console, Encoding.UTF8).ConfigureAwait(false);
        }
        catch { /* the -logfile is the primary record */ }
    }

    private static void Report(IProgress<RecoveryProgress>? p, RecoveryStage stage, string message,
        DeploymentStageStatus status = DeploymentStageStatus.Running, int? percent = null,
        TimeSpan elapsed = default, TimeSpan expected = default) =>
        p?.Report(new RecoveryProgress
        {
            Stage = stage, Status = status, Message = message, Percent = percent, Elapsed = elapsed, Expected = expected
        });

    private static RecoveryRunResult Fail(RecoveryRunResult r, string summary, int? skipFrom = null)
    {
        if (skipFrom is int k)
            for (int j = k; j < r.Stages.Count; j++)
                if (r.Stages[j].Status == DeploymentStageStatus.Pending) r.Stages[j].Status = DeploymentStageStatus.Skipped;
        r.Succeeded = false;
        r.Summary = summary;
        return r;
    }

    private static RecoveryRunResult Cancelled(RecoveryRunResult r, int fromStage, string prefix) =>
        Fail(r, prefix + "Nothing more was sent to the phone. Refresh to see its state; you can run the recovery again from there.", fromStage);
}
