<#
.SYNOPSIS
    Installs the Lumia Engineering Suite (LES) from a published build.

.DESCRIPTION
    Copies the published application to an install location, creates Start Menu and Desktop
    shortcuts, and provisions the application-data and workspace directories.

    Install location:
      * Preferred: C:\Program Files\LumiaEngineeringSuite  (requires an elevated run)
      * Fallback : %LOCALAPPDATA%\Programs\LumiaEngineeringSuite  (per-user, no elevation)

    Application data (SQLite database, logs, config, workspace) stays under the original
    %LOCALAPPDATA%\Windows11MobileBuildEngine folder so an existing WMBE install's database,
    saved workspace location and build history are preserved across the LES rebrand.

    The script never touches the running Windows installation beyond its own folders, and it
    removes the legacy "Windows 11 Mobile Build Engine" shortcuts so there is only one entry.

.PARAMETER PublishDir
    Folder containing the published WMBE.exe (default: ..\artifacts\publish relative to this script).

.PARAMETER Force
    Overwrite an existing installation.
#>
[CmdletBinding()]
param(
    [string]$PublishDir,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$ProductName   = 'Lumia Engineering Suite'
$InstallFolder = 'LumiaEngineeringSuite'
$DataFolder    = 'Windows11MobileBuildEngine'   # unchanged — preserves existing app data.
$ExeName       = 'WMBE.exe'
$Version       = '0.6.0'
$LegacyName    = 'Windows 11 Mobile Build Engine'

if (-not $PublishDir) {
    $PublishDir = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\publish'
}
if (-not (Test-Path (Join-Path $PublishDir $ExeName))) {
    throw "Published build not found at '$PublishDir'. Run: dotnet publish src\WMBE.App\WMBE.App.csproj -c Release -o artifacts\publish"
}

function Test-Writable([string]$dir) {
    try {
        $parent = Split-Path -Parent $dir
        if (-not (Test-Path $parent)) { return $false }
        $probe = Join-Path $parent ('.les_write_test_' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType File -Path $probe -ErrorAction Stop | Out-Null
        Remove-Item $probe -Force
        return $true
    } catch { return $false }
}

# Choose install directory.
$programFiles = Join-Path $env:ProgramFiles $InstallFolder
$perUser      = Join-Path $env:LOCALAPPDATA ('Programs\' + $InstallFolder)

if (Test-Writable $programFiles) {
    $installDir = $programFiles
    $scope = 'machine (Program Files)'
} else {
    $installDir = $perUser
    $scope = 'current user (%LOCALAPPDATA%\Programs) - run elevated to install to Program Files'
}

Write-Host "Installing $ProductName $Version" -ForegroundColor Cyan
Write-Host "  Source : $PublishDir"
Write-Host "  Target : $installDir"
Write-Host "  Scope  : $scope"

if ((Test-Path $installDir) -and -not $Force) {
    Write-Host "  (existing installation found - files will be refreshed)" -ForegroundColor Yellow
}

# Copy application files.
New-Item -ItemType Directory -Path $installDir -Force | Out-Null
Copy-Item -Path (Join-Path $PublishDir '*') -Destination $installDir -Recurse -Force
$exePath = Join-Path $installDir $ExeName
Write-Host "  Copied application files." -ForegroundColor Green

# Application data + workspace (original folder, preserved across rebrand).
$dataDir      = Join-Path $env:LOCALAPPDATA $DataFolder
$workspaceDir = Join-Path $dataDir 'Workspace'
New-Item -ItemType Directory -Path (Join-Path $dataDir 'config') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $dataDir 'logs')   -Force | Out-Null
New-Item -ItemType Directory -Path $workspaceDir -Force | Out-Null
Write-Host "  Provisioned app-data: $dataDir"
Write-Host "  Provisioned workspace: $workspaceDir"

# Shortcuts.
function New-Shortcut([string]$linkPath, [string]$target, [string]$workdir, [string]$desc) {
    $shell = New-Object -ComObject WScript.Shell
    $sc = $shell.CreateShortcut($linkPath)
    $sc.TargetPath = $target
    $sc.WorkingDirectory = $workdir
    $sc.Description = $desc
    $sc.Save()
}

$desktop  = [Environment]::GetFolderPath('Desktop')
$programs = [Environment]::GetFolderPath('Programs')

# Remove legacy WMBE shortcuts so the rebrand leaves a single entry.
Remove-Item (Join-Path $desktop  "$LegacyName.lnk") -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $programs $LegacyName) -Recurse -Force -ErrorAction SilentlyContinue

$startDir = Join-Path $programs $ProductName
New-Item -ItemType Directory -Path $startDir -Force | Out-Null

New-Shortcut (Join-Path $desktop  "$ProductName.lnk") $exePath $installDir $ProductName
New-Shortcut (Join-Path $startDir "$ProductName.lnk") $exePath $installDir $ProductName
Write-Host "  Created Desktop and Start Menu shortcuts." -ForegroundColor Green

# Record install metadata for the uninstaller.
@{
    Product     = $ProductName
    Version     = $Version
    InstallDir  = $installDir
    DataDir     = $dataDir
    Workspace   = $workspaceDir
    InstalledAt = (Get-Date).ToString('o')
} | ConvertTo-Json | Set-Content -Path (Join-Path $dataDir 'install.json') -Encoding utf8

Write-Host ""
Write-Host "Installation complete." -ForegroundColor Cyan
Write-Host "  Launch: $exePath"
Write-Host "  Or use the '$ProductName' Desktop / Start Menu shortcut."
