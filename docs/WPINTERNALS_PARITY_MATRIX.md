# WPinternals → Lumia Engineering Suite — Feature Compatibility Matrix

**Status:** Investigation deliverable #1 (required before implementation).
**Target device focus:** Lumia 950 / 950 XL (ARM64), with notes on the wider Lumia range.
**Date:** 2026-12-07
**LES version at time of writing:** 0.6 (assembly still named `WMBE`).

> This document is the grounding for all WPinternals-parity work in LES. It is based on
> **reverse engineering of the actual installed binary** plus the public knowledge that
> WPinternals is GPLv3 open source. **No proprietary source is reproduced.** Where a
> mechanism depends on an undocumented or security-sensitive step, the step's *requirements,
> compatibility and risk* are documented rather than the feature being silently dropped.
> LES implements equivalent functionality through its own architecture; it does not copy
> WPinternals code.

---

## 1. Reverse-engineering findings (grounded in the binary)

Artifact analysed: `C:\Users\USER\Desktop\WPinternals.exe`
- SHA-256 `9b8c4509c27ecca634db1bae0ccf400af2108e7c92a7e5f375416fe0c3e35751`, 2,264,576 bytes.
- Managed **.NET Framework 4.5**, PE32 **x86**, IL-only, strong-name signed
  (PublicKeyToken `59ecb7fb4dbe4529`). Assembly `WPinternals 2.8.6950.39616`.
- **Single-file / ILMerged.** 1,677 TypeDefs, 11,928 methods. Bundled libraries observed:
  **DiscUtils** (`DiscUtils.Partitions.GuidPartitionTable`, `DiscUtils.Ntfs.*`,
  `DiscUtils.Registry.*`, `DiscUtils.BootConfig.*`) and **Newtonsoft.Json**.
- **Name-obfuscated.** Private/internal methods of the engine classes
  (`NokiaFlashModel`, `MassStorage`, `PatchEngine`, `PhoneNotifierViewModel`) are renamed to
  non-printable glyphs (`\u0001`, `\u0002`…). The protocol internals are therefore *not*
  trivially readable — this reinforces documenting requirements/risk over copying bytes.
- The `GPT` class is **not** obfuscated and exposes its real method set (see §3.4).

