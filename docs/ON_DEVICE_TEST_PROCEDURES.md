# On-device test procedures — Stage C/D modules

None of the steps below that write to a phone have been tested on real hardware. Run them in the order
given, stop at the first surprise, and report what LES showed (the result text and the Operation Log).
A feature counts as verified only after one of these runs succeeds on your phone.

Before you start:

- Start LES yourself: Start menu → right-click → **Run as administrator**. Don't start it from a script.
- Close WPinternals, WOA Deployer and thor2 if they're open. LES won't close them for you.
- Keep your recovery files handy (`H:\RM-1104\` for the 950: `MPRG8992_fh.ede`, `RM1104_fh.edp`, the `.ffu`).

## 0. Phone detection and driver download (read-only on the phone)

1. Start LES as administrator with the phone connected. The card at the top of the sidebar should name
   the phone and its mode within a second or two, and change by itself when you unplug it, reboot it
   or switch modes (no Refresh needed).
   - Windows 10 Mobile running: `Lumia 950 · RM-1104`, "Windows 10 Mobile running".
   - Flash mode: `Lumia 950`, "Flash mode". LES asks the phone's flash app (read-only info query) and
     gets the chipset (MSM8992 = 950, MSM8994 = 950 XL), but not the RM code.
   - Mass-storage mode (unlocked phone only): `Lumia 950 · RM-1104`, "Mass-storage mode · Disk n".
     This one is read from `product.dat` on the phone's DPP partition, the way WOA Deployer does it.
2. **Phone Info** should show the same, plus product type, product code (mass-storage mode only) and
   where the model was read from.
3. In mass-storage mode, open **Deploy Windows**. Card 2 should show the phone as the target with no
   disk list, and the Lumia card should say the model was read from product.dat (no model dropdown).
4. Click **Download drivers for the Lumia 950**. Expect a progress bar, then "Ready: … Drivers ready for
   the Microsoft Lumia 950: UEFI, BootShim and 22 driver packages". The files land in
   `%LOCALAPPDATA%\Windows11MobileBuildEngine\Downloads\WOA` (LES's own folder; WOA Deployer's folder
   isn't touched).
   Click it again: every package should say "already up to date".

## 0b. Flash-mode info and boot control (mode switches only, no writes)

Verified on your Lumia 950 on 2026-12-07 (from a test program, not yet from the LES window): the info
query returned Flash app 2.41/2.75, `Microsoft.MSM8992.P6218.1.0`, 31.27 GB eMMC, firmware
`01078.00017.15452.59000`, bootloader security enabled. Everything else below is untested on a phone.
Close WPinternals, WDRT and thor2 first: LES won't talk to the phone while they run.

1. Phone in flash mode, open **Phone Info**. The **Flash mode readout** card should show those same
   values, and "Bootloader security: Enabled (bootloader locked)".
2. Click **Read product code**. The phone switches to its phone-info app and back (the screen may
   flicker). Expect "Product type RM-1104, product code …". The phone card then shows `Lumia 950 · RM-1104`
   and "Model read from: the phone-info app". The phone must end up back in flash mode.
3. Click **Boot Windows**. Expect "The phone left flash mode and is booting", and the sidebar to
   change to "Windows 10 Mobile running" once it has started.
4. With Windows 10 Mobile running, click **Interrupt boot**, then restart the phone (Settings →
   Restart, or hold Power + Volume Down for about 10 s). Expect "Caught the boot manager. Switching to
   flash mode…", then green "Boot interrupted: the phone is in flash mode." Card 1 should show "Flash mode".
   - If it says the boot manager didn't appear, note how long the phone took to restart and tell me.
   - **Cancel** stops waiting at any time.

If any step leaves the phone somewhere unexpected, holding Power + Volume Down for about 10 s restarts it.

## 1. Backup & Restore (Module 5): read-only steps first

The phone must be in **Mass Storage mode**.

1. Open **Backup & Restore**. Pick the phone's disk: USB bus, about 29 GB, and **not** marked
   `SYSTEM/BOOT`. If you can't tell which disk it is, stop. Click **Read partitions**.
   - Expect: the phone's partition names (EFIESP, MainOS, Data, …) with sizes.
2. **Back up** a small partition first (EFIESP). Save it to a new file.
   - Expect: the percentage bar reaches 100%, then "Dumped "EFIESP" (… bytes)". A `.img` and a
     `.img.sha256` appear.
   - Check: the `.img` size equals the partition size shown in step 1.
   - Check: run `Get-FileHash <file>.img -Algorithm SHA256` and compare it with the `.sha256` file.
3. Click Back up again with the same file name. It should be refused with "dumps are immutable".

## 2. Restore (Module 5): destructive

Do this only after step 1 works and you have a verified backup of the target partition.

1. Pick the partition you just backed up. Browse to **that same backup image**, so a successful
   restore writes back identical bytes.
2. Click **Pre-flight**.
   - Expect: "Pre-flight passed. Ready to restore …". Nothing is written.
3. Type the exact phrase shown (for example `RESTORE EFIESP ON DISK 3`) and click **Restore**.
   - Expect: Restoring, then Verifying, then "Restored and verified … read-back SHA-256 matches".
   - If it says verification FAILED: don't reboot the phone. Report the result text.
4. Re-run **Read partitions**. The table should look the same as before.

## 3. Flashing an FFU

The separate Firmware & FFU page was removed (2026-12-07): it could inspect an FFU but had no way to
flash one. To flash the phone's FFU, use **Recover a Bricked Phone** (section 5), which flashes it with
WDRT's thor2. Note that this reinstalls Windows 10 Mobile and re-locks the bootloader.

## 4. Bootloader & Unlock (Module 2): assessment only

1. Pick your model and tick "A phone is connected and readable in flash mode". Leave the loader and
   patch fields empty, then click **Assess**.
   - Expect: red, with "Cannot proceed", and Missing lists the loader, the loader validation and the patch definitions.
2. LES ships no unlock loader, and it never marks a loader as validated. So the report should always
   stay blocked. If it ever shows green "can proceed", report it.

### Relock with WPinternals (the top card on this page)

LES does **not** relock the phone itself — it launches WPinternals' own relock and then verifies the
result on the device (see `docs/features/LUMIA_RELOCK.md`). Nothing here writes to the phone from LES.

1. Phone in flash mode, WPinternals, WDRT and thor2 closed. Click **Check phone**.
   - Expect a state line: for your 950 after the stock FFU it should say **"Phone already reports
     LOCKED"** and explain that a return to flash mode is a stuck flash state, not an unlock.
   - If WPinternals isn't found, the WPinternals.exe line says so — click **Choose…** and point it at
     `C:\Users\USER\Desktop\WPinternals.exe`.
   - Optionally browse to the stock FFU (`H:\RM-1104\…02FAFD_retail_prod_signed.ffu`); the steps then
     name it.
2. Click **Launch WPinternals**. LES logs "Launched WPinternals … LES suspended its phone access", and
   LES stops reading the phone while WPinternals is open.
3. In WPinternals, run its relock/restore. Let it finish and reboot the phone. **Close WPinternals.**
4. Click **Verify on phone**.
   - If WPinternals is still open, LES refuses and asks you to close it (it never closes it for you).
   - Expect a green **"Relocked — the phone booted Windows"** if the phone is running Windows 10 Mobile,
     or a red verdict (still unlocked / still in flash) with what to do next.
   - To read the bootloader flags directly afterwards, boot back into flash mode and use **Phone Info**;
     the readout should say "Bootloader security: Enabled (bootloader locked)".

## 4b. Root Access (Module 2): enable / disable root on an already-unlocked phone

LES patches the phone's MainOS natively — no exploit — but the phone must **already be
bootloader-unlocked** and in **mass-storage mode**, and you must supply a patch database (WPinternals'
`PatchDefinitions.xml`, e.g. from your own WP install). Destructive; **not hardware-tested**. Keep a
backup. See `docs/features/LUMIA_UNLOCK.md`.

1. Unlock the phone and put it in mass-storage mode (its MainOS volume should mount with a drive letter).
2. Open **Root Access**. Browse to the patch database (`PatchDefinitions.xml`) and to the phone's mounted
   **MainOS** volume root. Leave EFIESP blank for a 950/950 XL (tick "New-bootloader phone").
3. Tick "The phone's bootloader is already unlocked…", type `ENABLE ROOT`, click **Enable root**.
   - Expect green step lines naming the patched files (RootAccess-MainOS, SecureBootHack-MainOS), and
     "Root access enabled… confirm the behaviour on the device after a reboot".
   - If it says no variant matches this phone's files, the database doesn't cover this exact OS build —
     report the build; nothing was changed.
4. To revert: type `DISABLE ROOT`, click **Disable root**. On a 950/950 XL this restores RootAccess-MainOS
   and leaves SecureBootHack-MainOS (same as WPinternals).
5. Reboot the phone and confirm root actually works — LES verifies the file patches (by hash), not the
   running OS.

## 5. Recovery Center (Module 6): brick recovery with thor2

This page drives WDRT's `thor2.exe` through the recipe that already revived your 950 by hand. It
**reinstalls Windows 10 Mobile and re-locks the bootloader**, so run the full recovery only on a phone
that needs it (or one you're willing to reflash). WPinternals and WDRT must be closed.

Read-only checks first (safe with any phone state):

1. Open **Recovery Center**. Card 2 should show `thor2 1.8.2.18` and say the emergency driver is
   installed. Close WPinternals or WDRT if the page lists them.
2. With the phone booted normally (LES re-checks by itself when USB changes), card 1 should say it's running Windows
   (`045E:0A00`) and tell you to boot into flash mode. The model should be pre-selected as Lumia 950.
3. In card 3, browse to `H:\RM-1104` and click **Check files**. Hashing the 2.6 GB FFU takes a moment.
   - Expect four green checks, three SHA-256 lines, and "These files match…".
   - Switch the model to 950 XL: expect three red problems. Switch back to 950.
4. Boot the phone into flash mode (off, then hold Volume Up while connecting USB) and click Refresh.
   - Card 1: "flash mode (045E:0A02)". Card 4: "Ready. The run starts at: FFU flash", with two
     thor2 command lines that match the hand-run recipe.

Full run (destructive, reinstalls the phone):

5. Type the phrase shown (`RECOVER RM-1104`) and click **Recover phone**.
   - Expect "FFU flash" to show a real percentage bar (thor2 prints `Percents: N`), then "Reboot", then
     "Phone boots Windows" turning green after about a minute.
   - Card 6 should say "Recovered…" and that the bootloader is locked again. Open the log folder: it
     should hold `thor2-uefiflash.log`, `thor2-reboot.log` and the console transcripts.
6. From EDL (only if the phone is hard-bricked): the run starts at "Emergency flash" instead and adds
   about 10 s plus the wait for flash mode before the FFU flash.

If anything fails, don't unplug the phone mid-stage; copy card 6's text and the log folder path to me.
