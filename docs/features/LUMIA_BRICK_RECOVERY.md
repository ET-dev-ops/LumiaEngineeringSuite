# Feature spec: Lumia brick recovery (Recovery Center)

**Status:** built 2026-12-07 (v1, thor2-driven); not yet run end-to-end from LES on the phone.
Written 2026-12-07, right after a real recovery of the user's Lumia 950.

**Corrections found while building (they override the text below):**
- thor2 *does* report progress during the FFU write: the console and the log both print
  `Percents: 0` … `Percents: 100`. LES shows a real percentage bar for the FFU flash stage.
- `Platform ID of device` and `Number of eMMC sectors` appear in the `-logfile` too, not only on the console.
- "RKH present but no match: stop before flashing" can't be done without killing thor2 mid-run, which
  rule 4 forbids. LES doesn't interrupt thor2; it fails the stage on a missing RKH match, explains the
  mismatch and does not continue to the reboot.
- The WDRT firmware cache `C:\ProgramData\Microsoft\Packages\Products\` does not exist on this PC.
- WDRT's emergency driver is `emergencydownload.inf` (published as `oem61.inf`); WDRT's process is
  `WindowsDeviceRecoveryTool.exe`.
**Module:** 6 · Recovery Center (EDL) in [WPINTERNALS_PARITY_MATRIX.md](../WPINTERNALS_PARITY_MATRIX.md).
**Branch base:** `lumia-deploy-safety` (or `main` once that is merged).

## 1. What this is

A guided "fix my bricked phone" page in LES. It takes a Lumia from any of these states back to a
booting Windows 10 Mobile phone:

| Phone state | How it shows on the PC | Recovery starts at |
|---|---|---|
| Hard brick: black screen, no logo, no vibration | `QHSUSB__BULK` / Qualcomm HS-USB QDLoader 9008 — USB `05C6:9008` | Stage 1 (emergency) |
| Soft brick: boot loop, stuck on logo, or broken OS, but flash mode works | "Lumia BootMgr" — USB `045E:0A02` | Stage 2 (FFU flash) |
| Boots normally, but needs a clean reinstall | "Lumia 950 (RM-1104)" MTP — USB `045E:0A00` | User reboots it into flash mode first (manual step) |

LES does this by **driving Microsoft's `thor2.exe`**, which ships with Windows Device Recovery Tool
(WDRT). We used exactly that recipe by hand on 2026-12-07 and it worked (§2). LES must not bundle or
redistribute thor2. It finds the copy WDRT installed, or a path the user chooses.

Out of scope for v1: our own Sahara/Firehose implementation (see §10), downloading firmware,
bootloader unlocking, and phones other than the Lumia 950 / 950 XL.

## 2. The verified manual recipe (ground truth)

**What happened:** on 2026-12-07 an LES deploy ran diskpart `clean` on the 950's eMMC. That erased
the GPT and the boot chain, and the phone dropped to EDL (`05C6:9008`). These three commands brought
it back. They ran from a **non-elevated** shell; thor2 did not need admin rights.

**Files** (all in `H:\RM-1104\`):
- `MPRG8992_fh.ede`: the signed Firehose emergency programmer for MSM8992.
- `RM1104_fh.edp`: the emergency payload for RM-1104.
- `RM1104_1078.0017.10586.13053.15482.02FAFD_retail_prod_signed.ffu`: the full firmware image.

**Tool:** thor2 1.8.2.18, from WDRT 3.17, at
`C:\Program Files (x86)\Microsoft Care Suite\Windows Device Recovery Tool\thor2.exe`.

**Driver:** the EDL device was bound to WDRT's WinUSB driver "Care Suite Emergency Connectivity"
(`oem61.inf` on this PC).

```text
1) thor2 -mode emergency -hexfile MPRG8992_fh.ede -edfile RM1104_fh.edp -ffufile <ffu> -skipffuflash -logfile <log>
     ~10 s. Sahara uploads the programmer, Firehose writes the emergency payload (SBL1/RPM/TZ/UEFI… and a GPT).
     The phone re-enumerates as "Lumia BootMgr" 045E:0A02 (flash mode).
