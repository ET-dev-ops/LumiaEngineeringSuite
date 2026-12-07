using System.Diagnostics;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Finds the thor2.exe that Windows Device Recovery Tool installed (LES never bundles it), or a copy the
/// user chose, and checks that WDRT's emergency WinUSB driver is in the driver store. A file only counts
/// as thor2 when its version info says ProductName "THOR2".
/// </summary>
public static class Thor2Locator
{
    private const string WdrtRelative = @"Microsoft Care Suite\Windows Device Recovery Tool\thor2.exe";

    /// <summary>The emergency driver's original INF name ("Care Suite Emergency Connectivity").</summary>
    public const string EmergencyDriverInf = "emergencydownload.inf";

    /// <summary>The default places WDRT installs thor2, most likely first.</summary>
    public static IEnumerable<string> DefaultCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetEnvironmentVariable("ProgramW6432") ?? ""
                 })
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var p = Path.Combine(root, WdrtRelative);
            if (seen.Add(p)) yield return p;
        }
    }

    /// <summary>
    /// Locates thor2. A user override wins when it is set; otherwise the WDRT install paths are tried.
    /// Does not check the driver (see <see cref="CheckEmergencyDriverAsync"/>).
    /// </summary>
    public static Thor2Install Locate(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            var o = Inspect(overridePath);
            o.FromOverride = true;
            return o;
        }

        foreach (var candidate in DefaultCandidates())
            if (File.Exists(candidate)) return Inspect(candidate);

        return new Thor2Install
        {
            Found = false,
            Error = "thor2.exe was not found in the Windows Device Recovery Tool folder."
        };
    }

    /// <summary>Checks one path: it must exist and identify itself as THOR2.</summary>
    public static Thor2Install Inspect(string path)
    {
        var r = new Thor2Install { Path = path };
        if (!File.Exists(path)) { r.Error = $"{path} does not exist."; return r; }
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            if (!string.Equals(v.ProductName?.Trim(), "THOR2", StringComparison.OrdinalIgnoreCase))
            {
                r.Error = $"{Path.GetFileName(path)} is not thor2 (its product name is \"{v.ProductName}\").";
                return r;
            }
            r.Version = v.FileVersion ?? v.ProductVersion;
            r.Found = true;
        }
        catch (Exception ex) { r.Error = "Could not read thor2's version: " + ex.Message; }
        return r;
    }

    /// <summary>True when <c>pnputil /enum-drivers</c> output lists WDRT's emergency driver. Pure.</summary>
    public static bool DriverListContainsEmergencyDriver(string? pnputilOutput) =>
        !string.IsNullOrEmpty(pnputilOutput) &&
        pnputilOutput.Contains(EmergencyDriverInf, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Asks pnputil (no admin needed) whether the emergency driver is in the driver store. Returns null
    /// when the check itself could not run, so the UI can say "unknown" instead of guessing.
    /// </summary>
    public static async Task<bool?> CheckEmergencyDriverAsync(ProcessRunner runner, CancellationToken ct = default)
    {
        try
        {
            var r = await runner.RunAsync("pnputil.exe", new[] { "/enum-drivers" },
                timeout: TimeSpan.FromSeconds(60), cancellationToken: ct).ConfigureAwait(false);
            if (r.TimedOut || r.ExitCode != 0) return null;
            return DriverListContainsEmergencyDriver(r.StandardOutput);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    /// <summary>Names of the running processes (without .exe), for blocker checks.</summary>
    public static IReadOnlyList<string> RunningProcessNames()
    {
        var names = new List<string>();
        foreach (var p in Process.GetProcesses())
        {
            try { names.Add(p.ProcessName); } catch { }
            finally { p.Dispose(); }
        }
        return names;
    }
}
