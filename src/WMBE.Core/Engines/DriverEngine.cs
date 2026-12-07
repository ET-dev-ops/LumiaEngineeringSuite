using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Module E — Windows Driver Analyzer. Enumerates drivers in an offline image or on the live
/// system, records architecture/provenance and maps each to a hardware category relevant to
/// the Lumia 950 XL bring-up. It does not modify original driver files; experimentation always
/// happens on copies made elsewhere. Static INF inspection never proves runtime compatibility —
/// results are reported as metadata only.
/// </summary>
public sealed class DriverEngine
{
    private readonly PowerShellRunner _ps;
    private readonly IActivityLog _log;

    public DriverEngine(PowerShellRunner ps, IActivityLog log)
    {
        _ps = ps;
        _log = log;
    }

    private sealed class DriverDto
    {
        public string? Driver { get; set; }
        public string? OriginalFileName { get; set; }
        public bool Inbox { get; set; }
        public string? ClassName { get; set; }
        public string? ClassGuid { get; set; }
        public string? ProviderName { get; set; }
        public string? Date { get; set; }
        public string? Version { get; set; }
        public bool BootCritical { get; set; }
        public int Architecture { get; set; }
    }

    /// <summary>
    /// Enumerates drivers. Online returns third-party drivers; offline (<paramref name="target"/>
    /// = Offline) with <c>-All</c> includes inbox drivers too.
    /// </summary>
    public async Task<List<DriverInfo>> GetDriversAsync(AnalysisTarget target, CancellationToken ct = default)
    {
        _log.Info("Drivers", $"Enumerating drivers for {target}…");
        var all = target.Online ? "" : " -All";
        var pipeline =
            $"Get-WindowsDriver {target.Scope}{all} | Select-Object " +
            "Driver,OriginalFileName,Inbox,ClassName,ClassGuid,ProviderName," +
            "@{n='Date';e={if($_.Date){$_.Date.ToString('o')}}}," +
            "@{n='Version';e={$_.Version.ToString()}}," +
            "BootCritical,@{n='Architecture';e={[int]$_.Architecture}}";

        var dtos = await _ps.QueryListAsync<DriverDto>(pipeline, depth: 3, timeout: TimeSpan.FromMinutes(5), ct: ct)
            .ConfigureAwait(false);

        var list = dtos.Select(d => new DriverInfo
        {
            PublishedName = d.Driver ?? "(unknown)",
            OriginalFileName = d.OriginalFileName,
            Provider = d.ProviderName,
            ClassName = d.ClassName,
            ClassGuid = d.ClassGuid,
            Version = d.Version,
            Date = DateTimeOffset.TryParse(d.Date, out var dt) ? dt : null,
            Architecture = ImageEngine.MapArch(d.Architecture),
            BootCritical = d.BootCritical,
            Source = d.Inbox ? DriverSource.IncludedInWindows : DriverSource.Unknown,
            HardwareCategory = MapCategory(d.ClassName),
            IsOffline = !target.Online,
            Signed = null, // Get-WindowsDriver does not expose signature state; not inferred.
        }).OrderBy(d => d.HardwareCategory).ThenBy(d => d.PublishedName).ToList();

        _log.Info("Drivers", $"{list.Count} driver package(s); ARM64={list.Count(d => d.Architecture == TargetArchitecture.Arm64)}, inbox={list.Count(d => d.Source == DriverSource.IncludedInWindows)}.");
        return list;
    }

    // ---------------- Offline servicing (Milestone 7) ----------------

    /// <summary>
    /// Integrates a driver (a single .inf, or a folder of drivers with <paramref name="recurse"/>)
    /// into a mounted offline image. Requires elevation. <paramref name="forceUnsigned"/> allows
    /// unsigned/test-signed packages — needed for many Lumia WOA drivers.
    /// </summary>
    public async Task AddDriverAsync(string mountDir, string driverPath, bool recurse = true, bool forceUnsigned = true, CancellationToken ct = default, string? scratchDir = null)
    {
        if (!Platform.IsElevated())
            throw new UnauthorizedAccessException("Administrator rights are required to integrate drivers.");
        if (!File.Exists(driverPath) && !Directory.Exists(driverPath))
            throw new FileNotFoundException("Driver path not found.", driverPath);

        _log.Info("Drivers", $"Integrating driver(s) from '{driverPath}' (recurse={recurse}, forceUnsigned={forceUnsigned})…");
        var cmd = Servicing.AddDriverCommand(mountDir, driverPath, recurse, forceUnsigned, scratchDir);
        var res = await _ps.RunRawAsync($"$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; {cmd}",
            timeout: TimeSpan.FromMinutes(20), ct: ct, tempDir: scratchDir).ConfigureAwait(false);
        if (!res.Success)
            throw new InvalidOperationException($"Driver integration failed: {PowerShellException.ExtractError(res.StandardError)}");
    }

    /// <summary>Maps a driver setup class to a Lumia hardware-bring-up category.</summary>
    public static string MapCategory(string? className)
    {
        if (string.IsNullOrEmpty(className)) return "Other";
        var c = className.ToLowerInvariant();
        return c switch
        {
            "display" => "Display",
            "monitor" => "Display",
            "camera" => "Camera",
            "image" => "Camera",
            "media" => "Audio",
            "audioendpoint" => "Audio",
            "audioprocessingobject" => "Audio",
            "sound, video and game controllers" => "Audio",
            "hidclass" => "Touchscreen/Input",
            "keyboard" => "Touchscreen/Input",
            "mouse" => "Touchscreen/Input",
            "net" => "Wi-Fi/Network",
            "netservice" => "Wi-Fi/Network",
            "nettrans" => "Wi-Fi/Network",
            "bluetooth" => "Bluetooth",
            "usb" => "USB",
            "usbdevice" => "USB",
            "battery" => "Battery/Power",
            "sensor" => "Sensors",
            "modem" => "Cellular",
            "wpd" => "Storage/Media",
            "diskdrive" => "Storage/Media",
            "volume" => "Storage/Media",
            "system" => "System/Platform",
            "processor" => "System/Platform",
            "computer" => "System/Platform",
            "securitydevices" => "Security/TPM",
            "firmware" => "Firmware",
            _ => "Other"
        };
    }
}
