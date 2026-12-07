# WMBE — Windows 11 Mobile Build Engine

**Version 0.3.0 — Workspace & Storage Edition**

WMBE is an operating-system image engineering platform for developing a lightweight,
mobile-oriented Windows 11 ARM64 OS, with the **Microsoft Lumia 950 XL** as the first target.
It analyzes, inspects and services offline Windows images while keeping the NT kernel and native
Windows application platform intact.

> WMBE is **analysis-first and working-copy-only**. It imports and inspects real Windows 11 ARM64
> images and the live system, and — from 0.2 — can **service a working copy of an image offline**
> (mount → remove approved components → integrate drivers → apply approved registry changes →
> commit → export). Servicing is gated behind an explicit `AllowServicing` opt-in, administrator
> rights and an in-app confirmation. WMBE **never** modifies the running Windows installation and
> **never** writes to the original source image. See *Safety* below.
>
> **0.3 adds a dynamic workspace system.** The system drive is never assumed to have room: the
> workspace (all large image files **and** DISM scratch/temp) can live on any drive or folder —
> internal, external SSD/HDD or removable. WMBE estimates each operation's space from the real
> source size, refuses to start when a drive is too small (offering drives that fit), relocates the
> workspace on request, and survives an external drive being unplugged mid-build without committing
> a half-serviced image.

---

## What works

| Module | Status | Notes |
|--------|--------|-------|
| **A — Image Manager** | ✅ Real | Import ISO/WIM/ESD, mount ISO read-only, enumerate editions/indexes via DISM. Mount/commit and `Export-WindowsImage` of WIMs implemented (needs admin). |
| **B — Component Analyzer** | ✅ Real | Provisioned apps, optional features, capabilities, packages (online/offline). Evidence-based classification; unknowns stay UNKNOWN. |
| **C — Service Analyzer** | ✅ Real | Live services + dependencies + backing DLL; conservative recommendations; nothing is disabled. |
| **D — Process Monitor** | ✅ Real | Live snapshot, CPU/memory, top-consumer chart, live refresh. |
| **E — Driver Analyzer** | ✅ Real | `Get-WindowsDriver` online/offline, ARM64 detection, Lumia hardware categorisation. |
| **F — Optimization Engine** | ✅ Real | Per-profile recommendations with current/proposed/benefit/risk/rollback. Recommendation-only (export plan to JSON). |
| **G — Registry Analyzer** | ✅ Real | Live read, key export/backup, offline hive load (admin); documented change proposals. Approved proposals can be applied to a mounted image's offline SOFTWARE/SYSTEM hives (admin). |
| **H — ARM64 Image Builder** | ✅ Real (gated) | Full pipeline: validate → free-space check → working copy → checkpoint → **mount → offline analyze → apply approved optimizations → integrate drivers → apply registry config → validate → commit → export**. The servicing half runs only with `AllowServicing` + admin + confirmation; otherwise those steps are skipped and the build is recorded as analysis-only (never faked). |
| **Workspace Manager** | ✅ Real | Host the workspace on any drive/folder; real capacity/usage; per-operation space estimates; drive-suitability picker; relocation (copy + verify + DB path rewrite); external-drive detection. |
| Dashboard, Lumia 950 XL profile, Build history, Settings | ✅ Real | Live environment + **workspace storage panel** (traffic-light status, Manage Workspace), device bring-up checklist, SQLite-backed history, theming. |

See [docs/ENVIRONMENT_REPORT.md](docs/ENVIRONMENT_REPORT.md) for the host inspection and technology decisions.

---

## Architecture

```
WMBE.sln
├─ src/WMBE.Core   — engines & models (no UI, no NuGet deps): DISM/PowerShell abstraction,
│                     analysis engines, classification, profiles, build pipeline
├─ src/WMBE.Data   — SQLite persistence (Microsoft.Data.Sqlite): settings, imported images, build history
├─ src/WMBE.App    — WPF (.NET 8) MVVM desktop UI: 12 pages, dark/light themes, live operation log
└─ tests/WMBE.Core.Tests — xUnit unit tests + live-host integration checks
```

- **Stack:** C# / .NET 8 (`net8.0-windows`) / WPF / MVVM / SQLite. (.NET 10 was not installed; .NET 8
  LTS is targeted — retargeting later is a one-line change.)
- **DISM integration** is a process-based abstraction over the inbox `Dism` PowerShell module and
  `dism.exe`, returning structured JSON — no re-implementation of Windows image servicing.
- The backend (`Core`/`Data`) is fully decoupled from the UI.

---

## Build & run from source

```powershell
dotnet build WMBE.sln -c Debug
dotnet test tests\WMBE.Core.Tests\WMBE.Core.Tests.csproj
dotnet run --project src\WMBE.App\WMBE.App.csproj
```

## Install

