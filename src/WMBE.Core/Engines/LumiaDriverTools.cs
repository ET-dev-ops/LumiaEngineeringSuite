using System.Runtime.InteropServices;

namespace Wmbe.Core.Engines;

/// <summary>
/// Pure helpers for injecting the WOA driver packages into the Windows image on a Lumia.
///
/// <para>Any DISM servicing an ARM64 image from an x64 PC copies the image's own x86 servicing stack
/// (<c>W:\Windows\SysWOW64\dism</c>) and runs it; that stack loads the image's SOFTWARE hive with
/// RegLoadKey to read the Windows version. LES prefers the standalone DISM WOA Deployer ships in
/// <c>Core\Tools\&lt;arch&gt;\DISM</c> (it added every Lumia 950 driver package on this PC on 2026-11-28)
/// and falls back to the PC's DISM.</para>
///
/// <para>"DISM OS Provider: Failed trying to determine the OS Version. HRESULT=0x80070057" means that
/// hive load failed. On 2026-12-07 it failed with every DISM because LES had been started from an AI
/// coding tool's shell: the elevated process inherited that tool's sandbox job, and RegLoadKey into HKLM
/// fails there with ERROR_FILENAME_EXCED_RANGE ("The filename or extension is too long"). See
/// <see cref="ExplainDismFailure"/>.</para>
/// </summary>
public static class LumiaDriverTools
{
    /// <summary>DISM shipped with Windows; tried last.</summary>
    public const string SystemDism = "dism.exe";

    /// <summary>
    /// DISM executables to try, best first: WOA Deployer's bundled DISM next to the WOA files
    /// (<c>&lt;WOA root&gt;\Core\Tools\&lt;arch&gt;\DISM\dism.exe</c>, where the WOA root is the parent of the
    /// "Downloaded" folder, or the folder itself), then the PC's own <see cref="SystemDism"/>.
    /// On an x64 PC the x86 build comes first because that is the one WOA Deployer runs.
    /// </summary>
    public static List<string> DismCandidates(string? packageFolder, Architecture hostArchitecture, Func<string, bool> fileExists)
    {
        var result = new List<string>();
        var archs = hostArchitecture switch
        {
            Architecture.Arm64 => new[] { "arm64", "x86" },
            Architecture.X86 => new[] { "x86" },
            _ => new[] { "x86", "amd64" },
        };
        if (!string.IsNullOrWhiteSpace(packageFolder))
        {
            var folder = Path.TrimEndingDirectorySeparator(packageFolder.Trim());
            var roots = new List<string>();
            var parent = Path.GetDirectoryName(folder);
            if (!string.IsNullOrEmpty(parent)) roots.Add(parent);
            roots.Add(folder);
            foreach (var root in roots)
                foreach (var arch in archs)
                {
                    var exe = Path.Combine(root, "Core", "Tools", arch, "DISM", "dism.exe");
                    if (fileExists(exe) && !result.Contains(exe, StringComparer.OrdinalIgnoreCase)) result.Add(exe);
                }
        }
        result.Add(SystemDism);
        return result;
    }

    /// <summary>Arguments for one driver package: <c>/Image:W:\ [/LogPath:…] /Add-Driver /Driver:&lt;folder&gt; /Recurse</c>.</summary>
    public static string[] AddDriverArguments(char windowsLetter, string driverFolder, string? logPath)
    {
        var args = new List<string> { $@"/Image:{char.ToUpperInvariant(windowsLetter)}:\" };
        if (!string.IsNullOrEmpty(logPath)) args.Add($"/LogPath:{logPath}");
        args.Add("/Add-Driver");
        args.Add($"/Driver:{driverFolder}");
        args.Add("/Recurse");
        return args.ToArray();
    }

    /// <summary>
    /// The last <paramref name="max"/> error lines of a DISM log (lines whose level field is "Error"),
    /// with the timestamp and level stripped, for showing why DISM failed.
    /// </summary>
    public static List<string> DismLogErrors(string? logText, int max = 5)
    {
        var errors = new List<string>();
        if (string.IsNullOrEmpty(logText)) return errors;
        foreach (var raw in logText.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            // DISM log line: "2026-12-07 17:51:55, Error                 DISM   DISM OS Provider: ... HRESULT=0x80070057"
            int comma = line.IndexOf(", ", StringComparison.Ordinal);
            if (comma < 0 || comma > 25) continue;
            var rest = line[(comma + 2)..];
            if (!rest.StartsWith("Error", StringComparison.Ordinal)) continue;
            var message = rest[5..].Trim();
            if (message.StartsWith("DISM ", StringComparison.Ordinal)) message = message[5..].Trim();
            if (message.Length > 0 && (errors.Count == 0 || errors[^1] != message)) errors.Add(message);
        }
        return errors.Count <= max ? errors : errors.GetRange(errors.Count - max, max);
    }

    /// <summary>
    /// A plain-language next step for a known DISM failure, or null. The OS-version failure means DISM
    /// could not load the image's registry, which happens when LES runs inside another program's sandbox.
    /// </summary>
    public static string? ExplainDismFailure(IEnumerable<string> dismLogErrors)
    {
        foreach (var e in dismLogErrors)
            if (e.Contains("determine the OS Version", StringComparison.OrdinalIgnoreCase))
                return "DISM could not load the phone image's registry. This happens when LES is started from a terminal, "
                     + "script or AI tool whose sandbox blocks loading registry hives. Close every LES window, start LES from "
                     + "the Start menu or desktop shortcut with right-click → Run as administrator, then press Continue deployment.";
        return null;
    }

    /// <summary>
    /// INF files of a driver package that have no folder in the image's driver store
    /// (<c>Windows\System32\DriverStore\FileRepository\&lt;name&gt;.inf_&lt;arch&gt;_&lt;hash&gt;</c>).
    /// An empty result is the on-device proof that DISM really staged the package.
    /// </summary>
    public static List<string> MissingFromDriverStore(IEnumerable<string> infFileNames, IEnumerable<string> repositoryFolderNames)
    {
        var folders = repositoryFolderNames.Select(n => n.ToLowerInvariant()).ToList();
        var missing = new List<string>();
        foreach (var inf in infFileNames.Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var prefix = inf!.ToLowerInvariant() + "_";
            if (!folders.Any(f => f.StartsWith(prefix, StringComparison.Ordinal))) missing.Add(inf);
        }
        return missing;
    }

    /// <summary>The image's driver store folder on drive <paramref name="windowsLetter"/>.</summary>
    public static string DriverStorePath(char windowsLetter) =>
        $@"{char.ToUpperInvariant(windowsLetter)}:\Windows\System32\DriverStore\FileRepository";
}
