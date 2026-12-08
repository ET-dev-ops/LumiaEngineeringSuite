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

### Layer 3 — the custom-flash write that bypasses the signature check (the actual exploit — NOT yet recovered)
This is what makes a **locked** bootloader accept the Layer-1 writes. WP does it in `LumiaFlashParts` /
`LumiaV2CustomFlash` via the flash app's secure-flash command (`NOKXFS`) with a crafted header. **Reading
WP's source did not recover the byte framing** (those methods, and any SkipWrite/SkipSignatureCheck bits,
are not in the readable source — they're in the obfuscated binary). Without Layer 3, Layers 1+2 cannot be
written to a locked phone, so there is **no honest "Unlock" button yet** — only on an already-unlocked
phone (mass storage) can writes happen without it (that's why root toggle works there).

Recovering Layer 3 means RE'ing the obfuscated `WPinternals.exe` managed binary (REA managed-metadata
inspection; native tools can't open managed PE). It is uncertain, and anything it produces is
**unverifiable except by running on the phone** — i.e. maximum brick risk.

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
