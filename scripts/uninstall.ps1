<#
.SYNOPSIS
    Uninstalls the Lumia Engineering Suite (LES).

.DESCRIPTION
    Removes the installed application files and shortcuts (including any left by the legacy
    "Windows 11 Mobile Build Engine" / WMBE install). Application data (the SQLite database,
    logs, config) and the image workspace are preserved by default; pass -RemoveData to delete them.

.PARAMETER RemoveData
    Also delete %LOCALAPPDATA%\Windows11MobileBuildEngine (database, logs, config, workspace).
#>
[CmdletBinding()]
param([switch]$RemoveData)

$ErrorActionPreference = 'Stop'
$ProductName   = 'Lumia Engineering Suite'
$InstallFolder = 'LumiaEngineeringSuite'
$DataFolder    = 'Windows11MobileBuildEngine'
$LegacyName    = 'Windows 11 Mobile Build Engine'
$LegacyFolder  = 'Windows11MobileBuildEngine'

$dataDir = Join-Path $env:LOCALAPPDATA $DataFolder
$installDir = $null
$meta = Join-Path $dataDir 'install.json'
if (Test-Path $meta) {
    try { $installDir = (Get-Content $meta -Raw | ConvertFrom-Json).InstallDir } catch {}
}

# Candidate install locations (current + legacy, machine + per-user).
$candidates = @(
    $installDir,
    (Join-Path $env:ProgramFiles $InstallFolder),
    (Join-Path $env:LOCALAPPDATA ('Programs\' + $InstallFolder)),
    (Join-Path $env:ProgramFiles $LegacyFolder),
    (Join-Path $env:LOCALAPPDATA ('Programs\' + $LegacyFolder))
) | Where-Object { $_ } | Select-Object -Unique

Write-Host "Uninstalling $ProductName" -ForegroundColor Cyan

$removedAny = $false
foreach ($dir in $candidates) {
    if (Test-Path $dir) {
        Remove-Item $dir -Recurse -Force
        Write-Host "  Removed application files: $dir" -ForegroundColor Green
        $removedAny = $true
    }
}
if (-not $removedAny) { Write-Host "  No installed application files found." -ForegroundColor Yellow }

$desktop  = [Environment]::GetFolderPath('Desktop')
$programs = [Environment]::GetFolderPath('Programs')
foreach ($name in @($ProductName, $LegacyName)) {
    Remove-Item (Join-Path $desktop "$name.lnk") -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $programs $name) -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "  Removed shortcuts." -ForegroundColor Green

if ($RemoveData) {
    if (Test-Path $dataDir) { Remove-Item $dataDir -Recurse -Force; Write-Host "  Removed app data + workspace: $dataDir" -ForegroundColor Green }
} else {
    Write-Host "  Preserved app data + workspace: $dataDir (use -RemoveData to delete)." -ForegroundColor Yellow
}

Write-Host "Uninstall complete." -ForegroundColor Cyan
