# Lumia Engineering Suite (LES)

A WPF / .NET 8 Windows app for Lumia 950 / 950 XL engineering: device detection, Windows-on-ARM
deployment, partition/FFU tools and recovery. It grew out of WMBE, which is why the assembly and exe
are still named `WMBE`.

- `src/WMBE.Core`: engines and models. Decision logic is pure and unit-tested.
- `src/WMBE.App`: the WPF UI, MVVM.
- `tests/WMBE.Core.Tests`: xUnit.
- Feature specs live in `docs/features/`.
- `docs/WPINTERNALS_PARITY_MATRIX.md` holds the module roadmap.

## Commands

```powershell
dotnet build src\WMBE.App\WMBE.App.csproj -c Debug
dotnet test tests\WMBE.Core.Tests\WMBE.Core.Tests.csproj
dotnet publish src\WMBE.App\WMBE.App.csproj -c Release -o artifacts\publish
.\scripts\install.ps1 -Force          # per-user install to %LOCALAPPDATA%\Programs\LumiaEngineeringSuite (close LES first)
& "$env:LOCALAPPDATA\Programs\LumiaEngineeringSuite\WMBE.exe" --selfcheck   # writes %TEMP%\wmbe-selfcheck.txt
```

Any code that touches a disk or a phone needs LES to be running as Administrator.

## Hard safety rules (a phone was bricked once, on 2026-12-07)

**What happened:** LES Deploy ran diskpart `clean` on a Lumia 950's internal eMMC (in
mass-storage mode). That erased its boot chain and dropped it into Qualcomm EDL (`05C6:9008`).

- **Never wipe a phone's storage.** A phone's internal storage is
  `DiskSafety.PhoneInternalStorage` and must never be wiped. Any whole-disk write path must pass
  `PhysicalDiskInfo.IsDeployable` (an allow-list) and `DiskSafetyClassifier.VerifyWipeTarget`
  immediately before writing.
- **Phone deploys are in place only.** `LumiaDeploymentEngine` keeps every firmware partition and
  replaces only MainOS/Data. The rules for that live in `LumiaInPlacePlanner` and
  `LumiaPartitionScripts`:
  - partitions are removed one at a time, by GUID + offset + size;
  - every script checks the disk GUID first;
  - no script ever uses `clean`, `Clear-Disk` or `Initialize-Disk`.
- **Exit codes don't prove success.** Success is checked on the device: files on the ESP, the
  partition table re-read, the phone re-enumerating. `bcdboot` exits 193 on this PC for ARM64
  images, which is why `WindowsBootWriter` writes the BCD by hand when it fails.
- **Never kill WPinternals, WOA Deployer or thor2 processes.** Ask the user to close them.
- **Treat original FFU, firmware and driver files as read-only.**
- **Nothing that writes to a phone has been tested on real hardware.** Say so; don't claim it works.

## State (2026-12-07)

- **Branch `lumia-deploy-safety`** (not merged into `main`, not pushed):
  - `5383a00` Stage C/D engines
  - `7481b3a` phone-storage guard
  - `320ec06` in-place Lumia WOA deploy and manual BCD fallback
- **Next feature to build:** brick recovery (Recovery Center), which drives WDRT's `thor2.exe`.
  The full spec is `docs/features/LUMIA_BRICK_RECOVERY.md`. Real thor2 logs to test against are in
  `tests/WMBE.Core.Tests/Fixtures/thor2/`.
- **`scripts/repair-lumia-woa-boot.ps1`** fixes a phone that WOA Deployer left with an empty
  SYSTEM partition (its bcdboot step exits 193). Run it elevated, after WOA Deployer finishes, with
  the phone in mass-storage mode.

## Local reference material (outside the repo; read-only)

- **WOA Deployer 2.7.1** with the Lumia 950 (Talkman) files:
  `C:\Users\USER\Desktop\Lumia\Lumia 950\WOA.Deployer` (its `Downloaded\` folder and `Logs\`).
- **Lumia 950 (RM-1104) recovery files** in `H:\RM-1104\`: `MPRG8992_fh.ede`, `RM1104_fh.edp`,
  and the `.ffu`.
- **thor2:** `C:\Program Files (x86)\Microsoft Care Suite\Windows Device Recovery Tool\thor2.exe`
  (WDRT 3.17).
