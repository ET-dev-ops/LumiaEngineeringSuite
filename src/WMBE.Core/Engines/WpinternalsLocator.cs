using System.Diagnostics;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Finds the WPinternals executable (LES never bundles it), or a copy the user chose. A file only counts
/// as WPinternals when its version info says ProductName "WPinternals". LES uses it to launch WPinternals'
/// own relock; LES never reproduces WPinternals' bootloader write path (see <c>docs/features/LUMIA_RELOCK.md</c>).
/// </summary>
public static class WpinternalsLocator
{
    /// <summary>The process name (no .exe) WPinternals runs as — also a <see cref="RecoveryPlanner.BlockingProcesses"/> key.</summary>
    public const string ProcessName = "WPinternals";

    /// <summary>The likely places WPinternals lives. It is usually a portable exe, so the Desktop and Downloads count.</summary>
    public static IEnumerable<string> DefaultCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } up
                ? Path.Combine(up, "Downloads") : "",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } la
                ? Path.Combine(la, "WPinternals") : ""
        };
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            foreach (var name in new[] { "WPinternals.exe", "WPInternals.exe" })
            {
                var p = Path.Combine(root, name);
                if (seen.Add(p)) yield return p;
            }
        }
    }

    /// <summary>Locates WPinternals. A user override wins when set; otherwise the default locations are tried.</summary>
    public static WpinternalsInstall Locate(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            var o = Inspect(overridePath);
            o.FromOverride = true;
            return o;
        }

        foreach (var candidate in DefaultCandidates())
            if (File.Exists(candidate)) return Inspect(candidate);

        return new WpinternalsInstall
        {
            Found = false,
            Error = "WPinternals.exe wasn't found. Put it on the Desktop or in Downloads, or choose it yourself."
        };
    }

    /// <summary>Checks one path: it must exist and identify itself as WPinternals.</summary>
    public static WpinternalsInstall Inspect(string path)
    {
        var r = new WpinternalsInstall { Path = path };
        if (!File.Exists(path)) { r.Error = $"{path} does not exist."; return r; }
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            var product = v.ProductName?.Trim();
            if (!string.Equals(product, "WPinternals", StringComparison.OrdinalIgnoreCase))
            {
                r.Error = $"{Path.GetFileName(path)} is not WPinternals (its product name is \"{product}\").";
                return r;
            }
            r.Version = v.FileVersion ?? v.ProductVersion;
            r.Found = true;
        }
        catch (Exception ex) { r.Error = "Could not read WPinternals' version: " + ex.Message; }
        return r;
    }

    /// <summary>True when WPinternals appears among the running process names.</summary>
    public static bool IsRunning(IEnumerable<string> runningProcessNames) =>
        runningProcessNames.Any(n => string.Equals(n, ProcessName, StringComparison.OrdinalIgnoreCase));
}