**Confirmed WPinternals functional classes (from the binary's type table):**

| Area | Classes observed |
|---|---|
| Device/mode notifier | `PhoneNotifierViewModel`, `PhoneInterfaces`, `NewDeviceArrivedEvent`, `DeviceRemovedEvent`, `InterfaceChangedHandler` |
| Phone models (protocol) | `NokiaPhoneModel`, `NokiaFlashModel`, `MassStorage` |
| Mode views | `NokiaFlashView(Model)`, `NokiaLabelView(Model)`, `NokiaMassStorageView(Model)`, `NokiaModeFlash/Label/MassStorage*`, `SwitchModeViewModel`, `ModeSwitch{Error,Progress,Success}Handler` |
| Unlock (bootloader/root) | `LumiaV2UnlockBootViewModel`, `LumiaUnlockRootViewModel`, `LumiaUnlockRootTargetSelection*`, `LumiaUndoRoot*`, `BootUnlockResourcesViewModel`, `BootRestoreResourcesViewModel` |
| Partition table | `GPT`, `Partition` |
| Patching | `PatchEngine`, `Patch`, `PatchDefinition` |
| Flashing | `LumiaFlashRomViewModel`, `LumiaFlashRomSourceSelectionViewModel`, `FlashRomView`, `FlashPart`, `FlashProfile`, `FFUEntry` |
| Dump / backup / restore | `DumpRomViewModel`, `DumpRomTargetSelectionViewModel`, `BackupViewModel`, `BackupTargetSelectionViewModel`, `RestoreView`, `RestoreSourceSelectionViewModel` |
| Downloads (firmware/programmers) | `LumiaDownloadModel`, `DownloadsViewModel`, `EmergencyFileEntry`, `SoftwarePackage(s)`, `SoftwareFile`, `SoftwareFileChecksum` |
| Firmware files | `FFUEntry`, `SoftwareFile`, `FlashPart` |
| CLI | `CommandLine` |

> Note: the Desktop file `lumia commands.txt` is **unrelated** to WPinternals — it contains
> camera/sensor ETW tracing commands for a running Windows-on-ARM install, not flashing.

**Device modes WPinternals drives** (from `PhoneInterfaces` + the mode views):
`Normal` (Windows/WPITool running) · `Flash` (UEFI "Nokia Flash" app, aka NOKF) ·
`Label` (bootloader label/readout) · `MassStorage` (MSC block device) ·
`BootManager` (UEFI boot menu) · `Emergency` (Qualcomm 9008 EDL, used with downloaded
programmer/`.hex`/`.mbn` files via `EmergencyFileEntry`).

---

## 2. How the pieces fit (device-communication model)

```
USB arrival  ──►  PhoneNotifierViewModel  ──►  classify VID/PID + interface GUID
                         │                         (PhoneInterfaces enum)
                         ▼
         ┌───────────────┴───────────────────────────────┐
     Normal      Flash(NOKF)     Label      MassStorage     Emergency(9008)
   NokiaPhone  NokiaFlashModel  NokiaFlash   MassStorage   programmer upload
   Model (NCSd) (signed flash    (readout)   (raw block     (Sahara/Firehose-
                 protocol)                     R/W)          class, EDL)
                         │
                         ▼
        GPT.ReadPartitions / WritePartitions / InsertHack / RemoveHack / Rebuild
        PatchEngine.Apply(PatchDefinition)   FlashPart/FFUEntry stream to device
```

- **Mode detection**: USB VID/PID + device-interface GUID classify the connection mode.
  (LES already does VID/PID classification in `DeviceDetectionEngine`.)
- **Mode switching**: `SwitchModeViewModel` issues the command that reboots the phone into a
  different mode, then waits for the new interface to enumerate.
- **Flash protocol** (`NokiaFlashModel`): a request/response protocol over the UEFI flash
  app's USB interface — read device info, read/write sectors, send signed command packages,
  flash FFU/partition payloads. Internals obfuscated.
- **Raw block access** (`MassStorage`): when the phone is in MSC, partitions are read/written
  as ordinary disk sectors — this is the path LES's deployment engine already understands.

---

## 3. Feature compatibility matrix

Columns per the project directive:
**WP impl** = how WPinternals does it · **Modes** = device modes required ·
**Interfaces** = protocols/interfaces · **FW** = firmware/bootloader components ·
**Models** = supported Lumia models · **Indep?** = independently implementable by LES ·
**Reqs** = technical requirements · **Risk/recovery** = risk + recovery need ·
**LES status** · **Remaining work**.

### 3.1 Device detection & mode management

| | |
|---|---|
| **WP impl** | `PhoneNotifierViewModel` watches USB arrival/removal, classifies by interface GUID into `PhoneInterfaces` modes. |
| **Modes** | All (it *is* the mode layer). |
| **Interfaces** | WinUSB / SetupAPI device-interface GUIDs; USB VID/PID. |
| **FW** | None (host-side only). |
| **Models** | All Lumia + generic WP8/W10M. |
| **Indep?** | **Yes — already partly done.** |
| **Reqs** | Enumerate PnP devices; map VID/PID + interface class → mode; raise change events. |
| **Risk/recovery** | Low. Read-only. |
| **LES status** | **Partial.** `DeviceDetectionEngine` (VID/PID classify, Lumia detection) + Device Management view exist. No live arrival/removal events, no interface-GUID mode disambiguation yet. |
| **Remaining** | Add WMI/WinUSB watcher for arrival/removal; map interface GUIDs to the 6 modes; surface current mode live. |

### 3.2 Mass Storage Mode management

| | |
|---|---|
| **WP impl** | `MassStorage` + `NokiaMassStorageViewModel`; exposes the phone as a block device and reads/writes raw sectors. |
| **Modes** | MassStorage (entered from unlocked bootloader). |
| **Interfaces** | USB MSC; raw `\\.\PhysicalDriveN` sector I/O. |
| **FW** | Requires the phone already booted into MSC (needs an unlocked/rooted boot path on most units). |
| **Models** | 950/950XL/650/640 etc.; availability depends on unlock state. |
| **Indep?** | **Yes.** This is standard Windows block I/O — LES's deployment engine already does disk/partition I/O. |
| **Reqs** | Identify the phone's physical disk, enforce target-safety (never the host system disk), GPT parse. |
| **Risk/recovery** | **High if wrong disk chosen** → data loss on host. Mitigated by LES `DiskSafetyClassifier` (blocks system/boot/read-only) + typed `ERASE DISK n` confirmation. |
| **LES status** | **Foundations present** (disk enumerate/classify/guard in deployment engine); not wired to a Lumia MSC workflow. |
| **Remaining** | "Enter MSC" command (depends on unlock); detect the MSC-mounted phone specifically; present its GPT. |

### 3.3 FFU / firmware flashing

| | |
|---|---|
| **WP impl** | `LumiaFlashRomViewModel` + `FFUEntry` + `FlashPart`/`FlashProfile`; streams an FFU (Full Flash Update image) to the phone via the signed flash protocol (`NokiaFlashModel`) in Flash mode. |
| **Modes** | Flash (NOKF). Emergency (EDL) for the "dead/bricked" path with a programmer. |
| **Interfaces** | Nokia/Lumia signed flash protocol over USB; FFU container format. |
| **FW** | A model-matched, **signed** FFU; the UEFI flash app on-device. |
| **Models** | Model-specific — an FFU is keyed to a product (e.g. RM-1085 for 950XL). |
| **Indep?** | **Partially.** FFU *parsing/validation/metadata* and compatibility checks: **yes**. Actually *writing* a signed FFU: feasible (the flash app accepts correctly-signed Microsoft FFUs) but the protocol framing is obfuscated and must be re-derived, and signing is Microsoft's. |
| **Reqs** | FFU header/chunk parser; model↔FFU match; flash-protocol transport; progress + post-flash verify. **Preserve original FFU files** (never overwrite). |
| **Risk/recovery** | **Very high** — a bad/interrupted flash bricks the phone; recovery needs EDL + emergency programmer. Must validate device identity + FFU match before any write. |
| **LES status** | **Not implemented.** (LES's WIM deployment is a *different* workflow — Windows-on-ARM to USB storage, not phone-firmware flashing.) |
| **Remaining** | FFU format reader → compatibility validator → flash transport → progress/verify. Stage FFU reader (read-only) first. |

### 3.4 Partition management, dumping, backup & restore

| | |
|---|---|
| **WP impl** | `GPT` class (**unobfuscated, real methods confirmed**): `ReadPartitions`, `WritePartitions`, `GetPartition`, `Rebuild`, `MergePartitions{,FromFile,FromStream}`, `RestoreBackupPartitions`, **`InsertHack`/`RemoveHack`** (unlock-related GPT edits). `DumpRomViewModel`/`BackupViewModel`/`RestoreView` drive the per-partition dump/backup/restore. DiscUtils provides GPT/NTFS/registry parsing. |
| **Modes** | MassStorage (raw sector R/W) and/or Flash (read partitions via protocol). |
| **Interfaces** | GPT (LBA, CRC32 headers, partition-entry array); raw sector I/O. |
| **FW** | None beyond access mode. |
| **Models** | All (GPT is generic). |
| **Indep?** | **Yes — fully.** GPT read/parse/rebuild and per-partition dump/restore are standard, well-understood operations. |
| **Reqs** | GPT reader (primary+backup header, CRC validation), partition enumerate by name/GUID, sized dump with hash, restore with **size/identity/compatibility validation before write**. |
| **Risk/recovery** | Read/dump: low. Restore/write: **high** (wrong image → brick). Mitigate: validate target device, partition identity, image size/compat before any restore. Keep original dumps immutable. |
| **LES status** | **Not implemented** as a phone feature (LES has GPT-shaped deployment logic but no partition dump/backup/restore UI). |
| **Remaining** | GPT reader engine → Partition Manager view (enumerate) → dump-to-file (hashed) → restore-with-validation. This is the **lowest-risk, highest-value** first real module. |

### 3.5 Bootloader unlocking (core requirement)

| | |
|---|---|
| **WP impl** | Two tracks observed: **`LumiaV2UnlockBootViewModel`** ("unlock boot" V2) and **`LumiaUnlockRootViewModel`** ("unlock root"). Mechanism = **GPT manipulation** (`GPT.InsertHack`/`RemoveHack`/`Rebuild`) to inject a patched boot chain, plus **`PatchEngine`** applying `PatchDefinition`s to boot/UEFI modules, delivered through the signed flash protocol. `BootUnlockResourcesViewModel`/`BootRestoreResourcesViewModel` fetch the required unlock resource files; `LumiaUndoRoot*` reverses it. |
| **Modes** | Flash + MassStorage; mode-switching throughout. |
| **Interfaces** | Flash protocol; GPT sector writes; patch application. |
| **FW** | Requires specific **engineering/unlock bootloader resources** and model/firmware-matched patch definitions. On many units the original unlock relied on a **bootloader security vulnerability** (exploit) to get an unsigned boot chain to run. |
| **Models** | Highly model- **and firmware-revision-specific.** 950/950XL well-covered by WPinternals; older/newer firmwares vary; some are not unlockable. |
| **Indep?** | **Partially / conditionally.** The GPT-edit + patch + flash *framework* is implementable. The actual unlock for a given unit may require an **undocumented mechanism or vulnerability** whose availability depends on the device's firmware/security state. Per directive: **document requirements/compatibility/risk; do not invent a method or report success without verification.** |
| **Reqs** | Exact model+firmware detection; matched unlock resources; GPT-edit engine; patch engine; signed-command transport; **verification that the unlock actually took effect** before claiming success. |
| **Risk/recovery** | **Highest.** Failure can hard-brick; recovery via EDL + emergency programmer, sometimes not recoverable. Secure-boot/eFUSE state may make some units permanently locked. |
| **LES status** | **Not implemented.** |
| **Remaining** | Build the supporting engines first (GPT edit, patch engine, flash transport, device/firmware identity). Then, **only where the mechanism is understood and appropriate for the specific target**, implement a verified unlock workflow. Otherwise surface a documented "requirements & risk" report for that unit. Must be last in the dependency chain. |

### 3.6 Root access workflow (enable MSC / unlocked runtime)

| | |
|---|---|
| **WP impl** | `LumiaUnlockRootViewModel` / `LumiaUndoRootViewModel` — a lighter "unlock root" that enables mass-storage/root access on an already-unlockable boot path, reversible via undo. |
| **Modes** | Flash + MassStorage. |
| **Interfaces** | Flash protocol + GPT/patch. |
| **FW** | Depends on bootloader-unlock state. |
| **Models** | As §3.5. |
| **Indep?** | Conditional (same dependency chain as unlock). |
| **Reqs/Risk** | As §3.5 but lower blast radius; still needs verification + undo. |
| **LES status** | **Not implemented.** |
| **Remaining** | Follows unlock engines; provide reversible apply + verify. |

### 3.7 Emergency Download (EDL / Qualcomm 9008) & recovery

| | |
|---|---|
| **WP impl** | `DownloadsViewModel` + `EmergencyFileEntry` fetch model-specific **emergency programmer** files; the EDL path uploads a programmer (Sahara protocol) then flashes via Firehose to revive a dead phone. (No dedicated `Qualcomm*` type name survives in 2.8 — the EDL transport is among the obfuscated members.) |
| **Modes** | Emergency (QDLoader 9008; Qualcomm VID 0x05C6). |
| **Interfaces** | Qualcomm Sahara (programmer upload) + Firehose (XML/raw flashing). |
| **FW** | Model-matched emergency programmer (`.hex`/`.mbn`/firehose loader), signed by Qualcomm/OEM. |
| **Models** | Model-specific programmers. |
| **Indep?** | **Yes in principle** — Sahara/Firehose are documented Qualcomm protocols — **but** requires the correct signed programmer per model (host cannot forge it). |
| **Reqs** | 9008 detection; Sahara upload; Firehose session; programmer file management; **preserve original firmware**. |
| **Risk/recovery** | This *is* the recovery path; still risky (wrong programmer → deeper brick). |
| **LES status** | **Not implemented** (LES detects Qualcomm 9008 VID only). |
| **Remaining** | Detection → programmer fetch/validate → Sahara → Firehose. High effort; schedule after FFU/partition work. |

### 3.8 Firmware inspection & device security / boot-state analysis

| | |
|---|---|
| **WP impl** | Reads device info in Flash/Label mode (secure-boot status, UEFI versions, RKH, flash state); `FFUEntry`/`SoftwareFile`/`SoftwareFileChecksum` inspect firmware packages; `NokiaLabelViewModel` reads bootloader labels. |
| **Modes** | Flash/Label (device state); offline for file inspection. |
| **Interfaces** | Flash protocol readouts; FFU/package parsing. |
| **FW** | None to inspect files; device present for live state. |
| **Models** | All. |
| **Indep?** | **Yes.** Read-only inspection is fully implementable and low-risk. |
| **Reqs** | FFU/package reader; device-info readout decoder; present security/boot state. |
| **Risk/recovery** | Low (read-only). |
| **LES status** | **Partial/foundational** — LES has PE analysis + WIM metadata (file inspection for the WOA side), not Lumia firmware/device-state inspection. |
| **Remaining** | FFU/package reader; (later) live device-state readout. Good **early, safe** deliverable. |

### 3.9 Boot configuration management (BCD)

| | |
|---|---|
| **WP impl** | Uses DiscUtils `BootConfig` to read/edit BCD on the ESP (for dual-boot / boot entry work). |
| **Modes** | MassStorage / offline image. |
| **Interfaces** | BCD hive via DiscUtils. |
| **Indep?** | **Yes.** |
| **LES status** | **Partial** — LES has `BootConfigAnalyzer` (bcdboot exit-code interpretation, ESP validation) for the WOA deployment path. |
| **Remaining** | Extend to read/edit arbitrary BCD stores for the Lumia/dual-boot scenarios if needed. |

### 3.10 Windows-on-ARM deployment (WOA Deployer parity)

| | |
|---|---|
| **WP impl** | N/A to WPinternals — this is the **WOA Deployer** half of the LES mandate (deploy full Windows ARM64 to the phone's storage once unlocked). |
| **LES status** | **Implemented & the most mature module.** Staged deployment engine: elevation-free WIM validation (`WimMetadataReader`), disk enumerate/classify/guard (`DiskSafetyClassifier`), 2-partition GPT plan (`PartitionPlanner`: ESP+Windows, MSR auto-reserved), type-based letter assignment + partition verification, `bcdboot` with exit-code analysis, typed erase confirmation. 149 Core tests green. |
| **Remaining** | The in-progress WOA deploy bug fix (see §6); integrate driver injection; connect to the Lumia MSC entry path. |

### 3.11 Driver management

| | |
|---|---|
| **WP impl** | N/A (WOA Deployer concern). |
| **LES status** | **Not yet a dedicated module** (PE analyzer can inspect driver arch/machine). |
| **Remaining** | Driver collection management (never modify originals), ARM64 driver-set injection into the deployed image. |

### 3.12 Reverse-engineering lab & image engineering

| | |
|---|---|
| **LES status** | **Implemented.** Reverse Engineering Lab (PE/machine analysis, external-tool status) and Windows Image Engineering (WIM header/XML/arch) exist and are tested. |
| **Remaining** | Extend RE lab toward FFU/firmware inspection (feeds §3.8). |

---

## 4. Mapping to the 10 LES modules

| # | LES module | Backing features | Current state |
|---|---|---|---|
| 1 | Device Management | §3.1 | **Partial** (detection view live) |
| 2 | Bootloader & Unlocking | §3.5, §3.6 | **Planned** (engines first) |
| 3 | Firmware & FFU Flashing | §3.3, §3.8 | **Planned** (reader first) |
| 4 | Partition Manager | §3.4 | **Planned** (first real module) |
| 5 | Backup & Restore | §3.4 | **Planned** |
| 6 | Recovery Center | §3.7 | **Planned** (later) |
| 7 | Windows ARM Deployment | §3.10 | **Implemented** (mature) |
| 8 | Driver Management | §3.11 | **Planned** |
| 9 | Reverse Engineering Lab | §3.12 | **Implemented** |
| 10 | Windows Image Engineering | §3.12 | **Implemented** |

Every module gets its **own functional interface** — no feature hidden behind a generic
information screen.

---

## 5. Staged implementation roadmap (risk/dependency-ordered)

Ordered by dependency and *ascending* risk, so each stage de-risks the next. Nothing in scope
is removed — later stages are gated on the engines earlier stages build.

**Stage A — Safe, read-only foundations (no device writes).**
- A1. FFU/firmware **reader** engine (parse FFU header/chunks, store/validate metadata). → Module 3/8.
- A2. **GPT reader** engine (primary+backup header, CRC, enumerate partitions by name/GUID). → Module 4.
- A3. Live **mode detection** upgrade (arrival/removal events, interface-GUID → mode). → Module 1.
- A4. Device/firmware **identity & security-state** inspection (file-level now; live readout later). → Module 3.
- *All pure/engine code with unit tests; zero brick risk.*

**Stage B — Non-destructive device reads.**
- B1. Detect phone in MassStorage; present its GPT in the Partition Manager.
- B2. **Partition dump** to file (hashed, original kept immutable). → Module 4/5.
- B3. FFU compatibility validator (model ↔ FFU match, version detection). → Module 3.

**Stage C — Guarded device writes (destructive, fully gated).**
- C1. **Partition restore** with pre-write validation (target identity, partition identity, size/compat) + typed confirmation. → Module 5.
- C2. **FFU flashing** transport: prep → flash → progress → post-flash verify. → Module 3.
- C3. Mode-switch commands (enter Flash/MSC) + `SwitchModeViewModel` equivalent.

**Stage D — Unlock & recovery (highest risk, last).**
- D1. **PatchEngine** equivalent (apply `PatchDefinition` to boot/UEFI modules).
- D2. **GPT-edit** unlock primitives (the InsertHack/RemoveHack equivalent) — *with verification*.
- D3. **Bootloader unlock** workflow **only where the mechanism is understood & appropriate** for the specific target; otherwise emit a documented requirements/risk report. Never invent or report unverified success. → Module 2.
- D4. **Root** apply/undo (reversible). → Module 2.
- D5. **EDL/Emergency** recovery (Sahara + Firehose, programmer management). → Module 6.

**Parallel track (already in flight):** finish the **WOA deployment bug fix** (Module 7) and
wire driver injection (Module 8). This does not block or get blocked by Stages A–D.

---

## 6. Standing safety constraints (in force for all stages)

- Do not reproduce proprietary source code. Implement equivalents through LES's own architecture.
- Do not attempt undocumented bootloader exploits/bypasses without first establishing technical requirements and risks.
- Never report successful unlock/flash/deploy without **verification on the device**.
- Never flash/erase/restore without displaying the layout and obtaining typed confirmation; always validate device + target identity + size/compatibility first.
- **Preserve originals:** never overwrite original FFU/firmware files; never modify original WOA Deployer files or driver collections; keep partition dumps immutable.
- No buttons that only show placeholder messages; no claiming a feature works until implemented and tested.
- Use actual device logs/evidence — do not guess or implement speculative fixes.

---

## 7. What is actually done today vs. planned (honest summary)

- **Done & tested:** Windows ARM Deployment engine (Module 7), Reverse Engineering Lab
  (Module 9), Windows Image Engineering (Module 10), Device **detection** (Module 1 partial),
  BCD/boot-config analysis and WIM metadata reading.
- **Not yet implemented:** all genuine Lumia device operations — FFU flashing, partition
  dump/backup/restore, bootloader unlock, root, EDL recovery (Modules 2–6, 8). These are the
  subject of Stages A–D above and will be built engine-first, read-before-write, verified.
```
