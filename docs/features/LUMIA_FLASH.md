# Native FFU flash (NOKXFS) — flash-mode, signed, no external tool

LES can flash a **signed** FFU to a Lumia that is **already in flash mode**, natively over the phone's
own flash-app USB protocol — no thor2, no WPinternals. This is the same kind of flash thor2 and
WPinternals perform: it is **signed**, so it needs an FFU signed for the connected phone, but it needs
**no bootloader exploit and no unlocked bootloader**. No signature-skip or exploit bit is ever set.

**Status: NOT hardware-tested.** The write framing is reconstructed from the documented byte layout of
WPinternals' `LumiaFlashAppModel.FlashFFU` (offsets only — no code or binary assets copied). It has never
run against a real phone. The UI and logs say so; the flash is gated behind admin + a typed token and is
verified by a post-flash readout (the phone must still answer). Exit of the stream alone is never success.

## What it can and cannot do

- **Can:** flash a signed FFU to a phone in **flash mode** (the UEFI flash app answers `NOKV`). This is
  the common case for re-imaging a working or soft-bricked 950/950 XL.
- **Cannot:** recover an **EDL (9008)** brick. That needs the Qualcomm emergency programmer
  (Sahara/Firehose) — which is what thor2's emergency step does and is **not** native yet. Use
  **Recover a Bricked Phone** (Recovery Center / thor2) for an EDL brick.
- **Cannot:** unlock a **locked** bootloader. That is a different write (custom-flash signature bypass),
  see `LUMIA_UNLOCK.md` layer 3 — not recovered, not reproduced.

## Code

- `LumiaFlashProtocol` (`src/WMBE.Core/Engines/`) — the flash protocol over `IUsbDevice`. The real
  secure-FFU framing is the **pure, unit-tested** static section (`BuildFfuHeaderV1`, `BuildFfuPayloadV1`,
  `BuildFfuPayloadV2`, `ParseFlashReply`), and `FlashFfu(ffuPath, …)` streams a file over it with
  synchronous acks. This replaced the earlier **guessed** FFU framing. The class is write-capable and is
  kept separate from the read-only `LumiaUefiProtocol` (whose allow-list forbids writes).
- `FfuFlashPlanner` → `FfuFlashLayout` — parses an FFU's security/image/store headers to find where the
  header ends (payload start), the chunk size, and the chunk count. Read-only.
- `FfuFlashEngine` (+ `FfuFlashConfig`/`FfuFlashPlan`/`FfuFlashResult`) — preflight (identity +
  `FfuCompatibilityChecker` model match) → typed-token execute → post-flash readback verify.
- `FlashFirmwareViewModel` / `FlashFirmwareView` — the **Flash Firmware (FFU)** page (Platform group).
- `AppServices.OpenFlashProtocol()` — opens the flash-mode interface for a write session (same interface
  GUID as the read-only path); the page suspends `LumiaUefi` while flashing so the poller doesn't contend.

## Wire format (big-endian; result code = BE u16 at bytes 6–7, 0 = OK)

Command signature `NOKXFS`. Which protocol the phone accepts is reported by **NOKV subblock 0x10**
(`SecureFfuSupportedProtocolMask`: version byte, then a BE u16 mask — bit 1 SyncV1, 2 AsyncV1, 4 SyncV2,
8 AsyncV2, 16 AsyncV3). The real 950 reports `0x000F`. LES picks V2 framing when the phone advertises
SyncV2, else V1; an older flash app that doesn't report the mask is flashed as V1.

**Header packet** (`SendFfuHeaderV1`, every protocol version) — total `0x20 + H`, carries the first `H`
bytes of the FFU file:

| off | field |
|-----|-------|
| 0x00 | "NOKXFS" |
| 0x06 | u16 = 1 (SyncV1) |
| 0x08 | progress = 0 |
| 0x0B | subblock count = 1 |
| 0x0C | u32 subblock type = 0x0B |
| 0x10 | u32 length = H + 0x0C |
| 0x14 | u32 header type = 0 |
| 0x18 | u32 payload length = H |
| 0x1C | options = 0 (no skip) |
| 0x20 | FFU header bytes [0, H) |

**V1 payload chunk** — total `0x1C + N`: 0x06 u16=1; 0x08 progress; 0x0B count=1; 0x0C type=0x0C;
0x10 length=N+8; 0x14 payload length=N; 0x18 data options=0; 0x1C data.

**V2 payload chunk** — total `0x20 + N`: 0x06 u16=4; 0x08 progress; 0x0B count=1; 0x0C type=0x1B;
0x10 length=N+0x0C; 0x14 payload length=N; 0x18 options=0; 0x20 data.

LES sends **one chunk per payload**, each acknowledged before the next (correctness over the batched
WriteBuffer form; a non-OK reply aborts with the device's error text). **V3 is not implemented** (a known
buffer bug in the source form). After the chunks, LES does **not** reboot — the engine verifies first,
then the user reboots (Phone Info / continue-to-Windows).

### FFU file layout the planner reads

Security header @0 (0x20: u32 size; "SignedImage " @0x04; i32 ChunkSizeKB @0x10; u32 CatalogSize @0x18;
u32 HashTableSize @0x1C). Image header @ securityLength (u32 size; "ImageFlash  " @0x04; u32 ManifestSize
@0x10). Store header @ security+image (PlatformID ASCII 192 bytes @0x0C; i32 WriteDescriptorCount @0xD0;
u32 WriteDescriptorLength @0xD4; u32 ValidateDescriptorLength @0xDC). Each header is padded up to a chunk.
`H` = sum of the three padded lengths; `TotalChunkCount` = (FileSize − H) / ChunkSize. The flash streams
the raw file bytes; the device applies the store header's descriptors.

### Error codes

0x0012 auth required · 0x1100 invalid signature · 0x1106 security-header validation failed ·
0x1003 hash mismatch · 0x1004 security-header import missing · 0x0004 flash write failed ·
0x000D flash verify failed · 0x100B too much payload · 0x1007 payload incomplete.
