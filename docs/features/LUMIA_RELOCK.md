# Lumia bootloader relock — requirements and risk

**Status: requirements/risk gate. No relock write path is implemented. Nothing here has run on a phone.**

The user asked: *"when the phone is in flash mode and the bootloader is unlocked, LES should
relock it automatically, like WPinternals does."* This document records what that actually takes,
what is safe to build, and why the write path is gated — before any code is written, per the
project rule *"No undocumented bootloader exploits or bypasses without first documenting
requirements and risk."*

## 1. What WPinternals' Spec B relock does (researched, not copied)

Source read: `ReneLergner/WPinternals` (master), `LumiaRelockUEFI` in
`ViewModels/LumiaUnlockBootloaderViewModel.cs`, plus `Models/GPT.cs` and
`ViewModels/LumiaV2UnlockBootViewModel.cs`. Facts below are described in our own words.

For a Spec B phone (flash protocol major ≥ 2, our 950 is 2.41), relock =

1. Read device info (NOKV) and the GPT (NOKT, 0x20000 bytes).
2. Switch to **mass-storage mode** and, on the mounted volumes, reverse the on-disk unlock edits:
   restore the stock EFIESP/MainOS byte patches (its `PatchEngine.Restore`), remove two BCD
   elements, and read back the phone's EFIESP to recover the original half.
3. Reboot to **flash mode** and rebuild the GPT: rename `BACKUP_EFIESP` → `EFIESP` and
   `BACKUP_BS_NV` → `UEFI_BS_NV` (taking the live entries' GUIDs), remove the `IS_UNLOCKED`
   entry, recompute the CRCs.
4. **Write** the rebuilt GPT, the restored EFIESP, and (when no NV backup is restored and the
   phone reports secure boot off) a zeroed `UEFI_BS_NV`, using the flash app's **`NOKXFS`
   secure-flash** command with a crafted header.
5. Needs the **profile FFU** matched by the phone's PlatformID (it supplies the EFIESP undo bytes,
   a reserved-count field, the chunk size, and the custom-flash header). Relock fails with
   "Profile FFU missing" if none is found.
6. Verifies success only by the phone **booting back to Normal** (Windows). No read-back/hash.

## 2. The blocker: step 4 is the unlock exploit itself

`NOKXFS` with that header is the **Spec B custom-flash signature-check bypass** — the same
vulnerability WPinternals uses to *unlock* the phone in the first place. A locked (secure)
bootloader will not accept arbitrary partition writes; the custom-flash exploit is what makes it
accept them. So:

- **Reproducing the relock write path = reproducing the unlock exploit.** That is precisely the
  step this project ships as a *documented requirement + risk report, not executed code*
  (`plan`, Stage D; `docs/WPINTERNALS_PARITY_MATRIX.md` §3.5). LES will not reproduce it.
- WPinternals needs **no signed loader** for this (it reuses the exploit), but it does need the
  profile FFU and a lot of exploit-specific framing that is unverifiable without the hardware and
  that, done wrong, bricks the phone (a bad GPT or EFIESP write is how the 950 went to EDL on
  2026-12-07).

So an *honest* "LES relocks it itself, like WPinternals" is **not** something I can deliver and
truthfully label as working. I will not fabricate it.

## 3. The premise is currently false — the phone already reports LOCKED

This matters more than the feature. After Recovery Center flashed the stock FFU with thor2
(`-do_full_nvi_update`), LES's own NOKV read says, at 20:14, 20:23 and 20:30 on 2026-12-07:

> `Flash app (protocol 2.41, app 2.75) · Microsoft.MSM8992.P6218.1.0 · bootloader security enabled`

`bootloader security enabled` means LES read `BootloaderSecure = true` from the NOKV security
subblock (0x0F). **By the flash app's own flags, the phone is already locked.** The stock FFU
re-enabled bootloader security.

What the user is seeing — the phone coming back to **flash mode** ~12 s after every reboot, and
"Boot Windows" (NOKXCBW at 20:22:56) not making it leave — is **not** an unlocked bootloader. It
is the phone stuck booting to flash mode. The most likely cause is a **flashing-status / "IsFlashing"
flag** left set in `UEFI_BS_NV`: thor2's `uefiflash` restores the NV backup from RAM, which still
carried that flag, so the stock bootloader keeps entering flash mode. WPinternals clears exactly
this with a final pass (`ClearFlashingStatusAtEnd`) — but again via the custom-flash exploit.

So a relock would not fix the current symptom, and the detector a relock feature would key off
("flash + unlocked") would currently read **locked** and never trigger.

## 4. What LES can do honestly (and what it can't)

| Capability | Honest in LES? | Notes |
|---|---|---|
| **Detect** locked vs unlocked from NOKV security flags | **Yes — already built** | `LumiaSecurityState.BootloaderSecure`. Testable; verified read on the 950. |
| **Detect** the "stuck in flash mode after a flash" state and report it | **Yes** | Early detection after a Recovery run instead of waiting `BootWait` for 045E:0A00. |
| **Relock by reversing the unlock writes itself** (NOKXFS custom flash) | **No** | = reproducing the unlock exploit. Gated. Unverifiable. Brick risk. |
| **Clear the stuck flashing-status flag itself** | **No (same gate)** | Also a guarded NV write via the custom-flash exploit. |
| **Drive WPinternals' relock** from LES (it is installed and already unlocked this phone) | **Possible, honestly** | LES shells to WPinternals, then **LES verifies on-device**: phone boots to Normal, NOKV security re-reads enabled. The exploit stays in WPinternals, where it is maintained and tested. |
| **Guide** the user through WPinternals relock with the exact FFU/steps | **Yes** | Zero new write path; fully honest. |

## 5. Recommendation

1. **Fix the real problem first.** The phone is not unlocked; it is stuck in flash mode. The
   honest, exploit-free relock-and-recover is **WPinternals → Relock** (it clears the flashing
   status and restores the stock boot chain in one pass), pointed at the stock FFU
   `H:\RM-1104\RM1104_1078.0017.10586.13053.15482.02FAFD_retail_prod_signed.ffu`.
2. **In LES, build the honest slice:** (a) a clear locked/unlocked + "stuck in flash mode"
   readout on the Unlock page / Recovery Center, keyed off the NOKV flags LES already reads;
   (b) an optional **"Relock with WPinternals"** action that launches WPinternals' relock and then
   has LES verify the result on the device. No new bootloader write path in LES; no exploit
   reproduction; nothing claimed working until the on-device verify passes.
3. **Do not** reproduce the Spec B custom-flash exploit in LES. It stays a documented requirement.

## 6. Risks if we ignored the gate and wrote it anyway

- A wrong GPT or EFIESP offset/size, or a bad chunk header, writes garbage to the boot chain →
  the exact EDL (05C6:9008) brick from 2026-12-07.
- Unverifiable by me: no hardware in the loop; "exit code 0 / no exception" is not success here.
- Maintaining a reimplemented exploit against an evolving target, with the phone as the test rig,
  is how phones die.
