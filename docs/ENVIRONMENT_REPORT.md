# WMBE — Environment Report

**Windows 11 Mobile Build Engine (WMBE)**
Generated: 2026-12-06
Host inspected: build/engineering workstation (not the target device)

---

## 1. Summary verdict

The machine is **ready to develop and run WMBE 0.1 (Windows Image Analysis Edition)**.
All tooling needed to build the application and to *analyze* Windows 11 ARM64 images
offline is present. One hard constraint — **low free disk space** — will block *actual
image servicing/build* operations until addressed, but does not block building or running
the application itself.

| Area | Status |
|------|--------|
| Build the WMBE application (.NET 8 / WPF) | ✅ Ready |
| Analyze live system (services, processes, packages, drivers) | ✅ Ready |
| Inspect offline Windows images (WIM/ESD via DISM) | ✅ Ready |
| Mount/service offline images | ✅ Tooling ready — ⚠️ needs disk space + elevation |
| Generate bootable installation media | ⚠️ Blocked — `oscdimg` / WinPE add-on missing |
| Native ARM64 driver build/RE work (future) | ✅ Toolchain present |

---

## 2. System

| Property | Value |
|----------|-------|
| OS | Microsoft Windows 11 Pro |
| Build | 10.0.26300 |
| Host architecture | x64 (AMD64) |
| CPU | Intel Core i9-10980HK (8 cores / 16 threads) |
| RAM | 31.87 GB |
| PowerShell | 5.1.26100.9818 (Desktop edition) |

> The host is **x64**. That is correct and expected: WMBE runs on this x64 workstation
> and *services* ARM64 images offline. DISM can read, mount and service ARM64 WIM/ESD
> images from an x64 host. The ARM64 image is never booted here.

### Disk space ⚠️

| Drive | Size | Free |
|-------|------|------|
| C: | 237.5 GB | **10.3 GB** |
| H: | 1863 GB | **7.6 GB** |

**Impact:** A Windows 11 ARM64 ISO is ~5 GB; extracting it, mounting `install.wim`, and
keeping an untouched original plus a working copy typically needs **30–50 GB per build**.
Neither drive currently has that. WMBE is built so the **image workspace is relocatable**
to any drive/path, so when space is freed (or an external/second drive is attached) you
point the workspace there. Building and launching the app needs only ~0.5 GB and works now.

---

## 3. Imaging & deployment toolchain

| Tool | Status | Detail |
|------|--------|--------|
| `Dism.exe` | ✅ | `C:\WINDOWS\system32\Dism.exe`, product version 10.0.26100.8457 |
| `Dism` PowerShell module | ✅ | v3.0 — `Get-WindowsImage`, `Mount-WindowsImage`, `Get-WindowsPackage`, `Get-WindowsDriver`, etc. |
| Windows ADK | ✅ (partial) | Installed; **Deployment Tools** component present |
| WinPE add-on | ❌ | Not installed — needed only for WinPE/recovery media |
| `oscdimg.exe` | ❌ | Not found — needed only to build bootable ISO installation media |

WMBE's image servicing is built on DISM (the `Dism` PowerShell module + `dism.exe`), as the
project spec requires — no re-implementation of Windows image servicing.

---

## 4. Development toolchain

| Tool | Status | Version |
|------|--------|---------|
| .NET SDK | ✅ | **8.0.303** (only SDK installed) |
| .NET WindowsDesktop runtime | ✅ | 8.0.7 (WPF supported) |
| .NET 10 SDK | ❌ | Not installed |
| Visual Studio Build Tools 2022 | ✅ | 17.14.37906.3 |
| MSVC ARM64 cross tools | ✅ | `VC.Tools.ARM64` component present |
| Windows SDK | ✅ | 10.0.26100.0 (+ 14393/15063/16299/17134) |
| Windows Driver Kit (WDK) | ✅ | km libs for 10.0.26100.0 |
| ARM64 kernel-mode libs | ✅ | 10.0.26100.0 (`Lib\...\km\arm64`) |
| Git | ✅ | 2.46.0 |
| Python | ✅ | 3.13.14 |
| Node.js | ✅ | 24.22.1 |

---

## 5. Technology decisions (made independently per project brief)

1. **Target framework: .NET 8 (`net8.0-windows`), not .NET 10.**
   The brief preferred ".NET 10 *if supported by the environment*." It is not installed,
   and the brief also says *do not reinstall/install tools unnecessarily*. .NET 8 is the
   installed LTS with full WindowsDesktop/WPF support. Migrating to .NET 10 later is a
   one-line `<TargetFramework>` change.

2. **UI stack: WPF + MVVM.**
   The brief permits "WPF if it provides better stability and compatibility." WPF on the
   installed .NET 8 WindowsDesktop runtime is the most stable choice and integrates cleanly
   with DISM/PowerShell/native Windows APIs.

3. **DISM integration strategy:** a process-based abstraction over the inbox Windows
   PowerShell `Dism` module (structured JSON results) and `dism.exe`, rather than a heavy
   embedded PowerShell SDK. This uses exactly the tooling verified above.

4. **Persistence:** SQLite via `Microsoft.Data.Sqlite` for project/catalog metadata.

5. **Architecture:** backend engines (`WMBE.Core`) and data layer (`WMBE.Data`) fully
   decoupled from the WPF UI (`WMBE.App`).

---

## 6. Dependencies to install — none required for WMBE 0.1

Everything needed to build and run WMBE 0.1 is already present. The following are deferred
and only needed for *later* milestones (image build → media generation):

- **`oscdimg.exe` / WinPE add-on** — install the *Windows PE add-on for the ADK* when you
  reach bootable-media generation (Milestone 7 output).
- **.NET 10 SDK** — optional; only if/when you decide to retarget.

No tools were installed or reinstalled during this inspection.
