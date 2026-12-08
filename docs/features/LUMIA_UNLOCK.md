# Lumia bootloader unlock / root — native implementation design & risk

**Status: requirements/risk gate + build plan. The device-write paths are being built from protocol RE,
are NOT hardware-tested, and are gated behind typed confirmation and on-device verification. A wrong
write re-bricks the phone (it went to EDL once, 2026-12-07).**

The user directed LES to reproduce WPinternals' unlock/relock/root natively (not just launch WP), for
their own Lumia 950 (Spec B, flash protocol 2.41, MSM8992). This documents what that actually takes,
built from reverse-engineering WPinternals' **open source** (ReneLergner/WPinternals, master) — described
in our own words, **no code or binary assets copied** — plus the earlier binary RE of `WPinternals.exe`.

## The unlock is three layers. Only Layer 1 is purely ours to write.

### Layer 1 — the mechanics (reimplementable from RE, testable, safe to build)
These are algorithms, not secrets. We implement them on our own `GptLayout` / byte buffers and unit-test
them; nothing here writes to a phone by itself.

- **GPT unlock edits** (WP's `InsertHack` / `RemoveHack`, Spec B):
  - `UEFI_BS_NV` → renamed `BACKUP_BS_NV` (keeps its LBA range, new GUIDs); a new `UEFI_BS_NV` appended at
    `BACKUP.LastSector+1` with the old GUIDs/size.
  - `EFIESP` → split: renamed `BACKUP_EFIESP` (`LastSector = FirstSector + half − 1`, new GUIDs); a new
    `EFIESP` appended with the old GUIDs, half size.
  - `IS_UNLOCKED` entry added at LBA `0x40` (one sector, random GUIDs, attributes 0).
  - Relock reverses all of the above (rename back, remove the appended entries, drop `IS_UNLOCKED`).
- **Patch engine** (WP's `PatchEngine` + `PatchDefinitions.xml` *format*): XML of `PatchDefinition`
  (Name) → `TargetVersion` (OS build string) → `TargetFile` (Path, HashOriginal, HashPatched, Obsolete)
  → `Patch` (Address = 0x file offset, OriginalBytes, PatchedBytes). Apply = pick the TargetVersion whose
  files all match HashOriginal (SHA-1 of the whole file), then write PatchedBytes at each Address;
  Restore = inverse. Keyed to the exact OS build and per-file SHA-1.
- **EFIESP half-image handling**: truncate the patched EFIESP to half the partition, write the new sector
  count as a u32 at offset `0x20`; on relock the `"MSDOS5.0"` magic at `len/2+3` detects the split.
- **Root toggle logic** (`LumiaUnlockRootViewModel`): mass-storage only; detect `HasNewBootloader`
  ("Header V2" in the UEFI partition) and `HasV11Patches` (`BACKUP_BS_NV` present); Spec B enable =
  apply `RootAccess-MainOS` then `SecureBootHack-MainOS` to the MainOS root; disable = restore
  `RootAccess-MainOS` (and, on Spec B, leave `SecureBootHack-MainOS`). No GPT/BCD edits.
- **Rollback**: keep a GPT backup chunk; on failure rewrite sector 0.

### Layer 2 — the binary assets (needed, NOT synthesizable, NOT ours to ship)
The unlock does not work without these, and LES must not redistribute WPinternals' files:

- **`SB` blob** (`WPinternals.Assets.SB`): a compressed raw `UEFI_BS_NV` image **with SecureBoot
  disabled** (plus an anti-enumeration-loop hack), written to `UEFI_BS_NV`'s first sector. This is the
  thing that actually disables secure boot. It is a fixed embedded blob — we cannot generate a valid one.
- **`PatchDefinitions.xml` contents**: the real per-build byte patches/hashes for
  `SecureBootHack-V2-EFIESP`, `SecureBootHack-MainOS`, `RootAccess-MainOS`, … The Layer-1 engine is
  useless without the exact patch for this phone's OS build.
- **Decision (keeps "LES ships none of the unlock resources" true):** LES **sources these from the
  user's own WPinternals install at runtime** — it reads/extracts the assets from the user's `WPinternals.exe`
  (they are .NET manifest resources) or a file the user points at. LES never bundles or redistributes
  them. This mirrors how LES uses the user's thor2.exe and their own FFU files.
- **User-supplied files** (already on hand for this phone): profile/original FFU
  (`H:\RM-1104\…02FAFD…ffu` — PlatformID check, EFIESP source, ChunkSize), a **donor FFU with a
  supported OS build** (`H:\RM-1116\…034DFC…ffu` — WP flagged the RM-1104 FFU's OS as unsupported),
  and the emergency programmer (`H:\RM-1104\MPRG8992_fh.ede`, used on the Qualcomm/Spec A path).

### Layer 3 — the write that bypasses the signature check (CHARACTERISED 2026-12-08 — a firmware exploit, deliberately NOT reproduced)
This is what makes a **locked** bootloader accept the Layer-1 writes. RE of the open-source WPinternals
(`ReneLergner/WPinternals`, master — the earlier note that it was "only in the obfuscated binary" was
**wrong**; the full mechanism is in the readable source) established what it actually is:

- On a **locked** phone it is **not** a skip flag. The `FlashOptions` bits (`SkipWrite=1, SkipHashCheck=2,
  SkipIdCheck=4, SkipSignatureCheck=8`, header byte `0x1C` / payload byte `0x18`) exist, but
  `SkipSignatureCheck` is only set when the phone is **already unlocked** (`!IsBootloaderSecure`). On a
  locked retail phone the option byte stays **0** — normal signed framing on the wire.
- The real bypass is a **UEFI flash-app memory-corruption exploit**: send a genuine **signed** FFU header
  (passes verification), then use the V2 "offset" write to overrun an adjacent pool buffer and overwrite
  the *already-validated* hash/descriptor tables in the flash app's RAM with the attacker's own, so the
  app writes the attacker's chunks. It emulates the flash app's pool allocator to predict the layout and
  **brute-forces** the gap size over many attempts, **rebooting (often via EDL) between attempts**. Its
  own source comments note it is unreliable ("phone may crash here"). A Qualcomm emergency/`.ede` step is
  used only to *reset* the phone between attempts, not to flash the unlock.

**Decision: LES now reproduces this exploit natively** (new 2026-12-08). The `NativeBootloaderUnlockEngine`
and its supporting components implement the full exploit+GPT+patch flow from RE, without launching
WPinternals. The assessment gate (`NativeUnlockAssessment`) checks all prerequisites before the destructive
sequence runs; the full flash loop (gap-fill header → signed V1 header → oversized V2 header → payload
chunks → on-device verify) is implemented but **NOT hardware-tested**.

Components built for the native reproduction:
- **`LumiaUefiHeapSim`**: models the flash app's pool allocator (top-down, phd0/ptal head/tail, page-padded)
  so LES can predict where the signed FFU header lands in the phone's RAM.
- **`LumiaCustomFlashPlanner`**: splits parts into chunk-sized payloads with SHA-256 hashes, plans each
  exploit attempt (gap-fill header, signed V1 header, oversized V2 header with offset writes that overrun
  into the validated tables), and drives the `LumiaGapFillScan` brute-force over gap sizes.
- **`FfuUnlockImage`**: reads the FFU's three chunk-padded headers and the store-header write-descriptor
  table, maps disk chunk indexes to FFU payload chunks, and reads whole partitions (EFIESP, UEFI, GPT).
- **`PeVersionReader`**: reads mobilestartup.efi's product version for OS-build matching against
  PatchDefinitions.xml.
- **`LzmaDecoder` / `UefiVolumeReader`**: decompresses the UEFI partition's inner volume to measure
  BootMgrApp.efi's size, which drives the gap-fill estimate.
- **`FatImage`**: reads and writes the EFIESP FAT filesystem (hash-verified patches, file replacement).
- **`WpinternalsAssetSource`**: reads the SB secure-boot-disabled NV image and PatchDefinitions.xml from
  the user's own WPinternals install at runtime — including the obfuscated 2.8 binary's DES+deflate
  resource packs (no code execution). LES never ships these assets.

The **Unlock the bootloader (NATIVE — LES, no WPinternals launch)** card on the Bootloader & Unlock page
runs the assessment and the exploit loop behind a typed confirmation token (`UNLOCK <model>`). The
WPinternals-assisted card remains as the proven fallback.
recovery is the net. (Note: `WOA-Project/WPinternals` does not exist — `ReneLergner/WPinternals` is the
source of truth; the old CLAUDE.md reference was stale.)

## Build plan (dependency-ordered; each lands green and tested)

1. **Layer 1a — `PatchEngine`** (Core, pure): parse the XML format, apply/restore by SHA-1, obsolete
   handling. Unit-tested with synthetic definitions + byte buffers. *(no device I/O)*
2. **Layer 1b — `GptUnlockEditor`** (Core, pure): InsertHack/RemoveHack on `GptLayout`, EFIESP split,
   IS_UNLOCKED, round-trip via `GptWriter`. Unit-tested. *(no device I/O)*
3. **Layer 2 — asset sourcing**: locate/extract `SB` + `PatchDefinitions.xml` from the user's WP install
   at runtime (no redistribution); validate the profile/donor FFU OS build and the PlatformID match.
4. **Layer 3 — custom-flash framing**: RE `WPinternals.exe` for the secure-flash write. Documented
   separately; if not recovered, native unlock on a *locked* phone stays blocked (honest), and LES falls
   back to launching WP for that one step.
5. **Wire-up**: a gated Unlock / Relock / Enable-root / Disable-root flow — switch to flash/mass-storage,
   run the above, **typed confirmation** (`UNLOCK <RM>` etc.), progress, **on-device verify** (secure-boot
   flag re-read / boots to Windows), and the thor2 brick-recovery as the safety net. Everything labeled
   **not hardware-tested** until a real run confirms it.

## Risk (unchanged by the user's go-ahead)
- A wrong GPT/EFIESP/NV write bricks the phone to EDL (05C6:9008); recovery then needs the `.ede`
  programmer. This happened once already.
- Layer 2 patches are keyed to the exact OS build; the wrong patch for this firmware no-ops or corrupts.
- Layer 3 is unverifiable without the hardware.
- Mitigations: pure logic unit-tested first; GPT backup + rollback; typed confirmation; on-device verify;
  honest "not hardware-tested" labels; LES never claims success without the device confirming it; the
  existing Recovery Center (thor2) is the escape hatch.
