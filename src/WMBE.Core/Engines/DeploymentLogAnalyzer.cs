using System.Text.RegularExpressions;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Diagnostics engine: parses a WOA Deployer log and infers what actually happened during
/// deployment. Its first and most important case is the "boot configuration failed but deployment
/// reported success" pattern (bcdboot exits non-zero, the BCD store is never written, yet the run
/// is reported successful) which leaves a partitioned, imaged device that cannot boot.
///
/// This is read-only evidence-based analysis — every finding carries the log line that supports it.
/// </summary>
public sealed class DeploymentLogAnalyzer
{
    private readonly IActivityLog _log;
    public DeploymentLogAnalyzer(IActivityLog log) => _log = log;

    private static readonly Regex ExitCodeRx = new(@"ExitCode:\s*(-?\d+)", RegexOptions.Compiled);
    private static readonly Regex VersionRx = new(@"WOA Deployer\D*v?(\d+\.\d+(?:\.\d+)?)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public DeploymentLogAnalysis Analyze(string path, CancellationToken ct = default)
    {
        var text = File.ReadAllText(path);
        var a = AnalyzeText(text);
        a.FilePath = path;
        _log.Info("Diagnostics", $"Analyzed {Path.GetFileName(path)}: {a.Verdict} ({a.Findings.Count} finding(s)).");
        return a;
    }

    /// <summary>Analyzes WOA deployment log text (no I/O) — unit-testable.</summary>
    public static DeploymentLogAnalysis AnalyzeText(string text)
    {
        var a = new DeploymentLogAnalysis();
        var lines = text.Replace("\r\n", "\n").Split('\n');

        // Deployer version (searched across the whole file).
        var vm = VersionRx.Match(text);
        if (vm.Success) a.DeployerVersion = vm.Groups[1].Value;

        // Segment into deployment attempts; analyse the last one that got furthest.
        var starts = new List<int>();
        for (int i = 0; i < lines.Length; i++)
            if (lines[i].Contains("Starting deployment", StringComparison.OrdinalIgnoreCase)) starts.Add(i);
        a.AttemptCount = starts.Count;

        int from = starts.Count > 0 ? starts[^1] : 0;
        int to = lines.Length;
        var seg = lines.Skip(from).Take(to - from).ToArray();

        // Walk the segment attributing process exit codes to the process that launched them.
        string pending = "";
        int? applyExit = null, bcdbootExit = null;
        int bcdeditFail = 0;
        bool creatingPartitions = false, gptCommitted = false, formatting = false, applyingImage = false;
        bool makingBootable = false, reportedSuccess = false;
        bool phoneDiskError = false, badWim = false;
        string bcdbootEvidence = "", applyEvidence = "";

        foreach (var raw in seg)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.Contains("Running process:", StringComparison.OrdinalIgnoreCase))
            {
                if (line.Contains("bcdboot.exe", StringComparison.OrdinalIgnoreCase)) { pending = "bcdboot"; bcdbootEvidence = line; }
                else if (line.Contains("/Apply-Image", StringComparison.OrdinalIgnoreCase)) { pending = "apply"; applyEvidence = line; }
                else if (line.Contains("bcdedit.exe", StringComparison.OrdinalIgnoreCase)) pending = "bcdedit";
                else if (line.Contains("/Add-Driver", StringComparison.OrdinalIgnoreCase)) pending = "driver";
                else pending = "other";
                continue;
            }

            if (line.Contains("End of process", StringComparison.OrdinalIgnoreCase))
            {
                var m = ExitCodeRx.Match(line);
                if (m.Success && int.TryParse(m.Groups[1].Value, out var code))
                {
                    switch (pending)
                    {
                        case "bcdboot": bcdbootExit = code; break;
                        case "apply": applyExit = code; break;
                        case "bcdedit": if (code != 0) bcdeditFail++; break;
                    }
                }
                pending = "";
                continue;
            }

            if (line.Contains("Creating partitions", StringComparison.OrdinalIgnoreCase)) creatingPartitions = true;
            if (line.Contains("GPT changes committed successfully", StringComparison.OrdinalIgnoreCase)) gptCommitted = true;
            if (line.Contains("Formatting partitions", StringComparison.OrdinalIgnoreCase)) formatting = true;
            if (line.Contains("Applying Windows Image", StringComparison.OrdinalIgnoreCase)) applyingImage = true;
            if (line.Contains("Making Installation bootable", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Making Windows installation bootable", StringComparison.OrdinalIgnoreCase)) makingBootable = true;
            if (line.Contains("Deployment successful", StringComparison.OrdinalIgnoreCase)) reportedSuccess = true;
            if (line.Contains("PhoneDiskNotFoundException", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Cannot get the Phone Disk", StringComparison.OrdinalIgnoreCase)) phoneDiskError = true;
            if (line.Contains("InvalidWimFileException", StringComparison.OrdinalIgnoreCase)) badWim = true;
        }

        a.PartitionsCreated = creatingPartitions && gptCommitted;
        a.ImageApplied = applyingImage && applyExit == 0;
        a.BcdbootExit = bcdbootExit;
        a.BcdeditFailures = bcdeditFail;
        a.ReportedSuccess = reportedSuccess;

        // ---- Verdict ----
        if (!creatingPartitions && (phoneDiskError || badWim))
            a.Verdict = DeploymentVerdict.FailedEarly;
        else if (applyExit is int ae && ae != 0)
            a.Verdict = DeploymentVerdict.ImageApplyFailed;
        else if (bcdbootExit is int be && be != 0)
            a.Verdict = DeploymentVerdict.BootConfigFailed;
        else if (reportedSuccess && (bcdbootExit is null || bcdbootExit == 0))
            a.Verdict = DeploymentVerdict.Succeeded;
        else if (!gptCommitted && creatingPartitions)
            a.Verdict = DeploymentVerdict.PartitionFailed;
        else
            a.Verdict = DeploymentVerdict.Unknown;

        BuildTimeline(a, creatingPartitions, gptCommitted, formatting, applyingImage, applyExit, makingBootable, bcdbootExit);
        BuildFindings(a, phoneDiskError, badWim, applyExit, bcdbootExit, bcdbootEvidence, applyEvidence);
        return a;
    }

    private static void BuildTimeline(DeploymentLogAnalysis a, bool creating, bool gpt, bool formatting,
        bool applying, int? applyExit, bool makingBootable, int? bcdbootExit)
    {
        a.Timeline.Add(new DeploymentStage("Partition creation",
            (creating && gpt) ? "Ok" : creating ? "Failed" : "Skipped",
            (creating && gpt) ? "SYSTEM / MSR / Windows created; GPT committed." : "Not completed."));
        a.Timeline.Add(new DeploymentStage("Format partitions",
            formatting ? "Ok" : "Skipped", formatting ? "Volumes formatted." : "Not reached."));
        a.Timeline.Add(new DeploymentStage("Apply Windows image",
            applying && applyExit == 0 ? "Ok" : applying ? "Failed" : "Skipped",
            applying ? $"DISM /Apply-Image exit {applyExit?.ToString() ?? "?"}." : "Not reached."));
        a.Timeline.Add(new DeploymentStage("Make bootable (bcdboot)",
            bcdbootExit == 0 ? "Ok" : bcdbootExit.HasValue ? "Failed" : makingBootable ? "Failed" : "Skipped",
            bcdbootExit.HasValue ? $"bcdboot exit {bcdbootExit}." : "No bcdboot result."));
        a.Timeline.Add(new DeploymentStage("Reported result",
            a.ReportedSuccess ? (a.IsFalseSuccess ? "Failed" : "Ok") : "Info",
            a.ReportedSuccess ? "Log printed \"Deployment successful\"." : "No success line."));
    }

    private static void BuildFindings(DeploymentLogAnalysis a, bool phoneDiskError, bool badWim,
        int? applyExit, int? bcdbootExit, string bcdbootEvidence, string applyEvidence)
    {
        if (a.Verdict == DeploymentVerdict.FailedEarly)
        {
            if (phoneDiskError)
                a.Findings.Add(new DiagnosticFinding(FindingSeverity.Warning,
                    "Phone not in Mass Storage Mode",
                    "Deployment aborted before partitioning because the phone disk could not be opened.",
                    "Cannot get the Phone Disk. Please, verify that the Phone is in Mass Storage Mode.",
                    "Put the device in Mass Storage Mode and retry; confirm it enumerates as a disk first."));
            if (badWim)
                a.Findings.Add(new DiagnosticFinding(FindingSeverity.Warning,
                    "Invalid / truncated WIM file",
                    "The selected install.wim could not be read (metadata parse failed) — likely truncated or corrupt.",
                    "InvalidWimFileException: Could not read the metadata from the WIM file.",
                    "Re-extract or re-download the ARM64 install.wim and verify its size/hash before deploying."));
        }

        if (applyExit is int ae && ae != 0)
            a.Findings.Add(new DiagnosticFinding(FindingSeverity.Critical,
                $"Windows image apply failed (DISM exit {ae})",
                "DISM /Apply-Image did not complete, so the Windows partition is incomplete.",
                applyEvidence, "Verify free space on the Windows partition and the image integrity, then re-apply."));

        if (bcdbootExit is int be && be != 0)
        {
            var hint = be == 193
                ? " Exit 193 (ERROR_BAD_EXE_FORMAT) typically means a host/target architecture mismatch — an x64 host bcdboot staging ARM64 boot files."
                : "";
            a.Findings.Add(new DiagnosticFinding(FindingSeverity.Critical,
                $"Boot configuration failed (bcdboot exit {be})",
                "bcdboot did not create the UEFI boot files, so the BCD store is never written to the EFI System "
                + "Partition. The following bcdedit calls then fail and the device has no boot entry — it will not boot."
                + hint,
                string.IsNullOrEmpty(bcdbootEvidence) ? $"bcdboot ... ExitCode: {be}" : bcdbootEvidence,
                "In our engine: capture bcdboot output, treat a non-zero exit as a hard stop, and validate that "
                + "\\EFI\\Microsoft\\Boot\\BCD and bootaa64.efi exist on the ESP before declaring success. Stage ARM64 "
                + "boot files with an arch-compatible method (matching bcdboot or an offline BCD build)."));

            if (a.BcdeditFailures > 0)
                a.Findings.Add(new DiagnosticFinding(FindingSeverity.Info,
                    $"{a.BcdeditFailures} follow-up bcdedit call(s) failed",
                    "These fail as a consequence of the missing BCD store created by bcdboot.",
                    "bcdedit /STORE ... /set {default} ... ExitCode: 1",
                    "Resolved once bcdboot succeeds and the BCD store exists."));
        }

        if (a.IsFalseSuccess)
            a.Findings.Add(new DiagnosticFinding(FindingSeverity.Critical,
                "False success: deployment reported successful despite a failed stage",
                "The log prints \"Deployment successful\" even though a critical stage failed. This is why the device "
                + "appears deployed but will not boot.",
                "Deployment successful",
                "Deployment must stop at the first critical failure and must never report success when the system/boot "
                + "partitions or boot configuration are missing."));

        if (a.Verdict == DeploymentVerdict.Succeeded)
            a.Findings.Add(new DiagnosticFinding(FindingSeverity.Info,
                "No boot-configuration failure detected",
                "Partitioning, image apply and boot configuration all appear to have completed.",
                "bcdboot ... ExitCode: 0", "None — this run looks healthy."));

        if (a.PartitionsCreated)
            a.Findings.Add(new DiagnosticFinding(FindingSeverity.Info,
                "Partition creation succeeded",
                "SYSTEM (EFI System Partition), MSR and Windows partitions were created and the GPT was committed.",
                "GPT changes committed successfully", "None."));
    }
}
