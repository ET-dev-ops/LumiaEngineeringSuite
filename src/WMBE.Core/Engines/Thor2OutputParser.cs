using System.Globalization;
using System.Text.RegularExpressions;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Reads thor2's <c>-logfile</c> output or its console transcript and reports what happened, using the
/// markers seen in real successful runs (fixtures in <c>tests/…/Fixtures/thor2</c>). Pure and unit-tested.
/// The verdict rests on the exit code, <c>Exited with success</c> and stage-specific markers; a
/// <c>D_ERR</c> line alone is not fatal (a successful FFU flash logs one).
/// </summary>
public static class Thor2OutputParser
{
    // "[16:31:43.515] D_ERR : message" in the log file; console lines have no prefix.
    private static readonly Regex LogPrefix = new(@"^\[\d{2}:\d{2}:\d{2}\.\d{3}\]\s*(D_[A-Z]+)\s*:\s?(.*)$", RegexOptions.Compiled);
    private static readonly Regex State = new(@"\[THOR2_flash_state\]\s*(.+)$", RegexOptions.Compiled);
    private static readonly Regex Percents = new(@"^Percents:\s*(\d{1,3})\s*$", RegexOptions.Compiled);
    private static readonly Regex Rkh = new(@"RKH of the device is ([0-9A-Fa-f]{64})", RegexOptions.Compiled);
    private static readonly Regex PlatformId = new(@"Platform ID of device:\s*(\S+)", RegexOptions.Compiled);
    private static readonly Regex Sectors = new(@"(?:Number of eMMC sectors:|Emmc size in sectors:|num_partition_sectors=)\s*(\d+)", RegexOptions.Compiled);
    private static readonly Regex Nvi = new(@"\[Full NVI update result\]\s*(-?\d+)", RegexOptions.Compiled);

    /// <summary>D_ERR texts seen in successful runs; they do not indicate a problem.</summary>
    private static readonly string[] HarmlessErrors =
    {
        "is not supported by this flash app version", // write param 0x43485247 during a successful FFU flash
    };

    /// <summary>Parses a whole log or console transcript.</summary>
    public static Thor2Outcome Parse(string? text)
    {
        var o = new Thor2Outcome();
        if (string.IsNullOrEmpty(text)) return o;
        foreach (var raw in text.Split('\n'))
            Apply(o, raw);
        return o;
    }

    /// <summary>Folds one line into <paramref name="o"/> (used live as console output arrives).</summary>
    public static void Apply(Thor2Outcome o, string? rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine)) return;
        var line = rawLine.TrimEnd('\r', ' ', '\t');

        string level = "";
        var m = LogPrefix.Match(line);
        if (m.Success) { level = m.Groups[1].Value; line = m.Groups[2].Value.TrimEnd(); }

        if (level == "D_ERR")
        {
            if (!HarmlessErrors.Any(h => line.Contains(h, StringComparison.OrdinalIgnoreCase)))
                o.Errors.Add(line);
            return;
        }

        if ((m = State.Match(line)).Success) { o.StateLine = m.Groups[1].Value.Trim(); return; }
        if ((m = Percents.Match(line)).Success)
        {
            if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p is >= 0 and <= 100)
                o.Percent = p;
            return;
        }

        if (line.Contains("EMERGENCY FLASH START", StringComparison.Ordinal)) o.EmergencyStarted = true;
        else if (line.Contains("DONE_RESP received", StringComparison.Ordinal)) o.SaharaDone = true;
        else if (line.Contains("Successfully configured FIREHOSE", StringComparison.Ordinal)) o.FirehoseConfigured = true;
        else if (line.Contains("EMERGENCY FLASH END", StringComparison.Ordinal)) o.EmergencyEnded = true;
        else if (line.Contains("RKH match between device and FFU file", StringComparison.Ordinal)) o.RkhMatched = true;
        else if (line.Contains("Flashing completed successfully", StringComparison.Ordinal)) o.FlashCompleted = true;
        else if (line.Contains("Send restore backup from RAM req", StringComparison.Ordinal)) o.RestoreFromRam = true;
        else if (line.Contains("Send backup to RAM req", StringComparison.Ordinal)) o.BackupToRam = true;
        else if (line.Contains("Exited with success", StringComparison.Ordinal)) o.ExitedWithSuccess = true;

        if ((m = Rkh.Match(line)).Success) o.DeviceRkh = m.Groups[1].Value.ToUpperInvariant();
        if ((m = PlatformId.Match(line)).Success) o.PlatformId = m.Groups[1].Value;
        if ((m = Sectors.Match(line)).Success && long.TryParse(m.Groups[1].Value, out var s)) o.EmmcSectors ??= s;
        if ((m = Nvi.Match(line)).Success && int.TryParse(m.Groups[1].Value, out var n)) o.NviUpdateResult = n;
    }

    /// <summary>
    /// Whether a stage's thor2 run succeeded, by the rules in the spec (§5). The reboot stage is judged
    /// on its exit code only here — the run as a whole succeeds only when the phone boots.
    /// </summary>
    public static bool Succeeded(RecoveryStage stage, Thor2Outcome o, int exitCode) => stage switch
    {
        RecoveryStage.Emergency =>
            exitCode == 0 && o.ExitedWithSuccess && o.EmergencyEnded && o.FirehoseConfigured,
        RecoveryStage.FfuFlash =>
            exitCode == 0 && o.ExitedWithSuccess && o.RkhMatched && o.FlashCompleted,
        RecoveryStage.Reboot => exitCode == 0,
        _ => false
    };

    /// <summary>A short, plain explanation of why a stage did not succeed.</summary>
    public static string ExplainFailure(RecoveryStage stage, Thor2Outcome o, int exitCode)
    {
        if (stage == RecoveryStage.FfuFlash && o.RkhMismatch)
            return "The phone's root key hash does not match the FFU — this FFU is for a different model or variant.";

        var missing = new List<string>();
        if (exitCode != 0) missing.Add($"thor2 exited with code {exitCode}");
        if (!o.ExitedWithSuccess) missing.Add("no \"Exited with success\"");
        if (stage == RecoveryStage.Emergency)
        {
            if (!o.EmergencyStarted) missing.Add("the emergency flash never started");
            else if (!o.SaharaDone) missing.Add("the programmer upload (Sahara) did not finish");
            else if (!o.FirehoseConfigured) missing.Add("Firehose was never configured");
            if (!o.EmergencyEnded) missing.Add("no \"EMERGENCY FLASH END\"");
        }
        if (stage == RecoveryStage.FfuFlash)
        {
            if (!o.RkhMatched) missing.Add("no RKH match between the phone and the FFU");
            if (!o.FlashCompleted) missing.Add("the FFU write did not complete");
        }
        return missing.Count == 0 ? "thor2 did not report success." : string.Join("; ", missing) + ".";
    }
}
