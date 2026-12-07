using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Scans a folder of Windows driver packages (recursively) and builds an inventory from static
/// INF inspection: class, provider, version, target architecture(s), hardware IDs and associated
/// .sys files, plus duplicate detection. It is strictly read-only — original driver files are
/// never modified or copied. Static INF inspection never proves runtime compatibility; results
/// are metadata only and uncertainties are reported.
/// </summary>
public sealed class DriverRepositoryEngine
{
    private readonly IActivityLog _log;

    public DriverRepositoryEngine(IActivityLog log) => _log = log;

    /// <summary>Recursively scan <paramref name="rootPath"/> for .inf driver packages.</summary>
    public DriverScanResult Scan(string rootPath, CancellationToken ct = default)
    {
        var result = new DriverScanResult { RootPath = rootPath };

        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            result.Warnings.Add($"Folder not found: {rootPath}");
            return result;
        }

        _log.Info("DriverScan", $"Scanning driver folder: {rootPath}");

        string[] infFiles;
        try
        {
            infFiles = Directory.GetFiles(rootPath, "*.inf", SearchOption.AllDirectories);
        }
        catch (Exception ex)
        {
            result.Warnings.Add($"Enumeration failed: {ex.Message}");
            return result;
        }

        foreach (var inf in infFiles)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var text = ReadInfText(inf);
                var pkg = ParseInf(text);
                pkg.InfPath = inf;
                pkg.InfName = Path.GetFileName(inf);
                pkg.RelativeDir = RelativeDir(rootPath, inf);
                if (pkg.SysFiles.Count == 0)
                    pkg.SysFiles = SysInSameFolder(inf);
                result.Packages.Add(pkg);
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"Could not parse {Path.GetFileName(inf)}: {ex.Message}");
            }
        }

        // Loose .sys not next to any parsed .inf (e.g. a raw FFU driver dump).
        try
        {
            var allSys = Directory.GetFiles(rootPath, "*.sys", SearchOption.AllDirectories);
            var infDirs = result.Packages.Select(p => Path.GetDirectoryName(p.InfPath))
                                         .Where(d => d is not null).Select(d => d!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            result.LooseSysCount = allSys.Count(s => !infDirs.Contains(Path.GetDirectoryName(s) ?? ""));
        }
        catch { /* best-effort */ }

        DetectDuplicates(result);

        if (result.PackageCount == 0 && result.LooseSysCount > 0)
            result.Warnings.Add($"No .inf packages found, but {result.LooseSysCount} raw .sys binaries are present — this looks like an extracted/FFU driver dump (reference material), not installable packages.");

        _log.Info("DriverScan", $"{result.PackageCount} package(s); ARM64={result.Arm64Count}; duplicates={result.Duplicates.Count}; loose .sys={result.LooseSysCount}.");
        return result;
    }

    private static string RelativeDir(string root, string infPath)
    {
        var dir = Path.GetDirectoryName(infPath) ?? "";
        var rel = Path.GetRelativePath(root, dir);
        return rel == "." ? "(root)" : rel;
    }

    private static List<string> SysInSameFolder(string infPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(infPath);
            if (dir is null) return new();
            return Directory.GetFiles(dir, "*.sys", SearchOption.TopDirectoryOnly)
                            .Select(Path.GetFileName).Where(n => n is not null).Select(n => n!).ToList();
        }
        catch { return new(); }
    }

    /// <summary>Reads an INF honouring its BOM (these are frequently UTF-16 LE).</summary>
    public static string ReadInfText(string path)
    {
        using var reader = new StreamReader(path, Encoding.Default, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    // ----------------------------------------------------------------------------------
    // Pure INF parsing (no I/O) — unit-testable.
    // ----------------------------------------------------------------------------------

    /// <summary>Parses INF text into a <see cref="DriverPackage"/> (metadata only).</summary>
    public static DriverPackage ParseInf(string text)
    {
        var sections = ParseSections(text);
        var strings = ToMap(sections, "Strings");

        var pkg = new DriverPackage();

        var version = SectionMap(sections, "Version");
        pkg.Class = Resolve(Get(version, "Class"), strings);
        pkg.ClassGuid = Get(version, "ClassGuid");
        pkg.Provider = Resolve(Get(version, "Provider"), strings);
        pkg.IsExtension = string.Equals(pkg.Class, "Extension", StringComparison.OrdinalIgnoreCase);

        var (date, ver) = ParseDriverVer(Get(version, "DriverVer"));
        pkg.Date = date;
        pkg.Version = ver;

        pkg.Architectures = DetectArchitectures(sections, version);
        pkg.HardwareIds = ExtractHardwareIds(sections);

        // .sys referenced anywhere in the INF (nice-to-have; folder scan fills in otherwise).
        foreach (Match m in Regex.Matches(text, @"[\w.\-]+\.sys\b", RegexOptions.IgnoreCase))
            if (!pkg.SysFiles.Contains(m.Value, StringComparer.OrdinalIgnoreCase))
                pkg.SysFiles.Add(m.Value);

        return pkg;
    }

    private static List<TargetArchitecture> DetectArchitectures(
        Dictionary<string, List<string>> sections, List<string> versionSection)
    {
        var set = new HashSet<TargetArchitecture>();

        void Add(string token)
        {
            var t = token.ToLowerInvariant();
            if (t.Contains("ntarm64") || t.Contains("arm64")) set.Add(TargetArchitecture.Arm64);
            else if (t.Contains("ntarm") || t == "arm") set.Add(TargetArchitecture.Arm);
            else if (t.Contains("ntamd64") || t.Contains("amd64") || t.Contains("x64")) set.Add(TargetArchitecture.X64);
            else if (t.Contains("ntx86") || t == "x86") set.Add(TargetArchitecture.X86);
        }

        // Decorated section names (e.g. [Models.NTarm64], [Foo_Install.NTarm64.Services]).
        foreach (var name in sections.Keys)
            foreach (var part in name.Split('.'))
                if (part.StartsWith("NT", StringComparison.OrdinalIgnoreCase)) Add(part);

        // CatalogFile.NTxxx keys in [Version].
        foreach (var line in versionSection)
        {
            var key = KeyOf(line);
            if (key is not null && key.StartsWith("CatalogFile.", StringComparison.OrdinalIgnoreCase))
                Add(key.Substring("CatalogFile.".Length));
        }

        // [Manufacturer]: %mfg% = ModelsSection, TOSR1, TOSR2...
        foreach (var line in SectionMap(sections, "Manufacturer"))
        {
            var val = ValueOf(line);
            if (val is null) continue;
            var parts = val.Split(',');
            for (int i = 1; i < parts.Length; i++) Add(parts[i].Trim());
        }

        return set.OrderBy(a => a).ToList();
    }

    private static List<string> ExtractHardwareIds(Dictionary<string, List<string>> sections)
    {
        var ids = new List<string>();

        // Base models sections referenced by [Manufacturer], plus arch-decorated variants.
        var modelBases = new List<string>();
        foreach (var line in SectionMap(sections, "Manufacturer"))
        {
            var val = ValueOf(line);
            if (val is null) continue;
            var parts = val.Split(',');
            if (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0]))
                modelBases.Add(parts[0].Trim());
        }
        if (modelBases.Count == 0) return ids;

        foreach (var sectionName in sections.Keys)
        {
            var baseName = sectionName.Split('.')[0];
            if (!modelBases.Any(b => string.Equals(b, baseName, StringComparison.OrdinalIgnoreCase))) continue;

            foreach (var line in sections[sectionName])
            {
                var val = ValueOf(line);
                if (val is null) continue;
                var parts = val.Split(',');
                for (int i = 1; i < parts.Length; i++) // skip install-section name
                {
                    var hw = parts[i].Trim();
                    if (hw.Length > 0 && !ids.Contains(hw, StringComparer.OrdinalIgnoreCase)) ids.Add(hw);
                }
            }
        }
        return ids;
    }

    private static (DateTimeOffset?, string?) ParseDriverVer(string? driverVer)
    {
        if (string.IsNullOrWhiteSpace(driverVer)) return (null, null);
        var parts = driverVer.Split(',', 2);
        DateTimeOffset? date = null;
        if (DateTime.TryParse(parts[0].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d))
            date = d;
        var ver = parts.Length > 1 ? parts[1].Trim() : null;
        return (date, string.IsNullOrWhiteSpace(ver) ? null : ver);
    }

    // ---- INF primitives ----

    private static Dictionary<string, List<string>> ParseSections(string text)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        List<string>? current = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = StripComment(raw).Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("[") && line.EndsWith("]"))
            {
                var name = line.Substring(1, line.Length - 2).Trim();
                if (!map.TryGetValue(name, out current)) { current = new List<string>(); map[name] = current; }
            }
            else current?.Add(line);
        }
        return map;
    }

    private static string StripComment(string line)
    {
        int idx = line.IndexOf(';');
        return idx >= 0 ? line.Substring(0, idx) : line;
    }

    private static List<string> SectionMap(Dictionary<string, List<string>> sections, string name)
        => sections.TryGetValue(name, out var l) ? l : new List<string>();

    private static Dictionary<string, string> ToMap(Dictionary<string, List<string>> sections, string name)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in SectionMap(sections, name))
        {
            var k = KeyOf(line); var v = ValueOf(line);
            if (k is not null && v is not null) d[k] = Unquote(v);
        }
        return d;
    }

    private static string? Get(List<string> section, string key)
    {
        foreach (var line in section)
            if (string.Equals(KeyOf(line), key, StringComparison.OrdinalIgnoreCase))
                return Unquote(ValueOf(line) ?? "");
        return null;
    }

    private static string? KeyOf(string line)
    {
        int eq = line.IndexOf('=');
        return eq <= 0 ? null : line.Substring(0, eq).Trim();
    }

    private static string? ValueOf(string line)
    {
        int eq = line.IndexOf('=');
        return eq < 0 ? null : line.Substring(eq + 1).Trim();
    }

    private static string Unquote(string s)
        => s.Length >= 2 && s.StartsWith("\"") && s.EndsWith("\"") ? s.Substring(1, s.Length - 2) : s;

    private static string? Resolve(string? token, Dictionary<string, string> strings)
    {
        if (string.IsNullOrEmpty(token)) return token;
        if (token.StartsWith("%") && token.EndsWith("%") && token.Length > 2)
        {
            var key = token.Substring(1, token.Length - 2);
            if (strings.TryGetValue(key, out var v)) return v;
        }
        return token;
    }

    private static void DetectDuplicates(DriverScanResult result)
    {
        // Same .inf filename appearing in more than one location.
        foreach (var grp in result.Packages.GroupBy(p => p.InfName, StringComparer.OrdinalIgnoreCase)
                                            .Where(g => g.Count() > 1))
        {
            result.Duplicates.Add(new DriverDuplicate
            {
                Key = grp.Key,
                Packages = grp.Select(p => p.RelativeDir + "\\" + p.InfName).ToList()
            });
            foreach (var p in grp) p.IsDuplicate = true;
        }
    }
}
