<#
.SYNOPSIS
    Makes a WOA-deployed Lumia bootable when WOA Deployer's "make Windows bootable" step failed.

.DESCRIPTION
    On this PC, WOA Deployer's `bcdboot <Windows>\Windows /f UEFI /s <SYSTEM>` exits with 193 and writes
    nothing, so the phone's SYSTEM partition (the Windows EFI System Partition) stays empty: no EFI folder,
    no boot manager and no BCD. WOA Deployer still reports success, but Windows cannot boot.

    This script fills SYSTEM the way bcdboot would. It tries the host's bcdboot first. If that fails or
    leaves files missing, it copies the boot manager out of the applied image, puts the removable-media
    loader at EFI\Boot\bootaa64.efi (the Lumia WOA UEFI boots through it), and writes the BCD with bcdedit.
    It then enables test signing and turns off integrity checks for the WOA drivers, and verifies the files.

    It only writes to the phone's SYSTEM partition. It never touches EFIESP, MainOS/Data, the firmware
    partitions or the partition table. It only reads the Windows partition.

    Run it AFTER WOA Deployer has finished (the image is applied and the drivers are added). Keep the phone
    in mass-storage mode, and use an elevated PowerShell (Run as administrator).

.PARAMETER DiskNumber
    The phone's disk number from Get-Disk. Leave it out to pick the single "MSFT Phone MMC" disk.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\repair-lumia-woa-boot.ps1
#>
[CmdletBinding()]
param([int]$DiskNumber = -1)

$ErrorActionPreference = 'Stop'
$EspType   = '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'
$BasicType = '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'
$LoaderId  = '{6c8a2b1e-4f3d-4a57-9b0e-1d2c3e4f5a60}'   # fixed GUID for the Windows loader entry
$added = New-Object System.Collections.ArrayList

function Stop-Repair([string]$message) {
    Write-Host "ERROR: $message" -ForegroundColor Red
    Remove-AddedLetters
    exit 1
}

function Remove-AddedLetters {
    foreach ($m in $added) {
        try { Remove-PartitionAccessPath -DiskNumber $m.Disk -PartitionNumber $m.Part -AccessPath "$($m.Letter):\" -ErrorAction Stop } catch { }
    }
    $added.Clear()
}

function Get-FreeLetter {
    $used = @((Get-PSDrive -PSProvider FileSystem).Name) + @((Get-Volume | Where-Object DriveLetter).DriveLetter | ForEach-Object { [string]$_ })
    foreach ($c in 'S','W','R','T','U','V','P','Q','O','N','M','L','K') { if ($used -notcontains $c) { return $c } }
    Stop-Repair 'No free drive letter.'
}

function Get-Letter($partition) {
    $l = ([string]$partition.DriveLetter).Trim([char]0)
    if ($l.Length -eq 1) { return $l }
    $l = Get-FreeLetter
    Add-PartitionAccessPath -DiskNumber $partition.DiskNumber -PartitionNumber $partition.PartitionNumber -AccessPath "$($l):\"
    [void]$added.Add([pscustomobject]@{ Disk = $partition.DiskNumber; Part = $partition.PartitionNumber; Letter = $l })
    return $l
}

function Invoke-Bcd {
    & bcdedit.exe @args | Out-Null
    if ($LASTEXITCODE -ne 0) { Stop-Repair "bcdedit $($args -join ' ') failed (exit $LASTEXITCODE)." }
}

function Get-PeMachine([string]$path) {
    $b = [IO.File]::ReadAllBytes($path)
    $pe = [BitConverter]::ToInt32($b, 0x3C)
    return [BitConverter]::ToUInt16($b, $pe + 4)
}

# --- Preconditions -----------------------------------------------------------------------------------
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Stop-Repair 'Run this from an elevated PowerShell (Run as administrator).'
}
if (Get-Process -Name dism -ErrorAction SilentlyContinue) {
    Stop-Repair 'DISM is still running (WOA Deployer is still applying the image or adding drivers). Wait until WOA Deployer says it has finished, then run this again.'
}

$disks = if ($DiskNumber -ge 0) { @(Get-Disk -Number $DiskNumber) } else { @(Get-Disk | Where-Object { $_.FriendlyName -match 'Phone MMC|Lumia|Qualcomm MMC' }) }
if ($disks.Count -ne 1) { Stop-Repair "Found $($disks.Count) phone disks. Put the phone in mass-storage mode, or pass -DiskNumber." }
$disk = $disks[0]
$parts = @(Get-Partition -DiskNumber $disk.Number)

$sys = @($parts | Where-Object { $_.GptType -eq $EspType })
if ($sys.Count -ne 1) { Stop-Repair "Expected exactly one EFI System (SYSTEM) partition on disk $($disk.Number), found $($sys.Count). Has WOA Deployer created the partitions?" }
$sys = $sys[0]
if ($sys.Size -gt 600MB) { Stop-Repair "The EFI System partition is $([math]::Round($sys.Size / 1MB)) MB; expected about 100 MB. Not touching it." }

$win = $parts | Where-Object { $_.GptType -eq $BasicType } | Sort-Object Size -Descending | Select-Object -First 1
if (-not $win -or $win.Size -lt 8GB) { Stop-Repair 'No Windows partition found.' }

