using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Finds and cross-checks a folder of Lumia recovery files: one <c>.ffu</c>, one emergency programmer
/// (<c>MPRG8992_fh.ede</c>) and one emergency payload (<c>RM1104_fh.edp</c>). Every mismatch between the
/// FFU, the programmer, the payload and the chosen model is a problem that blocks the run — flashing the
/// wrong files bricks the phone, and v1 has no override. Files are only ever read.
/// </summary>
public static class RecoveryPackageValidator
{
    private static readonly Regex ProgrammerSocRx = new(@"MPRG(\d{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RmRx = new(@"(?<![A-Za-z])RM[-_ ]?(\d{3,4})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>"MPRG8992_fh.ede" → "MSM8992"; null when the name carries no SoC.</summary>
    public static string? ParseProgrammerSoc(string? fileName)
    {
        var m = ProgrammerSocRx.Match(fileName ?? "");
        return m.Success ? "MSM" + m.Groups[1].Value : null;
    }

    /// <summary>"RM1104_fh.edp" / "RM-1104…ffu" → "RM-1104"; null when absent.</summary>
    public static string? ParseRmCode(string? fileName)
    {
        var m = RmRx.Match(fileName ?? "");
        return m.Success ? "RM-" + m.Groups[1].Value : null;
    }

    /// <summary>
    /// Finds the files in <paramref name="folder"/> (top level only), reads the FFU platform ID, and
    /// cross-checks everything against <paramref name="model"/>. Hashing is separate (<see cref="HashAll"/>)
    /// because a 2.6 GB FFU takes a while.
    /// </summary>
    public static RecoveryPackage Inspect(string folder, LumiaModelDescriptor? model)
    {
        var pkg = new RecoveryPackage { Folder = folder ?? "" };
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            pkg.Problems.Add("The firmware folder does not exist.");
            return pkg;
        }

        pkg.Ffu = PickOne(folder, new[] { "*.ffu" }, "FFU (.ffu)", pkg.Problems);
        pkg.Programmer = PickOne(folder, new[] { "MPRG*_fh.ede", "*.ede" }, "emergency programmer (.ede)", pkg.Problems);
        pkg.Payload = PickOne(folder, new[] { "RM*_fh.edp", "*.edp" }, "emergency payload (.edp)", pkg.Problems);

        if (pkg.Ffu is not null)
        {
            try
            {
                var info = FfuReader.Read(pkg.Ffu.Path);
                if (!info.IsFfu) pkg.Problems.Add($"{pkg.Ffu.Name} is not a readable FFU: {info.Error ?? "unknown format"}.");
                else
                {
                    pkg.FfuPlatformId = info.PlatformIds.FirstOrDefault();
                    pkg.FfuSoc = FfuCompatibilityChecker.ExtractSocPlatform(info.PlatformIds);
                }
            }
            catch (Exception ex) { pkg.Problems.Add($"Could not read {pkg.Ffu.Name}: {ex.Message}"); }
            pkg.FfuRmCode = ParseRmCode(pkg.Ffu.Name);
        }
        if (pkg.Programmer is not null) pkg.ProgrammerSoc = ParseProgrammerSoc(pkg.Programmer.Name);
        if (pkg.Payload is not null) pkg.PayloadRmCode = ParseRmCode(pkg.Payload.Name);

        CrossCheck(pkg, model);
        return pkg;
    }

