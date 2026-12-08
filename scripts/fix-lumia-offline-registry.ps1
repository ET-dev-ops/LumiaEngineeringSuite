<#
.SYNOPSIS
  Finds out whether stale registry transaction logs stop the phone's offline registry from loading,
  and if they do, moves them off the phone so DISM can service the image.

.DESCRIPTION
  On 2026-12-07, `reg load` of the Lumia's W:\Windows\System32\config\SOFTWARE failed with
  "The filename or extension is too long", which is why every DISM failed with
  "Failed trying to determine the OS Version. HRESULT=0x80070057". The image carries the hive's
  Kernel Transaction Manager logs (SOFTWARE{guid}.TM.blf, *.regtrans-ms), which the image's own
  WimBootCompress.ini lists as files that must not be captured.

  Steps (run elevated, phone in mass-storage mode, Windows partition mounted, LES idle):
    1. Load a COPY of SOFTWARE + .LOG1/.LOG2 (no transaction logs) from C:.
    2. Load a COPY of SOFTWARE with its transaction logs.
    3. Only if 1 works and 2 fails (or -Force): move every config\*.TM.blf and config\*.regtrans-ms
       from the phone into a backup folder (they are recreated by Windows when needed), then load
       the phone's SOFTWARE and SYSTEM hives and run DISM /Get-Drivers to prove DISM works.
  Hive files and their .LOG1/.LOG2 are never touched. Use -NoFix to only test.
#>
#Requires -RunAsAdministrator
param(
    [string]$Windows = 'W:',
    [string]$WoaRoot = 'C:\Users\USER\Desktop\Lumia\Lumia 950\WOA.Deployer',
    [string]$OutDir = (Join-Path $PSScriptRoot '..\artifacts\diag'),
    [switch]$NoFix,
    [switch]$Force
)

$ErrorActionPreference = 'Continue'
$Windows = $Windows.TrimEnd('\').TrimEnd(':') + ':'
New-Item -ItemType Directory -Force $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$report = Join-Path $OutDir "lumia-registry-fix-$stamp.txt"
$config = "$Windows\Windows\System32\config"
$work = Join-Path $env:TEMP "les-hivetest-$stamp"
$backup = Join-Path $env:LOCALAPPDATA "Windows11MobileBuildEngine\Backups\Lumia-offline-registry-$stamp"
$woaDism = Join-Path $WoaRoot 'Core\Tools\x86\DISM\dism.exe'

function Log([string]$text) { Add-Content -Path $report -Value $text -Encoding UTF8; Write-Host $text }
function Run([string]$title, [string]$exe, [string[]]$arguments) {
    Log ""
    Log "---- $title"
    Log "> $exe $($arguments -join ' ')"
    $out = & $exe @arguments 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    ($out | Where-Object { $_ -and $_ -ne 'System.Management.Automation.RemoteException' } | Select-Object -Last 25) | ForEach-Object { Log "  $_" }
    Log "  exit code: $code"
    return $code
}
function TryLoad([string]$title, [string]$hiveFile, [string]$query) {
    $code = Run "reg load: $title" "$env:windir\System32\reg.exe" @('load', 'HKLM\LES_HIVETEST', $hiveFile)
    if ($code -eq 0) {
        if ($query) { [void](Run "query: $title" "$env:windir\System32\reg.exe" @('query', "HKLM\LES_HIVETEST\$query")) }
        [gc]::Collect(); Start-Sleep -Seconds 1
        [void](Run "reg unload: $title" "$env:windir\System32\reg.exe" @('unload', 'HKLM\LES_HIVETEST'))
    }
    return ($code -eq 0)
}

Log "Lumia offline registry check $stamp"
Log ("Host: " + [Environment]::OSVersion.VersionString)
if (-not (Test-Path "$Windows\Windows\System32\ntoskrnl.exe")) { Log "No Windows image at $Windows - stopping."; exit 1 }

Log ""
Log "---- files in $config"
$all = Get-ChildItem $config -Force -File -ErrorAction SilentlyContinue
$all | ForEach-Object { Log ("  {0,-90} {1,12}" -f $_.Name, $_.Length) }
$tm = $all | Where-Object { $_.Name -like '*.TM.blf' -or $_.Name -like '*.regtrans-ms' }
Log "  transaction-log files: $($tm.Count)"

# ---- 1. copy without transaction logs
$plain = Join-Path $work 'plain'
New-Item -ItemType Directory -Force $plain | Out-Null
foreach ($n in 'SOFTWARE', 'SOFTWARE.LOG1', 'SOFTWARE.LOG2') {
    if (Test-Path "$config\$n") { Copy-Item "$config\$n" $plain -Force }
}
Get-ChildItem $plain -Force | ForEach-Object { $_.Attributes = 'Normal' }
$okPlain = TryLoad 'copy WITHOUT transaction logs' (Join-Path $plain 'SOFTWARE') 'Microsoft\Windows NT\CurrentVersion'

# ---- 2. copy with transaction logs
$withTm = Join-Path $work 'with-tm'
New-Item -ItemType Directory -Force $withTm | Out-Null
Get-ChildItem $config -Force -File -Filter 'SOFTWARE*' | ForEach-Object { Copy-Item $_.FullName $withTm -Force }
Get-ChildItem $withTm -Force | ForEach-Object { $_.Attributes = 'Normal' }
$okTm = TryLoad 'copy WITH transaction logs' (Join-Path $withTm 'SOFTWARE') $null

Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue

Log ""
$confirmed = $okPlain -and -not $okTm
Log "RESULT: without TM logs loads=$okPlain, with TM logs loads=$okTm -> transaction logs are the cause: $confirmed"

if ($NoFix) { Log "-NoFix given: nothing on the phone was changed."; Log "Report: $report"; exit 0 }
if (-not ($confirmed -or $Force)) { Log "Not confirmed: nothing on the phone was changed."; Log "Report: $report"; exit 2 }

# ---- 3. move the transaction logs off the phone (backed up)
Log ""
Log "---- moving $($tm.Count) transaction-log files to $backup"
New-Item -ItemType Directory -Force $backup | Out-Null
$moved = 0
foreach ($f in $tm) {
    try {
        Copy-Item $f.FullName $backup -Force -ErrorAction Stop
        $copy = Join-Path $backup $f.Name
        if ((Get-Item $copy -Force).Length -ne $f.Length) { throw "backup size mismatch" }
        Remove-Item $f.FullName -Force -ErrorAction Stop
        $moved++
        Log "  moved $($f.Name)"
    } catch { Log "  FAILED $($f.Name): $($_.Exception.Message)" }
}
Log "  moved $moved of $($tm.Count)"

$okSoftware = TryLoad 'phone SOFTWARE after fix' "$config\SOFTWARE" 'Microsoft\Windows NT\CurrentVersion'
$okSystem = TryLoad 'phone SYSTEM after fix' "$config\SYSTEM" 'Select'
if (Test-Path $woaDism) {
    [void](Run 'WOA DISM /Get-Drivers after fix' $woaDism @("/Image:$Windows\", "/LogPath:$OutDir\dism-afterfix-$stamp.log", '/Get-Drivers'))
}
Log ""
Log "AFTER FIX: SOFTWARE loads=$okSoftware, SYSTEM loads=$okSystem. Backup of the moved files: $backup"
Log "Report: $report"
