using System.Text.Json.Serialization;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Programmatically reproduces the environment inspection (Milestone 1) so the running
/// application always reflects the live host. Returns a populated <see cref="EnvironmentInfo"/>.
/// </summary>
public sealed class EnvironmentProbe
{
    private readonly PowerShellRunner _ps;
    private readonly IActivityLog _log;

    public EnvironmentProbe(PowerShellRunner ps, IActivityLog log)
    {
        _ps = ps;
        _log = log;
    }

    private sealed class ToolDto
    {
        public bool Found { get; set; }
        public string? Path { get; set; }
    }

    private sealed class ProbeDto
    {
        public string? OsCaption { get; set; }
        public string? OsVersion { get; set; }
        public string? OsArch { get; set; }
        public string? ProcArch { get; set; }
        public string? CpuName { get; set; }
        public int Cores { get; set; }
        public int Logical { get; set; }
        public double RamGb { get; set; }
        public string? PsVersion { get; set; }
        public string? DismVersion { get; set; }
        public ToolDto? Dism { get; set; }
        public ToolDto? Dotnet { get; set; }
        public ToolDto? Git { get; set; }
        public ToolDto? Python { get; set; }
        public ToolDto? Node { get; set; }
        public ToolDto? GetWindowsImage { get; set; }
        public bool Adk { get; set; }
        public bool Wdk { get; set; }
        public bool Arm64KmLibs { get; set; }
        public bool Oscdimg { get; set; }
        [JsonPropertyName("Sdk26100")] public bool Sdk26100 { get; set; }
    }

    public async Task<EnvironmentInfo> CaptureAsync(CancellationToken ct = default)
    {
        _log.Info("Environment", "Capturing live environment snapshot…");

        const string script = """
            $os  = Get-CimInstance Win32_OperatingSystem
            $cs  = Get-CimInstance Win32_ComputerSystem
            $cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
            function Tool($n){ $c = Get-Command $n -ErrorAction SilentlyContinue; if($c){ [pscustomobject]@{Found=$true; Path=$c.Source} } else { [pscustomobject]@{Found=$false; Path=$null} } }
            $dism = Get-Command dism.exe -ErrorAction SilentlyContinue
            $dismVer = if ($dism) { (Get-Item $dism.Source).VersionInfo.ProductVersion } else { $null }
            $kits = 'C:\Program Files (x86)\Windows Kits\10'
            $adk  = Test-Path 'C:\Program Files (x86)\Windows Kits\10\Assessment and Deployment Kit'
            $wdk  = $false; $arm = $false
            if (Test-Path "$kits\Lib") {
                Get-ChildItem "$kits\Lib" -Directory -ErrorAction SilentlyContinue | ForEach-Object {
                    if (Test-Path (Join-Path $_.FullName 'km')) { $script:wdk = $true }
                    if (Test-Path (Join-Path $_.FullName 'km\arm64')) { $script:arm = $true }
                }
            }
            $osc = $null
            $dt = 'C:\Program Files (x86)\Windows Kits\10\Assessment and Deployment Kit\Deployment Tools'
            if (Test-Path $dt) { $osc = Get-ChildItem $dt -Recurse -Filter oscdimg.exe -ErrorAction SilentlyContinue | Select-Object -First 1 }
            $sdk = Test-Path "$kits\Include\10.0.26100.0"
            [pscustomobject]@{
                OsCaption = $os.Caption; OsVersion = $os.Version; OsArch = $os.OSArchitecture
                ProcArch = $env:PROCESSOR_ARCHITECTURE
                CpuName = $cpu.Name; Cores = [int]$cpu.NumberOfCores; Logical = [int]$cpu.NumberOfLogicalProcessors
                RamGb = [math]::Round($cs.TotalPhysicalMemory/1GB,2)
                PsVersion = $PSVersionTable.PSVersion.ToString()
                DismVersion = $dismVer
                Dism = (Tool 'dism.exe'); Dotnet = (Tool 'dotnet'); Git = (Tool 'git'); Python = (Tool 'python'); Node = (Tool 'node')
                GetWindowsImage = (Tool 'Get-WindowsImage')
                Adk = $adk; Wdk = $wdk; Arm64KmLibs = $arm; Oscdimg = [bool]$osc; Sdk26100 = $sdk
            }
            """;

        var info = new EnvironmentInfo();

        try
        {
            var list = await _ps.QueryListAsync<ProbeDto>(script, depth: 5, ct: ct).ConfigureAwait(false);
            var d = list.FirstOrDefault();
            if (d is not null)
            {
                info.OsCaption = d.OsCaption ?? "";
                info.OsVersion = d.OsVersion ?? "";
                info.OsArchitecture = d.OsArch ?? "";
                info.ProcessArchitecture = d.ProcArch ?? "";
                info.CpuName = d.CpuName ?? "";
                info.PhysicalCores = d.Cores;
                info.LogicalCores = d.Logical;
                info.TotalRamGb = d.RamGb;
                info.PowerShellVersion = d.PsVersion ?? "";

                info.Tools.Add(Tool(".NET SDK", d.Dotnet, required: true));
                info.Tools.Add(Tool("DISM", d.Dism, required: true, version: d.DismVersion));
                info.Tools.Add(Tool("DISM PowerShell module", d.GetWindowsImage, required: true));
                info.Tools.Add(Tool("Git", d.Git, required: false));
                info.Tools.Add(Tool("Python", d.Python, required: false));
                info.Tools.Add(Tool("Node.js", d.Node, required: false));
                info.Tools.Add(Flag("Windows ADK", d.Adk, required: false));
                info.Tools.Add(Flag("Windows SDK 10.0.26100", d.Sdk26100, required: false));
                info.Tools.Add(Flag("Windows Driver Kit (WDK)", d.Wdk, required: false));
                info.Tools.Add(Flag("ARM64 kernel-mode libs", d.Arm64KmLibs, required: false));
                info.Tools.Add(Flag("oscdimg (bootable media)", d.Oscdimg, required: false,
                    missingNote: "Needed only for ISO media generation (later milestone)."));
            }
        }
        catch (Exception ex)
        {
            _log.Error("Environment", $"Probe failed: {ex.Message}");
        }

        // Disks via .NET — simplest and reliable.
        try
        {
            foreach (var drv in DriveInfo.GetDrives())
            {
                if (drv.DriveType != DriveType.Fixed || !drv.IsReady) continue;
                info.Disks.Add(new DiskInfo
                {
                    Drive = drv.Name.TrimEnd('\\'),
                    SizeGb = Math.Round(drv.TotalSize / 1024.0 / 1024.0 / 1024.0, 1),
                    FreeGb = Math.Round(drv.TotalFreeSpace / 1024.0 / 1024.0 / 1024.0, 1)
                });
            }
        }
        catch (Exception ex)
        {
            _log.Warn("Environment", $"Disk enumeration failed: {ex.Message}");
        }

        _log.Info("Environment", $"Snapshot captured: {info.OsCaption} ({info.OsArchitecture}), {info.TotalRamGb} GB RAM, {info.Disks.Count} fixed disk(s).");
        return info;
    }

    private static ToolStatus Tool(string name, ToolDto? dto, bool required, string? version = null) => new()
    {
        Name = name,
        Found = dto?.Found ?? false,
        Path = dto?.Path,
        Version = version,
        RequiredForCurrentRelease = required
    };

    private static ToolStatus Flag(string name, bool found, bool required, string? missingNote = null) => new()
    {
        Name = name,
        Found = found,
        RequiredForCurrentRelease = required,
        Notes = found ? null : missingNote
    };
}
