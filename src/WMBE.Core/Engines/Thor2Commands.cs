using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// The thor2 argument lists for the verified recovery recipe (spec §2). Pure and unit-tested. Every run
/// gets its own <c>-logfile</c>. Arguments are passed to the process one by one through
/// <c>ProcessStartInfo.ArgumentList</c>; a single command string is never built for execution.
/// </summary>
public static class Thor2Commands
{
    /// <summary>Assumed FFU write speed for the time estimate. The real run measured ~40 MB/s.</summary>
    public const double FlashBytesPerSecond = 40d * 1024 * 1024;

    /// <summary>Step 1: Sahara uploads the programmer, Firehose writes the emergency payload. ~10 s.</summary>
    public static Thor2Step Emergency(RecoveryPackage pkg, string logFile) => new()
    {
        Stage = RecoveryStage.Emergency,
        Title = "Emergency flash (boot chain + GPT)",
        LogFile = logFile,
        Expected = TimeSpan.FromSeconds(10),
        Arguments = new[]
        {
            "-mode", "emergency",
            "-hexfile", Require(pkg.Programmer, "programmer"),
            "-edfile", Require(pkg.Payload, "payload"),
            "-ffufile", Require(pkg.Ffu, "FFU"),
            "-skipffuflash",
            "-logfile", logFile
        }
    };

    /// <summary>Step 2: write the full FFU in flash mode, with the full NVI update. ~68 s for 2.6 GB.</summary>
    public static Thor2Step UefiFlash(RecoveryPackage pkg, string logFile) => new()
    {
        Stage = RecoveryStage.FfuFlash,
        Title = "FFU flash (Windows 10 Mobile)",
        LogFile = logFile,
        Expected = ExpectedFlashTime(pkg.Ffu?.Size ?? 0),
        Arguments = new[]
        {
            "-mode", "uefiflash",
            "-ffufile", Require(pkg.Ffu, "FFU"),
            "-do_full_nvi_update",
            "-logfile", logFile
        }
    };

    /// <summary>Step 3: reboot the phone out of flash mode.</summary>
    public static Thor2Step Reboot(string logFile) => new()
    {
        Stage = RecoveryStage.Reboot,
        Title = "Reboot the phone",
        LogFile = logFile,
        Expected = TimeSpan.FromSeconds(5),
        Arguments = new[] { "-mode", "rnd", "-reboot", "-logfile", logFile }
    };

    /// <summary>FFU size ÷ ~40 MB/s, plus a little setup time; at least 30 s.</summary>
    public static TimeSpan ExpectedFlashTime(long ffuBytes)
    {
        var seconds = ffuBytes <= 0 ? 0 : ffuBytes / FlashBytesPerSecond;
        return TimeSpan.FromSeconds(Math.Max(30, Math.Ceiling(seconds) + 5));
    }

    private static string Require(RecoveryFile? f, string what) =>
        f?.Path ?? throw new InvalidOperationException($"The recovery package has no {what} file.");
}