2) thor2 -mode uefiflash -ffufile <ffu> -do_full_nvi_update -logfile <log>
     ~68 s at ~40 MB/s. RKH check, device-specific data backed up to RAM and restored, full FFU written.
3) thor2 -mode rnd -reboot
     The phone boots Windows 10 Mobile in ~1 min and shows up as "Lumia 950 (RM-1104)" 045E:0A00 (MTP).
```

**Prerequisite:** WPinternals had to be closed first, because it can hold the WinUSB handle.

**Fixtures:** the real logs of runs 1 and 2 are in `tests/WMBE.Core.Tests/Fixtures/thor2/`, with
serials removed:
- `emergency-success.log` is thor2's `-logfile` output for step 1.
- `uefiflash-success.log` is the `-logfile` output for step 2.
- `uefiflash-success-console.txt` is step 2's stdout.

The test project does not copy them to the output yet. Add
`<None Include="Fixtures\**" CopyToOutputDirectory="PreserveNewest" />` to
`WMBE.Core.Tests.csproj`.

### Markers seen in those logs (parse these)

**Emergency (step 1), in order:**
- `EMERGENCY FLASH START`
- `Starting Sahara emergency download`
- `END_IMAGE_TX with success status`
- `DONE_RESP received`
- `EDPAYLOAD download selected`
- `Successfully configured FIREHOSE`
- `log value="num_partition_sectors=61071360"`: the eMMC size, which is a useful sanity check.
- `Payload data transfer speed(FH) (… KB/s) Elapsed time … sec, data sent … bytes`
- `EMERGENCY FLASH END`
- `Emergency messaging closed successfully`
- `Operation took about … seconds.`
- `Exited with success`

Also in this log: a line with `RKH:9CFA9ADB…` (the device's root key hash), and
`log value="VIP - Validated Image Programming is enabled…"`.

**FFU flash (step 2):**
- Console only: `Platform ID of device: Microsoft.MSM8992.P6218.1.0`.
- Console only: `Number of eMMC sectors: 61071360`.
- `[THOR2_flash_state] Pre-programming operations`, then `… Device programming started`, then
  `… Post programming operations`, then `… Executing Full NVI Update`.
- `RKH of the device is <64 hex>`
- `RKH match between device and FFU file!`. **This must appear before writing counts as safe.**
- `Send backup to RAM req...`, then later `Send restore backup from RAM req...`
- `Flashing completed successfully! Status: 0x0001`
- `Payload data transfer speed (40.38 MB/s) Elapsed time 66.04 sec`
- `[Full NVI update result] 0`
- `Exited with success`

**Not every error line is fatal.** The successful run logged:
`D_ERR : Requested write param 0x43485247 is not supported by this flash app version.`
So `D_ERR` alone must not fail a run. Base the verdict on the process exit code, `Exited with
success`, and the stage-specific markers above.

There are no progress percentages in thor2's output: the console printed no `%` at all. Show an
indeterminate bar with the latest `[THOR2_flash_state]` line, plus elapsed time against the expected
duration (10 s for emergency; FFU payload size ÷ ~40 MB/s for the flash).

## 3. User flow (UI)

Add a **Recovery Center** page in the "Diagnostics & Recovery" sidebar group (`NavKey = "recovery"`),
with a landing-card link. Follow `DeploymentView`'s card style. The cards, top to bottom:

1. **Phone status.** Live detection with a Refresh button. Show the mode (EDL / flash / normal /
   mass storage / not found) with the USB VID:PID as evidence, and the matching table row from §1 in
   plain words, e.g. "Hard-bricked: the phone is in Qualcomm emergency mode."
   - EDL devices don't identify themselves, so the user confirms the model (950 / 950 XL) from
     `LumiaModelCatalog`. Pre-select it only when the phone itself reports a model (flash/normal
     mode).
2. **Recovery tool.** Shows the thor2 path, its version, and whether WDRT's emergency driver is
   present, plus a "Choose thor2.exe…" override. Blockers come with plain fixes:
   - "WPinternals is running. Close it, because it holds the phone's USB connection."
   - "WDRT is running. Close it."
   - **LES never kills these processes itself.** It asks the user.
3. **Firmware files.** Pick a folder; LES finds the `.ffu`, `.ede` and `.edp` in it. Show each
   file with its size and SHA-256, the FFU platform ID (via `FfuReader`), and cross-checks:
   - the FFU platform's SoC matches the `.ede`'s SoC and the chosen model;
   - the `.edp`'s RM code matches the FFU's RM code;
   - the RM code belongs to the chosen model.

   Any mismatch blocks the run, with the reason shown.
4. **Plan.** The exact thor2 command lines that will run, which stage the run starts at (from the
   phone's mode), the expected durations, and these warnings:
   - Windows 10 Mobile is reinstalled, so the phone's apps and data are erased.
   - The bootloader ends up **locked again**, because the FFU's GPT has no `IS_UNLOCKED`.
     WPinternals must unlock it again before any Windows-on-ARM deployment.
   - Device-unique data is preserved by the FFU flash's backup-to-RAM *only if it still exists*
     on the eMMC (§7).
5. **Run.** Typed confirmation `RECOVER <RM-code>` (e.g. `RECOVER RM-1104`), then a stage
   timeline. Each stage shows its status, its last thor2 state line, the elapsed time and the log
   path. A Cancel button is available only between stages. Never kill thor2 mid-flash; say so in
   the UI.
6. **Result.** Success only when the phone re-enumerates in **normal mode (`045E:0A00`)** after
   the reboot stage (§6). Show the log folder and a "What next" line, e.g. "Unlock again with
   WPinternals before deploying Windows on ARM".

## 4. Architecture

Follow the repo's pattern: decision logic is **pure and unit-tested in `WMBE.Core`**, the I/O
engine is thin, and the VM/XAML are in `WMBE.App`. Register the engine in `AppServices`, and add the
view to the `--selfcheck` list (which currently checks 21 views).

| New type (Core) | Kind | Responsibility |
|---|---|---|
| `Models/RecoveryModels.cs` | models | `RecoveryPackage` (FFU/EDE/EDP paths, hashes, platform ID, RM code, SoC, problems); `RecoveryPlan` (start stage, steps, warnings, refusals); `RecoveryStage` enum `Emergency, FfuFlash, Reboot, VerifyBoot`; `RecoveryRunResult` (stages reuse `DeploymentStageResult`). |
| `Engines/Thor2Locator.cs` | I/O, small | Search the WDRT default path, then `%ProgramFiles%`/`%ProgramFiles(x86)%\Microsoft Care Suite\…`, then a user override saved in `AppConfig`. Read `FileVersionInfo` and require ProductName `THOR2` (the self-check already reads it). |
| `Engines/RecoveryPackageValidator.cs` | pure (+ file reads) | Find files: `*.ffu`, `MPRG*_fh.ede` / `*.ede`, `RM*_fh.edp` / `*.edp`; refuse 0 or more than 1 of each. Parse the SoC from `MPRG(\d{4})`, the RM code from `RM(\d{3,4})` in the `.edp` and FFU names, and the platform ID from `FfuReader` (e.g. `Microsoft.MSM8992.P6218`). Cross-check against `LumiaModelCatalog` (SocPlatform, ProductCodes). SHA-256 every file. |
| `Engines/Thor2Commands.cs` | pure | Argument lists for the three commands in §2, always with `-logfile`. Use `ProcessRunner`'s `ArgumentList`; never build one command string. |
| `Engines/Thor2OutputParser.cs` | pure | Turns a log/stdout into `{ Succeeded, StateLine, RkhMatched, FlashCompleted, EmmcSectors, PlatformId, Errors (fatal only) }` using §2's markers. Test it against the fixtures. |
| `Engines/RecoveryPlanner.cs` | pure | (mode, package, model, blockers) → plan: EDL starts at Emergency; flash mode starts at FfuFlash; normal or mass storage gives "reboot into flash mode first" with instructions (§5); not found gives a refusal. |
| `Engines/BrickRecoveryEngine.cs` | I/O | Runs the plan: blockers check → hash files → each thor2 stage via `ProcessRunner.RunWithProgressAsync` (report the latest state line) → wait for re-enumeration by polling `DeviceDetectionEngine` → verify → re-hash the files to prove they were not modified. Logs go to `AppPaths.LocalAppData\Backups\Recovery-<RM>-<timestamp>\`. |

**Change in existing code:** `DeviceDetectionEngine.ClassifyMode` should also classify by PID:
- `045E:0A02` → Flash
- `045E:0A00` → Normal
- `05C6:9008` → EDL (already done)

Today flash mode is only recognised by the word "bootmgr" in the name. Add unit tests.

Leave `EdlRecoveryEngine` as it is. It is the future native path (§10) and is not usable today:
it has no Sahara `READ_DATA` loop and no `.ede`/`.edp` support.

## 5. Stage details

| Stage | Precondition (refuse otherwise) | Command | Success | Then wait for | Timeout |
|---|---|---|---|---|---|
| Emergency | Exactly one `05C6:9008` device; package valid; no blockers | §2 step 1 | exit 0 + `Exited with success` + `EMERGENCY FLASH END` + `Successfully configured FIREHOSE` | `045E:0A02` (flash mode) | 90 s |
| FFU flash | Exactly one phone in flash mode | §2 step 2 | exit 0 + `RKH match…` + `Flashing completed successfully` + `Exited with success` | (device stays in flash mode) | payload ÷ 10 MB/s, at least 10 min |
| Reboot | Flash mode | §2 step 3 | exit 0 | `045E:0A00` (normal) | 5 min |
| Verify boot | — | — | Normal-mode device present; its name contains the expected RM code if Windows reports it | — | — |

**Failure handling:**
- **RKH line present but no match:** stop before flashing. The FFU is for a different model or
  variant.
- **Emergency stage fails:** show the log tail and the likely causes, in order:
  1. WPinternals or WDRT is holding the device.
  2. Wrong driver: the phone shows as a COM port ("Qualcomm HS-USB QDLoader 9008 (COMx)") instead of
     the Care Suite WinUSB device.
  3. Wrong programmer for the SoC.
  4. The phone dropped out of EDL. Unplug it, hold Power + Volume Down about 10 s, and plug it back
     in.
- **Phone in normal or mass-storage mode:** instructions only, nothing automated. "Turn the phone
  off, hold Volume Up and connect USB; a lightning-bolt screen means flash mode."
  `ModeSwitchEngine` can switch flash → mass storage/normal, but not into flash mode.

## 6. Safety rules (each must be enforced in code and covered by a test)

1. Emergency payloads are sent only when **exactly one** `05C6:9008` device is connected. FFU
   flashing happens only with exactly one phone in flash mode.
2. Model/file cross-checks (§3 card 3) must all pass. There is no override in v1.
3. Original firmware files are read-only. Hash them before and after; a changed hash fails the run.
4. Never kill WPinternals, WDRT or thor2. Block and ask instead.
5. The typed confirmation token is required for every run.
6. Success is defined by the phone **booting** (normal-mode re-enumeration), never by thor2's exit
   code alone. This matches LES's deploy rule (`BootConfigAnalyzer` / `WindowsBootWriter`).
7. Every thor2 run gets its own `-logfile` in the recovery folder, kept after the run.
8. No network access. LES never downloads firmware in v1, and the UI says where the files usually
   come from (§8).

## 7. Device-unique data

Some partitions are unique to each phone: DPP (product data, calibration), MODEM_FS1/FS2/FSG
(modem calibration) and SSD.

The FFU flash backs them up to RAM and restores them (`Send backup to RAM req` /
`Send restore backup from RAM req`), so they survive **if they are still intact on the eMMC**. In
the 2026-12-07 incident the phone came back working, so they were very likely intact. That was not
proven byte-for-byte.

Follow-up for the Backup & Restore module, not this feature: whenever LES has raw access to a phone
(mass-storage mode, elevated), offer to dump DPP, MODEM_FS* and SSD to the backup folder. That way a
future brick never depends on luck.

## 8. Where users get the files

- **thor2 and the driver:** install Windows Device Recovery Tool. On this PC it is version 3.17.
- **Firmware:** WDRT downloads it per product code. The expected cache is
  `C:\ProgramData\Microsoft\Packages\Products\<rm-code>\` (verify this when building). Users can
  also keep their own copy, like `H:\RM-1104\`.
- **The `.ede` and `.edp` files** are part of WDRT's emergency package for that product code.
- **950 XL files:** expected to follow the same naming, e.g. `MPRG8994_fh.ede` and
  `RM1085_fh.edp`. **Not seen on this PC; verify before relying on it.**

## 9. Tests to write (Core, xUnit)

- **`Thor2OutputParser`**, against the three fixtures:
  - Emergency success.
  - FFU-flash success: RKH matched, eMMC sectors 61071360, platform `Microsoft.MSM8992.P6218.1.0`.
  - The `D_ERR … 0x43485247` line is not fatal.
  - Synthetic failures: a missing `Exited with success`, a missing RKH match, and a truncated log.
- **`RecoveryPackageValidator`**, with temp-folder fakes:
  - A good 950 set.
  - A 950 XL programmer with a 950 FFU.
  - An `.edp` RM code that doesn't match the FFU's.
  - Two FFUs in one folder.
  - A missing `.ede`.
  - A 0-byte file.
- **`RecoveryPlanner`**: each mode → start stage; blockers → refusal; normal / mass storage →
  manual-step plan; no phone → refusal; two EDL devices → refusal.
- **`Thor2Commands`**: exact argument lists, including `-skipffuflash`, `-do_full_nvi_update` and
  `-logfile`.
- **`DeviceDetectionEngine.ClassifyMode`**: PID-based classification for 0A02 and 0A00.

## 10. Later (v2): native EDL without thor2

`EdlRecoveryEngine` already frames Sahara Hello/HelloResponse and builds Firehose XML. To replace
thor2 it would need:
- The Sahara `READ_DATA` loop: the device asks for (offset, length) chunks of the programmer. The
  emergency fixture shows dozens of `READ_DATA received` / `RAW_DATA sent` rounds, ending in
  `END_IMAGE_TX`, `DONE` and `DONE_RESP`.
- Support for the `.ede` and `.edp` containers. The fixture shows thor2 sending a signature and
  hashtable before the payload, with Validated Image Programming enabled.
- A real WinUSB transport.

That is a large, hardware-risky project. Do it only after v1 works, and test it against a phone in
EDL with thor2 as the fallback.

## 11. Acceptance criteria

- With the user's 950 in EDL and the `H:\RM-1104` files, the Recovery Center brings it back to a
  booting Windows 10 Mobile phone. The only user actions are picking the folder, confirming the
  model and typing the token.
- With the phone in flash mode, the run starts at the FFU flash stage.
- Every refusal in §6 shows a plain reason, and nothing is sent to the phone.
- All new Core tests pass, the self-check passes with the new view, and the full test suite stays
  green.
- No thor2, WDRT, firmware or driver files are added to the repo or the installer.
