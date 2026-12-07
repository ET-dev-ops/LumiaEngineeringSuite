<#
.SYNOPSIS
  Finds out why DISM cannot service the Windows image on a Lumia in mass-storage mode
  ("DISM OS Provider: Failed trying to determine the OS Version. HRESULT=0x80070057").

.DESCRIPTION
  Run elevated, with the phone in mass-storage mode and its Windows partition mounted (default W:).
  Do not use LES or WOA Deployer while it runs. Every step is read-only except:
    * loading the phone's SOFTWARE registry hive and unloading it again (what DISM itself does), and
    * test B, which renames W:\Windows\SysWOW64\dism to dism.les-hidden for one read-only DISM
      command and then renames it back (always, in a finally block, and checked afterwards).
  No drivers are added and no partition is touched. The report goes to artifacts\diag\.
#>
#Requires -RunAsAdministrator
param(
    [string]$Windows = 'W:',
    [string]$WoaRoot = 'C:\Users\USER\Desktop\Lumia\Lumia 950\WOA.Deployer',
    [string]$OutDir = (Join-Path $PSScriptRoot '..\artifacts\diag')
)

$ErrorActionPreference = 'Continue'
$Windows = $Windows.TrimEnd('\').TrimEnd(':') + ':'
New-Item -ItemType Directory -Force $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$report = Join-Path $OutDir "lumia-dism-diag-$stamp.txt"

function Log([string]$text) { Add-Content -Path $report -Value $text -Encoding UTF8; Write-Host $text }
function Run([string]$title, [string]$exe, [string[]]$arguments) {
    Log ""
    Log "---- $title"
    Log "> $exe $($arguments -join ' ')"
    $out = & $exe @arguments 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    ($out | Select-Object -Last 25) | ForEach-Object { Log "  $_" }
    Log "  exit code: $code"
    return $code
}

$software = "$Windows\Windows\System32\config\SOFTWARE"
$wowDism = "$Windows\Windows\SysWOW64\dism"
$hiddenDism = "$Windows\Windows\SysWOW64\dism.les-hidden"
$woaDism = Join-Path $WoaRoot 'Core\Tools\x86\DISM\dism.exe'

Log "Lumia DISM diagnostic $stamp"
Log ("Host: " + [Environment]::OSVersion.VersionString + ", 64-bit OS: " + [Environment]::Is64BitOperatingSystem)
Log "Windows partition: $Windows   WOA DISM: $woaDism (exists: $(Test-Path $woaDism))"

if (-not (Test-Path "$Windows\Windows\System32\ntoskrnl.exe")) { Log "No Windows image at $Windows - stopping."; exit 1 }
if (Test-Path $hiddenDism) {
    Log "Found $hiddenDism from an earlier run; restoring it first."
    if (-not (Test-Path $wowDism)) { Rename-Item $hiddenDism 'dism' -ErrorAction Stop }
}

# ---- 1. The SOFTWARE hive file
Log ""
Log "---- 1. SOFTWARE hive file"
try {
    $i = Get-Item $software -Force -ErrorAction Stop
    Log ("  length {0}, attributes {1}, written {2:u}" -f $i.Length, $i.Attributes, $i.LastWriteTimeUtc)
} catch { Log "  Get-Item failed: $($_.Exception.Message)" }
Get-ChildItem "$Windows\Windows\System32\config" -Force -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like 'SOFTWARE*' -or $_.Name -like 'SYSTEM*' } |
    ForEach-Object { Log ("  {0,-20} {1,12} {2}" -f $_.Name, $_.Length, $_.Attributes) }
[void](Run 'icacls SOFTWARE' 'icacls.exe' @($software))
[void](Run 'reparse point on SOFTWARE (WOF shows tag 0x80000017)' 'fsutil.exe' @('reparsepoint', 'query', $software))
[void](Run 'compression state (config + ntoskrnl)' 'compact.exe' @('/q', "$Windows\Windows\System32\config\SOFTWARE", "$Windows\Windows\System32\config\SYSTEM", "$Windows\Windows\System32\ntoskrnl.exe"))

# ---- 2/3. Load the hive the way DISM's OS provider does (64-bit, then 32-bit like DISM's x86 stack)
foreach ($reg in @("$env:windir\System32\reg.exe", "$env:windir\SysWOW64\reg.exe")) {
    $bits = if ($reg -like '*SysWOW64*') { '32-bit' } else { '64-bit' }
    $code = Run "reg load SOFTWARE ($bits)" $reg @('load', 'HKLM\LES_DIAG_SW', $software)
    if ($code -eq 0) {
        [void](Run "CurrentVersion ($bits)" $reg @('query', 'HKLM\LES_DIAG_SW\Microsoft\Windows NT\CurrentVersion'))
        [gc]::Collect(); Start-Sleep -Seconds 1
        [void](Run "reg unload ($bits)" $reg @('unload', 'HKLM\LES_DIAG_SW'))
    }
}

# ---- 4. Control: WOA's DISM as LES runs it (the image's own x86 DISM gets used)
if (Test-Path $woaDism) {
    [void](Run 'A. WOA DISM /Get-Drivers (normal)' $woaDism @("/Image:$Windows\", "/LogPath:$OutDir\dismA-$stamp.log", '/Get-Drivers'))
}

# ---- 5. Workaround test: hide the image's x86 DISM so the servicing DISM uses its own stack
if ((Test-Path $woaDism) -and (Test-Path $wowDism)) {
    Log ""
    Log "---- B. hide $wowDism for one read-only command"
    try {
        Rename-Item $wowDism 'dism.les-hidden' -ErrorAction Stop
        Log "  renamed to dism.les-hidden"
        [void](Run 'B. WOA DISM /Get-Drivers (image DISM hidden)' $woaDism @("/Image:$Windows\", "/LogPath:$OutDir\dismB-$stamp.log", '/Get-Drivers'))
        [void](Run 'C. Windows DISM /Get-Drivers (image DISM hidden)' "$env:windir\System32\dism.exe" @("/Image:$Windows\", "/LogPath:$OutDir\dismC-$stamp.log", '/Get-Drivers'))
    } catch {
        Log "  rename failed: $($_.Exception.Message)"
    } finally {
        if ((Test-Path $hiddenDism) -and -not (Test-Path $wowDism)) { Rename-Item $hiddenDism 'dism' }
        Log ("  restored: " + (Test-Path $wowDism) + "  (leftover hidden folder: " + (Test-Path $hiddenDism) + ")")
        if (-not (Test-Path $wowDism)) { Log "  !!! RENAME $hiddenDism BACK TO dism BY HAND !!!" }
    }
}

# ---- Errors from the DISM logs
foreach ($l in Get-ChildItem $OutDir -Filter "dism?-$stamp.log" -ErrorAction SilentlyContinue) {
    Log ""
    Log "---- errors in $($l.Name)"
    Get-Content $l.FullName | Where-Object { $_ -match ', Error ' -or $_ -match 'Target image information' -or $_ -match 'Copying DISM' } |
        Select-Object -Last 12 | ForEach-Object { Log ("  " + $_.Substring(0, [Math]::Min(260, $_.Length))) }
}

Log ""
Log "Report: $report"
