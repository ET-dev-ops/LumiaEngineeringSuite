using System.Text;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Makes an applied Windows image bootable from a UEFI ESP. It tries bcdboot first; when bcdboot fails
/// (exit 193 on an x64 host for an ARM64 image is the known case) or leaves the ESP incomplete, it builds
/// the boot store by hand: copies the boot manager files out of the applied image, puts the removable-
/// media loader at <c>EFI\Boot\bootaa64.efi</c>, and writes the BCD with bcdedit using a fixed loader
/// GUID. Success is decided by checking the files on the ESP, never by an exit code alone.
/// Requires administrator rights (the ESP is only writable elevated).
/// </summary>
public sealed class WindowsBootWriter
{
    private readonly ProcessRunner _proc;
    private readonly IActivityLog _log;

    public WindowsBootWriter(ProcessRunner proc, IActivityLog log)
    {
        _proc = proc;
        _log = log;
    }

    public sealed record Outcome(bool Ok, BootConfigResult BcdbootResult, int BcdbootExitCode, bool UsedManualStore,
        IReadOnlyList<string> Missing, string Log);

    public const string RemovableLoader = @"EFI\Boot\bootaa64.efi";

    /// <param name="windowsDrive">Drive the image was applied to, e.g. "W:".</param>
    /// <param name="espDrive">Drive the ESP is mounted at, e.g. "S:".</param>
    public async Task<Outcome> WriteAsync(string windowsDrive, string espDrive, CancellationToken ct)
    {
        var w = LumiaBootCommands.NormalizeDrive(windowsDrive);
        var s = LumiaBootCommands.NormalizeDrive(espDrive);
        var log = new StringBuilder();

        _log.Info("Boot", $"Writing boot configuration with bcdboot ({w}\\Windows → {s})…");
        var bcdboot = await _proc.RunAsync("bcdboot.exe", new[] { $@"{w}\Windows", "/s", s, "/f", "UEFI", "/l", "en-us" },
            timeout: TimeSpan.FromMinutes(5), cancellationToken: ct).ConfigureAwait(false);
        var bcdbootResult = BootConfigAnalyzer.InterpretExitCode(bcdboot.ExitCode);
        log.AppendLine($"bcdboot exit {bcdboot.ExitCode}: {Trim(bcdboot.StandardOutput + bcdboot.StandardError)}");

        if (bcdbootResult == BootConfigResult.Ok)
        {
            EnsureRemovableLoader(w, s, log);
            var (ok, missing) = Validate(s);
            if (ok) return new Outcome(true, bcdbootResult, bcdboot.ExitCode, false, missing, log.ToString());
            log.AppendLine("bcdboot reported success but the ESP is incomplete: " + string.Join("; ", missing));
        }

        _log.Warn("Boot", $"bcdboot did not produce a bootable ESP (exit {bcdboot.ExitCode}); writing the boot store by hand…");
        try
        {
            var bootSrc = Path.Combine(w + @"\", "Windows", "Boot", "EFI");
            var bootmgfw = Path.Combine(bootSrc, "bootmgfw.efi");
            if (!File.Exists(bootmgfw))
            {
                log.AppendLine($"{bootmgfw} is missing — the applied image has no UEFI boot manager.");
                return new Outcome(false, bcdbootResult, bcdboot.ExitCode, true, new[] { bootmgfw }, log.ToString());
            }

            var msBoot = Path.Combine(s + @"\", "EFI", "Microsoft", "Boot");
            CopyTree(bootSrc, msBoot);
            var fonts = Path.Combine(w + @"\", "Windows", "Boot", "Fonts");
            if (Directory.Exists(fonts)) CopyTree(fonts, Path.Combine(msBoot, "Fonts"));
            Directory.CreateDirectory(Path.Combine(s + @"\", "EFI", "Boot"));
            File.Copy(bootmgfw, Path.Combine(s + @"\", RemovableLoader), overwrite: true);

            // A store bcdboot may have half-written would make /createstore fail.
            var store = Path.Combine(msBoot, "BCD");
            foreach (var f in Directory.EnumerateFiles(msBoot, "BCD*", SearchOption.TopDirectoryOnly))
                File.Delete(f);

            var steps = await RunStepsAsync(LumiaBootCommands.WindowsStoreCommands(store, s, w), ct).ConfigureAwait(false);
            log.Append(steps.Log);
            if (!steps.Ok)
                return new Outcome(false, bcdbootResult, bcdboot.ExitCode, true, new[] { "BCD: " + steps.FailedStep }, log.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.AppendLine("Copying the boot files failed: " + ex.Message);
            return new Outcome(false, bcdbootResult, bcdboot.ExitCode, true, new[] { ex.Message }, log.ToString());
        }

        var (manualOk, manualMissing) = Validate(s);
        return new Outcome(manualOk, bcdbootResult, bcdboot.ExitCode, true, manualMissing, log.ToString());
    }

    public sealed record StepsResult(bool Ok, string? FailedStep, string Log);

    /// <summary>Runs bcdedit steps in order; stops at the first failure of a step not marked <c>MayFail</c>.</summary>
    public async Task<StepsResult> RunStepsAsync(IEnumerable<BcdStep> steps, CancellationToken ct)
    {
        var log = new StringBuilder();
        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            if (step.SkipIfProbeSucceeds is { } probe)
            {
                var p = await _proc.RunAsync("bcdedit.exe", probe, timeout: TimeSpan.FromSeconds(30), cancellationToken: ct)
                    .ConfigureAwait(false);
                if (p.Success) { log.AppendLine($"[skip] {step.Purpose} (already present)"); continue; }
            }
            var r = await _proc.RunAsync("bcdedit.exe", step.Args, timeout: TimeSpan.FromSeconds(30), cancellationToken: ct)
                .ConfigureAwait(false);
            var output = Trim(r.StandardOutput + " " + r.StandardError);
            if (r.Success) { log.AppendLine($"[ok] {step.Purpose}"); continue; }
            log.AppendLine($"[{(step.MayFail ? "ignored" : "FAILED")}] {step.Purpose}: exit {r.ExitCode} {output}");
            if (!step.MayFail)
            {
                _log.Error("Boot", $"bcdedit failed at \"{step.Purpose}\": {output}");
                return new StepsResult(false, step.Purpose, log.ToString());
            }
        }
        return new StepsResult(true, null, log.ToString());
    }

    /// <summary>
    /// The ESP must hold the BCD store, the boot manager and the removable-media loader
    /// (<c>EFI\Boot\bootaa64.efi</c>) — the Lumia WOA UEFI boots through the latter.
    /// </summary>
    public static (bool Ok, List<string> Missing) Validate(string espDrive)
    {
        var root = LumiaBootCommands.NormalizeDrive(espDrive) + @"\";
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(f => f.Substring(root.Length)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, new List<string> { $"ESP {root} unreadable: {ex.Message}" });
        }
        var (ok, missing) = BootConfigAnalyzer.ValidateEsp(files);
        if (!files.Any(f => f.Equals(RemovableLoader, StringComparison.OrdinalIgnoreCase)))
        {
            missing.Add(RemovableLoader);
            ok = false;
        }
        return (ok, missing);
    }

    private static void EnsureRemovableLoader(string w, string s, StringBuilder log)
    {
        try
        {
            var target = Path.Combine(s + @"\", RemovableLoader);
            if (File.Exists(target)) return;
            var src = new[]
            {
                Path.Combine(s + @"\", "EFI", "Microsoft", "Boot", "bootmgfw.efi"),
                Path.Combine(w + @"\", "Windows", "Boot", "EFI", "bootmgfw.efi"),
            }.FirstOrDefault(File.Exists);
            if (src is null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(src, target);
            log.AppendLine($"Added {RemovableLoader} from {src}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.AppendLine($"Could not add {RemovableLoader}: {ex.Message}");
        }
    }

    internal static void CopyTree(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), overwrite: true);
    }

    private static string Trim(string text, int max = 400)
    {
        text = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }
}