```powershell
dotnet publish src\WMBE.App\WMBE.App.csproj -c Release -o artifacts\publish
powershell -ExecutionPolicy Bypass -File scripts\install.ps1
```

- Installs to `C:\Program Files\Windows11MobileBuildEngine` when run **elevated**, otherwise to
  `%LOCALAPPDATA%\Programs\Windows11MobileBuildEngine` (per-user, no elevation).
- Creates Desktop + Start Menu shortcuts.
- Application data: `%LOCALAPPDATA%\Windows11MobileBuildEngine` (SQLite DB, logs, config).
- Image workspace defaults under app-data and is **relocatable to any drive/folder** (Workspace page,
  or Dashboard → Manage Workspace) — ARM64 images and working copies need tens of GB.

Uninstall: `powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1` (add `-RemoveData` to
also delete the database/logs/workspace).

---

## Safety model

1. Original ISO/WIM/ESD files are never modified — working copies are always made first.
2. No Windows component is auto-removed; no service is auto-disabled.
3. The optimization engine is recommendation-only; every item is reviewable and reversible.
4. Destructive image servicing requires an explicit opt-in flag **and** administrator rights.
5. WMBE never experiments against the running Windows installation; it targets offline images.
6. Classification is evidence-based — unknowns are marked UNKNOWN, dependencies are never invented,
   and static INF inspection is never claimed to prove runtime compatibility.
7. Elevation is requested only when an operation needs it (offline hive load, image mount/servicing,
   DISM `-Online` inventories); the app degrades gracefully and offers "Restart as Administrator".

---

## Running offline servicing (0.2)

Servicing modifies a **working copy** of the image, never the original or the live OS. To run it:

1. Launch WMBE **as administrator** (Dashboard → *Restart as Administrator*).
2. On *ARM64 Image Builder*, pick the source `install.wim`/`install.esd` and edition index, add any
   ARM64/Lumia WOA driver folders or `.inf` files, and optionally set an export target `.wim`.
3. Tick **Allow servicing** and click **Run build**. Confirm the enumerated actions in the dialog.

Prerequisites the pipeline checks for real (it refuses cleanly if any is missing):

- **Administrator rights** — without them, servicing steps are skipped and the build is analysis-only.
- **Free disk space** — the build estimates what it needs from the real source size and checks the
  **selected workspace drive** first. If it won't fit, WMBE stops and offers a drive/folder that will
  (see *Workspace & external storage* below) instead of failing mid-build.
- **A valid source image** — a missing or unreadable source fails validation before anything is mounted.

If the build is cancelled or fails mid-servicing, the mount is **discarded** (not committed) and the
working copy is left for inspection; the original is untouched.

## Workspace & external storage (0.3)

The system drive is never assumed to have room. All large files — imported images, working copies,
mounts, **and DISM scratch/temp** — live under a single workspace you choose, on any drive or folder.

- **Choose any location.** *Workspace* page (or Dashboard → *Manage Workspace*): pick a detected
  drive, or browse to a folder, on an internal disk, external SSD/HDD or removable drive. The config
  is JSON under `%LOCALAPPDATA%`, independent of the install directory — no drive letter is hardcoded.
- **Real space intelligence.** Each operation's requirement is estimated from the actual source size
  plus overhead and a safety margin (not a fixed guess). The Dashboard shows a traffic-light panel
  (green / amber / red / grey) with capacity, available space and workspace usage.
- **Won't start if it won't fit.** Before a build, if the workspace can't host it, WMBE shows the
  drives that can and lets you relocate — it never picks a drive for you.
- **Relocation.** Move the workspace to a new drive: WMBE validates the destination, copies existing
  files, verifies them, updates build-history paths, and keeps the original until you confirm removal.
- **Temp stays off C:.** The child DISM/PowerShell processes have `%TEMP%`/`%TMP%` and
  `-ScratchDirectory` pointed at the workspace, so servicing does not fill the system drive.
- **External-drive safety.** WMBE detects the workspace drive connecting/disconnecting. If it is
  unplugged mid-build, the build stops before committing, the working copy is preserved, and recovery
  guidance is logged — a half-serviced image is never saved.
- **Filesystem checks.** NTFS is recommended; selecting FAT32 warns about its 4 GB file-size limit.
  WMBE never formats a drive and never deletes your files when creating a workspace.

## Roadmap (later)

Later milestones add service start-type changes via the offline SYSTEM hive, bootable-media
generation (needs the WinPE ADK add-on + `oscdimg`), generating recommendations directly from the
offline image, and the future modules in the brief (Custom Mobile Shell, Continuum Manager,
FFU/firmware explorer, RE/Ghidra integration).

---

*Target device profile: Microsoft Lumia 950 XL — ARM64, Snapdragon 810, 3 GB RAM, 32 GB storage,
5.7" AMOLED. WOA hardware support is incomplete; WMBE tracks each component's real state rather than
assuming it works.*