$S = (Get-Letter $sys) + ':'
$W = (Get-Letter $win) + ':'
$bootmgfw = "$W\Windows\Boot\EFI\bootmgfw.efi"
if (-not (Test-Path "$W\Windows\System32\winload.efi") -or -not (Test-Path $bootmgfw)) {
    Stop-Repair "$W does not hold an applied Windows image (winload.efi / bootmgfw.efi missing). Let WOA Deployer finish applying the image first."
}
if ((Get-PeMachine $bootmgfw) -ne 0xAA64) { Stop-Repair "$bootmgfw is not an ARM64 boot manager." }

Write-Host ''
Write-Host "Phone disk $($disk.Number): $($disk.FriendlyName), $([math]::Round($disk.Size / 1GB, 1)) GB"
Write-Host "  SYSTEM  (EFI System) partition #$($sys.PartitionNumber) at $S  - will receive the boot files"
Write-Host "  Windows partition #$($win.PartitionNumber) at $W  - read only"
Write-Host ''
if ((Read-Host 'Type FIX to write the boot files to SYSTEM') -cne 'FIX') { Stop-Repair 'Cancelled; nothing was written.' }

# --- 1. bcdboot (works on some hosts) ----------------------------------------------------------------
$msBoot = "$S\EFI\Microsoft\Boot"
$store = "$msBoot\BCD"
Write-Host "Trying bcdboot $W\Windows /s $S /f UEFI ..."
& "$env:windir\System32\bcdboot.exe" "$W\Windows" /s $S /f UEFI /l en-us | Out-Host
$bcdbootExit = $LASTEXITCODE
$haveFiles = (Test-Path $store) -and (Test-Path "$msBoot\bootmgfw.efi")

# --- 2. By hand when bcdboot failed ------------------------------------------------------------------
if ($bcdbootExit -ne 0 -or -not $haveFiles) {
    Write-Host "bcdboot exit $bcdbootExit - writing the boot store by hand." -ForegroundColor Yellow
    New-Item -ItemType Directory -Force -Path $msBoot, "$S\EFI\Boot" | Out-Null
    Copy-Item "$W\Windows\Boot\EFI\*" $msBoot -Recurse -Force
    if (Test-Path "$W\Windows\Boot\Fonts") { Copy-Item "$W\Windows\Boot\Fonts" $msBoot -Recurse -Force }
    Copy-Item $bootmgfw "$S\EFI\Boot\bootaa64.efi" -Force
    Get-ChildItem $msBoot -Filter 'BCD*' -Force | Remove-Item -Force

    Invoke-Bcd /createstore $store
    Invoke-Bcd /store $store /create '{bootmgr}' /d 'Windows Boot Manager'
    Invoke-Bcd /store $store /set '{bootmgr}' device "partition=$S"
    Invoke-Bcd /store $store /set '{bootmgr}' path '\EFI\Microsoft\Boot\bootmgfw.efi'
    Invoke-Bcd /store $store /set '{bootmgr}' locale en-us
    Invoke-Bcd /store $store /set '{bootmgr}' timeout 0
    Invoke-Bcd /store $store /create $LoaderId /d 'Windows' /application osloader
    Invoke-Bcd /store $store /set $LoaderId device "partition=$W"
    Invoke-Bcd /store $store /set $LoaderId osdevice "partition=$W"
    Invoke-Bcd /store $store /set $LoaderId path '\Windows\system32\winload.efi'
    Invoke-Bcd /store $store /set $LoaderId systemroot '\Windows'
    Invoke-Bcd /store $store /set $LoaderId locale en-us
    Invoke-Bcd /store $store /set '{bootmgr}' default $LoaderId
    Invoke-Bcd /store $store /set '{bootmgr}' displayorder $LoaderId
}
elseif (-not (Test-Path "$S\EFI\Boot\bootaa64.efi")) {
    New-Item -ItemType Directory -Force -Path "$S\EFI\Boot" | Out-Null
    Copy-Item "$msBoot\bootmgfw.efi" "$S\EFI\Boot\bootaa64.efi" -Force
}

# --- 3. WOA drivers are test-signed --------------------------------------------------------------------
Invoke-Bcd /store $store /set '{default}' testsigning on
Invoke-Bcd /store $store /set '{default}' nointegritychecks on

# --- 4. Verify -------------------------------------------------------------------------------------------
$missing = @("$store", "$msBoot\bootmgfw.efi", "$S\EFI\Boot\bootaa64.efi") | Where-Object { -not (Test-Path $_) }
$enum = (& bcdedit.exe /store $store /enum '{default}') -join "`n"
if ($missing) { Stop-Repair ('Still missing: ' + ($missing -join ', ')) }
if ($enum -notmatch 'winload\.efi') { Stop-Repair "The boot store has no Windows loader:`n$enum" }

Write-Host ''
Write-Host $enum
Remove-AddedLetters
Write-Host ''
Write-Host 'SYSTEM now has the boot manager, EFI\Boot\bootaa64.efi and a BCD that boots Windows with test signing on.' -ForegroundColor Green
Write-Host 'Unplug the phone and restart it (hold Power about 10 s until it vibrates). The first boot can take 10+ minutes.' -ForegroundColor Green