    /// <summary>
    /// Pure cross-checks (spec §3 card 3) on an inspected package. Adds a problem for every mismatch or
    /// unknown — an unknown cannot be proven safe, so it blocks too.
    /// </summary>
    public static void CrossCheck(RecoveryPackage pkg, LumiaModelDescriptor? model)
    {
        if (model is null)
        {
            pkg.Problems.Add("Choose the phone model (Lumia 950 or 950 XL) — an EDL phone cannot identify itself.");
            return;
        }
        pkg.Model = model.Id;
        string soc = model.SocPlatform;

        // SoC: FFU ↔ model, programmer ↔ model.
        if (pkg.Ffu is not null)
        {
            if (pkg.FfuSoc is null) pkg.Problems.Add("The FFU's platform ID names no SoC, so it cannot be matched to the model.");
            else if (!Same(pkg.FfuSoc, soc)) pkg.Problems.Add($"The FFU is for {pkg.FfuSoc}, but the {model.FriendlyName} is {soc}.");
            else pkg.Checks.Add($"FFU platform {pkg.FfuPlatformId} matches the {model.FriendlyName} ({soc}).");
        }
        if (pkg.Programmer is not null)
        {
            if (pkg.ProgrammerSoc is null) pkg.Problems.Add($"Cannot tell which SoC {pkg.Programmer.Name} is for (expected a name like MPRG{soc[3..]}_fh.ede).");
            else if (!Same(pkg.ProgrammerSoc, soc)) pkg.Problems.Add($"The programmer {pkg.Programmer.Name} is for {pkg.ProgrammerSoc}, but the {model.FriendlyName} is {soc}.");
            else pkg.Checks.Add($"Programmer {pkg.Programmer.Name} matches {soc}.");
        }

        // Product code: payload ↔ FFU, FFU ↔ model.
        if (pkg.Ffu is not null && pkg.FfuRmCode is null)
            pkg.Problems.Add($"Cannot find a product code (RM-xxxx) in the FFU's name {pkg.Ffu.Name}.");
        if (pkg.Payload is not null && pkg.PayloadRmCode is null)
            pkg.Problems.Add($"Cannot find a product code (RM-xxxx) in the payload's name {pkg.Payload.Name}.");

        if (pkg.FfuRmCode is not null && pkg.PayloadRmCode is not null)
        {
            if (!Same(pkg.FfuRmCode, pkg.PayloadRmCode))
                pkg.Problems.Add($"The payload is for {pkg.PayloadRmCode}, but the FFU is for {pkg.FfuRmCode}.");
            else pkg.Checks.Add($"Payload and FFU are both for {pkg.FfuRmCode}.");
        }
        if (pkg.FfuRmCode is not null)
        {
            if (!model.ProductCodes.Any(c => Same(c, pkg.FfuRmCode)))
                pkg.Problems.Add($"{pkg.FfuRmCode} is not a {model.FriendlyName} product code ({string.Join(", ", model.ProductCodes)}).");
            else pkg.Checks.Add($"{pkg.FfuRmCode} is a {model.FriendlyName}.");
        }
    }

    /// <summary>SHA-256 of every file in the package (fills <see cref="RecoveryFile.Sha256"/>).</summary>
    public static void HashAll(RecoveryPackage pkg, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        foreach (var f in pkg.Files)
        {
            progress?.Report($"Hashing {f.Name} ({f.SizeText})…");
            f.Sha256 = Sha256File(f.Path, ct);
        }
    }

    public static string Sha256File(string path, CancellationToken ct = default)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[4 << 20];
        int n;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(buf, 0, n);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// Picks exactly one file: the first pattern that matches anything wins, and it must match exactly
    /// one non-empty file. Zero or several is a problem.
    /// </summary>
    private static RecoveryFile? PickOne(string folder, string[] patterns, string what, List<string> problems)
    {
        foreach (var pattern in patterns)
        {
            var hits = Directory.GetFiles(folder, pattern, SearchOption.TopDirectoryOnly)
                .Where(p => string.Equals(Path.GetExtension(p), Path.GetExtension(pattern), StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (hits.Length == 0) continue;
            if (hits.Length > 1)
            {
                problems.Add($"Found {hits.Length} {what} files — keep exactly one in the folder ({string.Join(", ", hits.Select(Path.GetFileName))}).");
                return null;
            }
            var size = new FileInfo(hits[0]).Length;
            if (size <= 0)
            {
                problems.Add($"{Path.GetFileName(hits[0])} is empty (0 bytes).");
                return null;
            }
            return new RecoveryFile { Path = hits[0], Size = size };
        }
        problems.Add($"No {what} found in the folder.");
        return null;
    }

    private static bool Same(string? a, string? b) =>
        LumiaModelCatalog.Normalize(a) == LumiaModelCatalog.Normalize(b) && !string.IsNullOrEmpty(a);
}
