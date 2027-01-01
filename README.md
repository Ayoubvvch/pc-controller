# 🎮 PC Controller (v6.3.1 — HW Volume Keys Outside App, Media Notification & Safe Swipe)

> Ultra-lightweight, zero-dependency command center to remotely control, monitor, and share files & links seamlessly between your Windows PC and Android phone over **Wi-Fi OR Direct Bluetooth RFCOMM (100% router-free)**.

[![Build & Release](https://github.com/Ayoubvvch/pc-controller/actions/workflows/build-apk.yml/badge.svg)](https://github.com/Ayoubvvch/pc-controller/actions/workflows/build-apk.yml)
[![Latest Release](https://img.shields.io/github/v/release/Ayoubvvch/pc-controller?color=blue&label=Release)](https://github.com/Ayoubvvch/pc-controller/releases)
[![Platform](https://img.shields.io/badge/Platform-Android%20%7C%20Windows-green.svg)](https://github.com/Ayoubvvch/pc-controller)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

---

## 📦 Clean 3-Asset Releases

Every release ships **only 3 clean packages**:

1. **`PCControllerSetup.exe`** — **All-in-One Windows Installer:**
   * Installs `PCController.exe` (~221 KB, zero Python / zero `.NET 8` required).
   * Automatically registers **`PC Controller`** in **Windows 11's native `Share` menu** (powered by an ultra-tiny ~150–250 KB native C++/WinRT MSIX package instead of 38 MB `.NET 8` runtime bloat).
   * Adds Explorer **`Send to Phone`** right-click & `SendTo` shortcuts, configures Windows Firewall (`5050/TCP`, `5051/UDP`), enables silent System Tray autostart, and includes a clean uninstaller + 1-click auto-updater.
2. **`PCController-Portable.zip`** — **Extract & Run Anywhere (~235 KB):**
   * Unzip and run `PCController.exe` directly — zero installation required!
   * Includes optional `Win11-Share\Install-Win11-Share.cmd` (or 1-click **"Enable Win11 Share"** inside the app Control Center) plus **100% automatic in-place updates** (`Auto-Update` toggle inside Settings & Tray).
3. **`PCRemote-v4.11.0.apk`** — **Android App:**
   * Material 3 UI, Live Screen Clicker (`2.6x` Magnifier Loupe + Auto-Refresh), Wireless Trackpad, Win+V Pin/Delete & Image Clipboard Sync, **1-Tap PC Bluetooth Speaker Mode (A2DP Sink w/ auto-restore volume)**, **Smart Wi-Fi ⇄ Bluetooth Auto-Failover & Bluetooth-Only Mode (Zero Router Needed!)**, **Smart Wi-Fi Photo Vault Auto-Backup to Drive `P:`**, **PC Focus Mode (DND) toggle**, and **true background PC ➔ Phone delivery** (via `/api/outbox/wait` long-poll inside `PcBackgroundService`).

---

## 🏗️ Architecture (v4.11.0)

```
┌────────────────────────────────────────┐               Wi-Fi / LAN OR Bluetooth RFCOMM         ┌────────────────────────────────────────┐
│           Android Mobile App           │ ──────────────────────────────────────────────────> │     Windows Native Desktop App         │
│  • Material 3 Midnight Cyber UI        │          HTTP/1.1 API (Port 5050 / BT Mux)          │  • Tiny PCController.exe (zero-dep)    │
│  • Auto / Wi-Fi / Bluetooth Modes      │ <────────────────────────────────────────────────── │  • Win32 AF_BTH RFCOMM + SDP Server    │
│  • Live Screen Clicker (2.6x Loupe)    │                UDP Discovery (Port 5051)            │  • Native C++/WinRT Win11 Share (~115KB│
│  • Wireless Trackpad & Unicode Input   │                                                     │  • Dark Obsidian Control Center GUI    │
│  • Background Outbox (/api/outbox/wait)│ <══════════════════════════════════════════════════ │  • Zero-CMD Glass Toast HUD + Chimes   │
│  • Win+V Pin/Delete & Image Clipboard  │              ConPTY SSH + HTTP Streams              │  • 1-Click Auto-Updater (Setup & Zip)  │
└────────────────────────────────────────┘                                                     └────────────────────────────────────────┘
```

---

### 📸 Persistent Phone Photos Vault (`P:\`)
* **1-Click Drive `P:`** inside the Windows app linked to **any folder you choose** (outside the app directory).
* **Survives Uninstall & Reboots:** Mounted independently via `.vault\mount_vault.vbs` + separate `PhonePhotosVaultDrive` startup entry (plus optional **System-Wide Admin** `DOS Devices` mode). Removing PC Controller **never** deletes your photos or unlinks `P:\`!
* **Smart Google-Photos Organization & Live 2-Way Sync:** Master files sorted by real EXIF date into `Timeline\YYYY\YYYY-MM MMM\`, zero-byte NTFS hard links in `Albums\`, `Videos\`, and `Recent\`, SHA-256 deduplication, and **`P:\Gallery.html`** — offline archive when PC Controller is closed, and live **2-way PC ↔ Phone sync** (add/drop/paste & delete) when running, with zero extra idle phone battery drain.

---

## 🛠️ Quick Start

### 💻 Windows PC
* **Recommended:** Download & run **`PCControllerSetup.exe`** — everything (Desktop App, Windows 11 Share flyout, Explorer `Send to Phone`, Firewall, Autostart) sets itself up cleanly.
* **Portable:** Download **`PCController-Portable.zip`**, extract anywhere, and double-click **`PCController.exe`**.

### 📱 Android Phone
Download and install **`PCRemote-v4.11.0.apk`** from [**GitHub Releases**](https://github.com/Ayoubvvch/pc-controller/releases) (upgrades seamlessly in-place with preserved signing key).
