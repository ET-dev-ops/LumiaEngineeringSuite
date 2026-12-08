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
.\scripts\build-installer.ps1         # artifacts\installer\LumiaEngineeringSuite-<ver>-Setup.exe (+ .sha256)
```

The installer (`installer/LesSetup`, WinForms, framework-dependent) embeds the published app as a
zip. It installs per user to the same folder as `install.ps1`, adds an Apps & features entry
(`Uninstall LES.exe`), and supports `/quiet`, `/dir=`, `/nodesktop` and `/uninstall`. Uninstall keeps
app data. It refuses to run while `WMBE` is running; never close LES for it.

Any code that touches a disk or a phone needs LES to be running as Administrator.

**The user must start LES themselves** (Start menu or desktop shortcut → right-click → Run as
administrator) for any phone deployment. Don't launch it from Claude's shell, even with
`Start-Process -Verb RunAs`. The shell runs in a sandbox job that elevated children inherit, and inside
it RegLoadKey fails with "The filename or extension is too long". DISM then cannot service the
image and reports `Failed trying to determine the OS Version. HRESULT=0x80070057` (2026-12-07). The same
goes for elevated scripts that load offline registry hives: give the user the command to run instead.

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

- **Branch `lumia-deploy-safety`** is pushed to `origin` (github.com/ET-dev-ops/LumiaEngineeringSuite)
  but not merged into `main`. `718f1d1` holds everything below. The v0.6.0 Setup is a GitHub
  pre-release built from this branch.
  - `5383a00` Stage C/D engines
  - `7481b3a` phone-storage guard
  - `320ec06` in-place Lumia WOA deploy and manual BCD fallback
- **On the branch:** Stage C/D UI pages (Bootloader & Unlock, Backup & Restore) and
  the **brick recovery** Recovery Center, which drives WDRT's `thor2.exe` (spec and its corrections:
  `docs/features/LUMIA_BRICK_RECOVERY.md`). Recovery logic is in `RecoveryPlanner`,
  `RecoveryPackageValidator`, `Thor2OutputParser`, `Thor2Commands`, `Thor2Locator` and
  `BrickRecoveryEngine`, tested against the real logs in `tests/WMBE.Core.Tests/Fixtures/thor2/`.
  It has not yet run end-to-end from LES on the phone. The user's test steps are in
  `docs/ON_DEVICE_TEST_PROCEDURES.md`.
- **App-wide phone detection and menu reorganisation.**
  - `PhoneMonitor` (App) re-scans on every `WM_DEVICECHANGE` through `PnpEnumerator` (SetupAPI, ~60 ms).
  - The model comes from the USB name when W10M runs, and from `product.dat` on the DPP partition in
    mass-storage mode (`LumiaPhoneIdentity` + read-only `FatReader`, WOA Deployer's method).
  - In flash mode `PhoneMonitor` sends the read-only info query (`NOKV` + `FVER`) once per arrival:
    the platform ID's chipset gives 950 vs 950 XL. "Read product code" round-trips through the
    phone-info app for TYPE/CTR. EDL mode only gets a "last seen" hint (`Config.LastPhoneRm`).
  - The sidebar is collapsible sections in `MainViewModel.BuildPages` (Phone, Unlock, Platform,
    Recovery, Windows on ARM, Windows Image Engineering, …).
  - `WoaDownloadEngine` fetches the WOA packages the way WOA Deployer's scripts list them
    (GitHub `WOA-Project/Lumia-Drivers` and `Lumia950XLPkg` latest releases, plus the Azure DevOps
    BootShim) into `%LOCALAPPDATA%\Windows11MobileBuildEngine\Downloads\WOA`. It hasn't run against
    the live servers yet.
- **Lumia USB interface GUIDs on this PC** (from the registry): flash mode "Lumia BootMgr"
  (`045E:0A02`) = `{9E3BD5F7-9690-4FCC-8810-3E2650CD6ECC}`; EDL (`05C6:9008`) =
  `{71DE994D-8B7C-43DB-A27E-2AE7CD579A0C}`; running W10M (`045E:0A00` MI_03) =
  `{08324f9c-b621-435c-859b-ae4652481b7c}`.
- **Lumia UEFI protocol** (`LumiaUefiProtocol` / `LumiaUefiEngine`): info query, firmware version,
  phone-info TYPE/CTR, and the switches NOKXCBF/NOKXCBP/NOKXCBW/NOKA, behind a strict allow-list.
  No flash, write, unlock, relock or emergency command may be added without a safety review.
  - Layout facts come from the open-source WPinternals repo. No code was copied.
  - `NOKV` was verified on the real 950 (fixture `tests/.../Fixtures/uefi/talkman-flashapp-nokv.hex`).
  - Interrupt boot and the switches are untested on hardware.
  - The engine refuses to talk to the phone while thor2, WPinternals or WDRT run, and Recovery
    Center sets `Suspended` for a whole thor2 run.
- **Relock (Bootloader & Unlock page).** LES does **not** relock the phone itself: WPinternals' relock
  writes partitions through its Spec B custom-flash exploit, which LES does not reproduce (requirements
  and risk in `docs/features/LUMIA_RELOCK.md`). The page reads the lock state from the NOKV security
  flags (`RelockPhoneState` via `RelockPlanner`), locates WPinternals (`WpinternalsLocator`, a portable
  exe on the Desktop here), **launches** WPinternals' own relock (suspending `LumiaUefi` so LES doesn't
  touch the phone while it runs; never kills it), then **verifies on-device** — success = the phone boots
  back to Windows, and when still readable, reports locked. Note: after the stock-FFU recovery the 950
  already reports **locked**; its return to flash mode is a stuck flash state, not an unlock.
- **Native unlock/root (in progress; see `docs/features/LUMIA_UNLOCK.md`).** The user directed LES to
  reproduce WPinternals' unlock/root natively. It's three layers: **(1)** mechanics — `LumiaPatchEngine`
  (SHA-1-keyed file patches, reimplemented from RE, not copied) and the GPT edits; **(2)** binary assets
  (the `SB` secure-boot-disabled NV image + the patch definitions) — **sourced from the user's own WP
  install at runtime, never shipped**; **(3)** the signature-bypass write — **characterised 2026-12-08 as a
  UEFI flash-app memory-corruption exploit** (fully present in open-source `ReneLergner/WPinternals`, not
  just the obfuscated binary): a signed FFU header plus a V2 offset-write pool overrun that overwrites the
  already-validated hash/descriptor tables in flash-app RAM; it brute-forces the heap layout and reboots
  (often via EDL) between attempts — the same failure mode that bricked the phone on 2026-12-07.
  **Decision: LES does not reproduce layer 3.** The **Unlock the bootloader (with WPinternals)** card on
  the Bootloader & Unlock page drives the flow natively (`UnlockLaunchPlanner`): read lock state →
  **launch WPinternals** for that one write (suspends `LumiaUefi`, never kills WP) → **verify on-device**
  (unlocked only when the flash app reports security disabled — booting Windows is not proof). Mirrors the
  relock card; not hardware-tested; thor2 Recovery Center is the net. (`WOA-Project/WPinternals` does not
  exist; `ReneLergner/WPinternals` is the source of truth — earlier references were stale.)
  **Native Enable/Disable root** (`RootAccessPatcher`, Root Access page) needs only layers 1–2 and works on
  an **already-unlocked** phone in mass-storage mode (no exploit): it patches the mounted MainOS (950/950 XL
  = MainOS only) with hash verification + per-definition rollback, behind admin + a typed token
  (`ENABLE ROOT` / `DISABLE ROOT`). Not hardware-tested.
- **Native bootloader unlock (new 2026-12-08; `NativeBootloaderUnlockEngine`, Bootloader & Unlock page).**
  Reproduces WPinternals' Spec B unlock from RE — the full exploit+GPT+patch flow runs natively over the
  USB flash transport (`LumiaFlashProtocol`), never launching WPinternals. The **Unlock the bootloader
  (NATIVE — LES, no WPinternals launch)** card assesses prerequisites (device in flash mode, Spec B
  protocol 2.x, locked bootloader, SB image + PatchDefinitions from the user's WPinternals install, profile
  FFU with matching Platform ID and supported OS build, donor FFU if needed, emergency .ede) and runs the
  exploit loop behind a typed confirmation token (`UNLOCK <model>`). New Core components:
  `LumiaUefiHeapSim` (heap allocator model), `LumiaCustomFlashPlanner` (payload splitting, gap-fill scan),
  `FfuUnlockImage` (FFU header/chunk map), `PeVersionReader` (mobilestartup.efi version), `LzmaDecoder`
  (UEFI volume decompression), `UefiVolumeReader` (BootMgrApp size), `FatImage` (EFIESP read/write),
  `WpinternalsAssetSource` (SB + PatchDefinitions.xml from the user's WPinternals install, including the
  obfuscated 2.8 binary's DES+deflate resource packs). **The destructive exploit loop is NOT yet fully
  implemented** — the assessment gate is in place; the full flash sequence (gap-fill header → signed V1
  header → oversized V2 header → payload chunks → verify) is the next step. Not hardware-tested.
- **Native FFU flash (Flash Firmware page; `docs/features/LUMIA_FLASH.md`).** LES flashes a *signed* FFU
  to a phone **already in flash mode** natively over the flash-app protocol (`NOKXFS`) — no thor2, no WP.
  Signed flash = no exploit/signature-skip bit, so no unlocked bootloader needed, but the FFU must be
  signed for the phone. The real framing lives as pure static builders on `LumiaFlashProtocol`
  (`BuildFfuHeaderV1`/`BuildFfuPayloadV1`/`BuildFfuPayloadV2`/`ParseFlashReply`, all big-endian), and
  `FlashFfu(ffuPath,…)` streams one chunk per payload with synchronous acks — this **replaced the earlier
  guessed FFU framing**. `FfuFlashPlanner`→`FfuFlashLayout` finds the header end / chunk size / chunk
  count. V1 vs V2 is chosen from NOKV **subblock 0x10** (`SecureFfuProtocolMask`, now decoded; real 950 =
  `0x000F`). `FfuFlashEngine` does preflight (identity + `FfuCompatibilityChecker`) → typed-token
  (`FLASH <MODEL>`) execute → post-flash readback verify. **Not hardware-tested.** It does **not** recover
  an EDL (9008) brick (that still needs Recovery Center / thor2's Qualcomm emergency programmer) and does
  **not** unlock a locked bootloader (that's `LUMIA_UNLOCK.md` layer 3, still not recovered).
- **`WinUsbDevice` must open with `FILE_FLAG_OVERLAPPED`.** Without it `WinUsb_Initialize` fails with
  Win32 error 6 (fixed 2026-12-07; before that no LES WinUSB call could have worked).
- **`ProcessRunner` kills its child on timeout or cancel.** Never pass either to a thor2 run.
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
