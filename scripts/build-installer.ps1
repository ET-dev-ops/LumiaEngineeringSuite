<#
.SYNOPSIS
    Builds the Lumia Engineering Suite installer (a single Setup .exe).

.DESCRIPTION
    1. Publishes the app (Release) into artifacts\installer\app.
    2. Zips it into artifacts\installer\payload.zip.
    3. Builds installer\LesSetup as a single-file exe with that zip embedded.
    4. Writes artifacts\installer\LumiaEngineeringSuite-<version>-Setup.exe and a .sha256 next to it.

    The Setup exe is framework-dependent like LES: it needs the .NET 8 Desktop Runtime, and Windows
    offers Microsoft's download if it's missing. Setup installs per user, needs no administrator
    rights, and keeps app data on uninstall.
#>
[CmdletBinding()]
param([string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out  = Join-Path $root 'artifacts\installer'
$app  = Join-Path $out 'app'
$zip  = Join-Path $out 'payload.zip'
$exeOut = Join-Path $out 'setup'

[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version

Write-Host "Building the Lumia Engineering Suite $version installer" -ForegroundColor Cyan
foreach ($d in @($app, $exeOut)) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }
New-Item -ItemType Directory -Path $out -Force | Out-Null

dotnet publish (Join-Path $root 'src\WMBE.App\WMBE.App.csproj') -c $Configuration -o $app -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Publishing the app failed." }
if (-not (Test-Path (Join-Path $app 'WMBE.exe'))) { throw "WMBE.exe is missing from the publish output." }

if (Test-Path $zip) { Remove-Item $zip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($app, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host ("  Payload: {0:N1} MB" -f ((Get-Item $zip).Length / 1MB))

dotnet publish (Join-Path $root 'installer\LesSetup\LesSetup.csproj') -c $Configuration -o $exeOut -nologo -v q "-p:PayloadZip=$zip"
if ($LASTEXITCODE -ne 0) { throw "Building Setup failed." }

$final = Join-Path $out "LumiaEngineeringSuite-$version-Setup.exe"
Copy-Item (Join-Path $exeOut 'LesSetup.exe') $final -Force
$hash = (Get-FileHash $final -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $(Split-Path -Leaf $final)" | Set-Content -Path "$final.sha256" -Encoding ascii

Write-Host ("  Setup  : {0} ({1:N1} MB)" -f $final, ((Get-Item $final).Length / 1MB)) -ForegroundColor Green
Write-Host "  SHA-256: $hash"
