using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Module A — Windows Image Manager. A reliable abstraction around DISM (the inbox
/// <c>Dism</c> PowerShell module) and ISO mounting. Import/inspect operations are read-only
/// and never modify the original source. Mount/commit operations require elevation and are
/// guarded accordingly.
/// </summary>
public sealed class ImageEngine
{
    private readonly PowerShellRunner _ps;
    private readonly IActivityLog _log;

    public ImageEngine(PowerShellRunner ps, IActivityLog log)
    {
        _ps = ps;
        _log = log;
    }

    private sealed class EditionDto
    {
        public int ImageIndex { get; set; }
        public string? ImageName { get; set; }
        public string? ImageDescription { get; set; }
        public long ImageSize { get; set; }
        public int Architecture { get; set; }
        public string? Version { get; set; }
        public string? Build { get; set; }
        public string? SPBuild { get; set; }
        public string? EditionId { get; set; }
        public string? InstallationType { get; set; }
        public string? DefaultLanguage { get; set; }
        public string? CreatedTime { get; set; }
        public string? ModifiedTime { get; set; }
    }

    private sealed class IsoMountDto
    {
        public string? DriveLetter { get; set; }
    }

    /// <summary>
    /// Imports a source image. For an ISO it mounts (read-only), locates install.wim/esd,
    /// enumerates editions, then dismounts. The original file is never written to.
    /// </summary>
    public async Task<WindowsImageInfo> ImportAsync(string sourcePath, CancellationToken ct = default)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Image source not found.", sourcePath);

        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        var info = new WindowsImageInfo
        {
            SourcePath = sourcePath,
            SourceSizeBytes = new FileInfo(sourcePath).Length,
            Kind = ext switch
            {
                ".iso" => ImageSourceKind.Iso,
                ".wim" => ImageSourceKind.Wim,
                ".esd" => ImageSourceKind.Esd,
                ".vhd" or ".vhdx" => ImageSourceKind.Vhd,
                _ => ImageSourceKind.Unknown
            }
        };

        _log.Info("Image", $"Importing {info.Kind} source: {sourcePath}");

        if (info.Kind == ImageSourceKind.Iso)
        {
            var letter = await MountIsoAsync(sourcePath, ct).ConfigureAwait(false);
            try
            {
                var wim = Path.Combine($"{letter}:\\", "sources", "install.wim");
                var esd = Path.Combine($"{letter}:\\", "sources", "install.esd");
                if (File.Exists(wim)) { info.InstallImagePath = wim; info.InstallImageKind = ImageSourceKind.Wim; }
                else if (File.Exists(esd)) { info.InstallImagePath = esd; info.InstallImageKind = ImageSourceKind.Esd; }
                else
                {
                    info.Notes = $"No sources\\install.wim or install.esd found on mounted ISO ({letter}:).";
                    _log.Warn("Image", info.Notes);
                    return info;
                }

                _log.Info("Image", $"Located install image: {info.InstallImagePath}");
                // Copy editions into memory while the ISO is mounted, then dismount.
                info.Editions = await GetEditionsAsync(info.InstallImagePath!, ct).ConfigureAwait(false);
            }
            finally
            {
                await DismountIsoAsync(sourcePath, ct).ConfigureAwait(false);
            }
        }
        else if (info.Kind is ImageSourceKind.Wim or ImageSourceKind.Esd)
        {
            info.InstallImagePath = sourcePath;
            info.InstallImageKind = info.Kind;
            info.Editions = await GetEditionsAsync(sourcePath, ct).ConfigureAwait(false);
        }
        else
        {
            info.Notes = $"Unsupported source type '{ext}'. Supported: .iso, .wim, .esd.";
            _log.Warn("Image", info.Notes);
        }

        _log.Info("Image", $"Import complete: {info.Editions.Count} edition(s); ARM64 present: {info.HasArm64Edition}.");
        return info;
    }

    /// <summary>Enumerates every edition/index inside a WIM/ESD with full detail (read-only).</summary>
    public async Task<List<WimEditionInfo>> GetEditionsAsync(string imagePath, CancellationToken ct = default)
    {
        // Enumerate indexes, then fetch detail for each so architecture/size/build are populated.
        var summary = await _ps.QueryListAsync<EditionDto>(
            $"Get-WindowsImage -ImagePath {Q(imagePath)} | Select-Object ImageIndex,ImageName",
            depth: 3, timeout: TimeSpan.FromMinutes(3), ct: ct).ConfigureAwait(false);

        var editions = new List<WimEditionInfo>();
        foreach (var s in summary.OrderBy(x => x.ImageIndex))
        {
            ct.ThrowIfCancellationRequested();
            var detail = await GetEditionDetailAsync(imagePath, s.ImageIndex, ct).ConfigureAwait(false);
            if (detail is not null) editions.Add(detail);
        }
        return editions;
    }

    /// <summary>Fetches full metadata for a single edition index.</summary>
    public async Task<WimEditionInfo?> GetEditionDetailAsync(string imagePath, int index, CancellationToken ct = default)
    {
        var pipeline =
            $"Get-WindowsImage -ImagePath {Q(imagePath)} -Index {index} | Select-Object " +
            "ImageIndex,ImageName,ImageDescription," +
            "@{n='ImageSize';e={[int64]$_.ImageSize}}," +
            "@{n='Architecture';e={[int]$_.Architecture}}," +
            "Version," +
            "@{n='Build';e={if($null -ne $_.Build){[string]$_.Build}}}," +
            "@{n='SPBuild';e={if($null -ne $_.SPBuild){[string]$_.SPBuild}}}," +
            "EditionId,InstallationType,DefaultLanguage," +
            "@{n='CreatedTime';e={if($_.CreatedTime){$_.CreatedTime.ToString('o')}}}," +
            "@{n='ModifiedTime';e={if($_.ModifiedTime){$_.ModifiedTime.ToString('o')}}}";

        var list = await _ps.QueryListAsync<EditionDto>(pipeline, depth: 4, timeout: TimeSpan.FromMinutes(3), ct: ct)
            .ConfigureAwait(false);
        var d = list.FirstOrDefault();
        if (d is null) return null;

        return new WimEditionInfo
        {
            Index = d.ImageIndex,
            Name = d.ImageName ?? $"Index {d.ImageIndex}",
            Edition = d.EditionId,
            Description = d.ImageDescription,
            Architecture = MapArch(d.Architecture),
            ArchitectureRaw = d.Architecture.ToString(),
            Version = string.IsNullOrEmpty(d.Build) ? d.Version : $"{d.Version}.{d.Build}",
            Build = d.Build,
            InstallationType = d.InstallationType,
            SizeBytes = d.ImageSize,
            DefaultLanguage = d.DefaultLanguage,
            CreatedTime = ParseDate(d.CreatedTime),
            ModifiedTime = ParseDate(d.ModifiedTime),
        };
    }

    /// <summary>
    /// Mounts a WIM index to a directory. Requires administrator rights. The mount directory
    /// is created if missing. Pass <paramref name="readOnly"/> true for inspection mounts.
    /// </summary>
    public async Task<MountedImage> MountImageAsync(string imagePath, int index, string mountDir, bool readOnly, CancellationToken ct = default, string? scratchDir = null)
    {
        Directory.CreateDirectory(mountDir);
        _log.Info("Image", $"Mounting '{imagePath}' index {index} → {mountDir} (readonly={readOnly})");
        var ro = readOnly ? " -ReadOnly" : "";
        var res = await _ps.RunRawAsync(
            $"$ErrorActionPreference='Stop'; Mount-WindowsImage -ImagePath {Q(imagePath)} -Index {index} -Path {Q(mountDir)}{ro}{Servicing.Scratch(scratchDir)}",
            timeout: TimeSpan.FromMinutes(20), ct: ct, tempDir: scratchDir).ConfigureAwait(false);
        if (!res.Success)
            throw new InvalidOperationException($"Mount failed: {FirstErr(res)}");

        return new MountedImage { ImagePath = imagePath, Index = index, MountPath = mountDir, ReadOnly = readOnly };
    }

    /// <summary>Dismounts a mounted WIM. Commit only when explicitly requested.</summary>
    public async Task DismountImageAsync(string mountDir, bool commit, CancellationToken ct = default, string? scratchDir = null)
    {
        var action = commit ? "-Save" : "-Discard";
        _log.Info("Image", $"Dismounting {mountDir} ({(commit ? "SAVE" : "DISCARD")})");
        var res = await _ps.RunRawAsync(
            $"$ErrorActionPreference='Stop'; Dismount-WindowsImage -Path {Q(mountDir)} {action}{Servicing.Scratch(scratchDir)}",
            timeout: TimeSpan.FromMinutes(30), ct: ct, tempDir: scratchDir).ConfigureAwait(false);
        if (!res.Success)
            throw new InvalidOperationException($"Dismount failed: {FirstErr(res)}");
    }

    /// <summary>
    /// Exports a single edition index from a serviced WIM into a fresh, optimized destination WIM
    /// (Export-WindowsImage). Used as the final build output. Does not modify the source.
    /// </summary>
    public async Task ExportImageAsync(string sourceImagePath, int sourceIndex, string destinationImagePath, CompressionType compression = CompressionType.Max, CancellationToken ct = default, string? scratchDir = null)
    {
        var dir = Path.GetDirectoryName(destinationImagePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _log.Info("Image", $"Exporting index {sourceIndex} → {destinationImagePath} ({compression})");
        var res = await _ps.RunRawAsync(
            $"$ErrorActionPreference='Stop'; {Servicing.ExportImageCommand(sourceImagePath, sourceIndex, destinationImagePath, compression, scratchDir)}",
            timeout: TimeSpan.FromHours(1), ct: ct, tempDir: scratchDir).ConfigureAwait(false);
        if (!res.Success)
            throw new InvalidOperationException($"Export failed: {FirstErr(res)}");
    }

    /// <summary>Lists any WIM images currently mounted on the system (for cleanup/recovery).</summary>
    public Task<List<MountedImage>> GetMountedImagesAsync(CancellationToken ct = default)
        => _ps.QueryListAsync<MountedImage>(
            "Get-WindowsImage -Mounted | Select-Object @{n='ImagePath';e={$_.ImagePath}},@{n='Index';e={[int]$_.ImageIndex}},@{n='MountPath';e={$_.Path}}",
            depth: 3, ct: ct);

    private async Task<string> MountIsoAsync(string isoPath, CancellationToken ct)
    {
        _log.Info("Image", $"Mounting ISO (read-only): {isoPath}");
        var script =
            $"$ErrorActionPreference='Stop'; $img = Mount-DiskImage -ImagePath {Q(isoPath)} -PassThru; " +
            "Start-Sleep -Milliseconds 400; $vol = $img | Get-Volume; " +
            "[pscustomobject]@{ DriveLetter = $vol.DriveLetter }";
        var list = await _ps.QueryListAsync<IsoMountDto>(script, depth: 2, timeout: TimeSpan.FromMinutes(2), ct: ct)
            .ConfigureAwait(false);
        var letter = list.FirstOrDefault()?.DriveLetter;
        if (string.IsNullOrWhiteSpace(letter))
            throw new InvalidOperationException("ISO mounted but no drive letter was assigned.");
        _log.Info("Image", $"ISO mounted at {letter}:");
        return letter!;
    }

    private async Task DismountIsoAsync(string isoPath, CancellationToken ct)
    {
        try
        {
            await _ps.RunRawAsync($"Dismount-DiskImage -ImagePath {Q(isoPath)} | Out-Null",
                timeout: TimeSpan.FromMinutes(2), ct: ct).ConfigureAwait(false);
            _log.Info("Image", "ISO dismounted.");
        }
        catch (Exception ex)
        {
            _log.Warn("Image", $"ISO dismount warning: {ex.Message}");
        }
    }

    public static TargetArchitecture MapArch(int code) => code switch
    {
        0 => TargetArchitecture.X86,
        5 => TargetArchitecture.Arm,
        9 => TargetArchitecture.X64,
        12 => TargetArchitecture.Arm64,
        _ => TargetArchitecture.Unknown
    };

    private static DateTimeOffset? ParseDate(string? s) =>
        DateTimeOffset.TryParse(s, out var d) ? d : null;

    internal static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    private static string FirstErr(ProcessResult r)
    {
        var line = r.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(line) ? $"exit {r.ExitCode}" : line;
    }
}
