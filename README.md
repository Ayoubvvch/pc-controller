# 🎮 PC Controller (v4.0.2 — Zero-Wakeup Windows Desktop App Revolution)

> A sleek, zero-dependency client-server command center to remotely control, monitor, and exchange files seamlessly between your Android phone and Windows PC over Wi-Fi.

[![Build & Release](https://github.com/Ayoubvvch/pc-controller/actions/workflows/build-apk.yml/badge.svg)](https://github.com/Ayoubvvch/pc-controller/actions/workflows/build-apk.yml)
[![Latest Release](https://img.shields.io/github/v/release/Ayoubvvch/pc-controller?color=blue&label=Release)](https://github.com/Ayoubvvch/pc-controller/releases)
[![Platform](https://img.shields.io/badge/Platform-Android%20%7C%20Windows-green.svg)](https://github.com/Ayoubvvch/pc-controller)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

---

## 🏗️ Architecture (v4.0.0)

```
┌────────────────────────────────────────┐                     Wi-Fi / LAN                     ┌────────────────────────────────────────┐
│           Android Mobile App           │ ──────────────────────────────────────────────────> │     Windows Native Desktop App         │
│  • Material 3 Midnight Cyber UI        │                 HTTP/1.1 API (Port 5050)            │  • Single PCController.exe (Zero Python)│
│  • Live Screen Clicker (2.6x Loupe)    │ <────────────────────────────────────────────────── │  • Dark Obsidian Control Center GUI    │
│  • Wireless Trackpad & Unicode Input   │                UDP Discovery (Port 5051)            │  • 1-Click In-App Auto-Updater         │
│  • Live CPU / RAM / Disk / Battery HUD │                                                     │  • Zero-CMD Glass Toast HUD + Chimes   │
│  • Dual Engine: Silent SSH + HTTP Sync │ <══════════════════════════════════════════════════ │  • Invisible ConPTY SSH/SCP Runner     │
│  • Win+V Pin/Delete & Image Clipboard  │              ConPTY SSH + HTTP Streams              │  • Inno Setup Wizard (PCControllerSetup)│
└────────────────────────────────────────┘                                                     └────────────────────────────────────────┘
```

---

## ✨ What's Revolutionary in v4.0.0

### 1. 💻 Complete Native Windows Desktop Application (`PCControllerSetup.exe` & `PCController.exe`)
* **Zero Python / Zero Dependencies:** No Python installation, no ZIP extraction, no `.bat` scripts, and no background script headaches.
* **Native Windows Installer (`PCControllerSetup.exe`):** Standard setup wizard with Desktop & Start Menu shortcuts, optional Windows Startup launch (`--minimized` silently to System Tray), Windows Firewall port helper, and clean Uninstaller.
* **🔄 1-Click Auto-Updater on Windows (Just Like Android):** Automatically checks GitHub Releases on launch (or anytime via Control Center / Tray), downloads the new release with live progress, and silently upgrades & restarts itself in one click.
* **Dark Obsidian Control Center:**
  * **Overview & Quick Connect:** Copy LAN address, check UDP discovery & Firewall rules, monitor real-time CPU/RAM/Disk/Battery/Volume & cancel active power timers, and inspect live activity logs.
  * **Paired Devices Manager:** View paired mobile devices and revoke bearer tokens cleanly.
  * **Transfers & Storage:** Pick your default downloads/receive folder and track live or completed transfers with **Reveal** / **Cancel** actions.

### 2. 🪟 Zero-CMD Windows Glass Notifications & Studio Chimes
* **No More Black CMD Windows:** File/folder transfers (`PC ➔ Phone`) run invisibly via Windows **ConPTY (`CreatePseudoConsole`)**.
* **60fps Layered Glass Toast HUD:** Smoothly slides in at the bottom-right corner without stealing focus (`WS_EX_NOACTIVATE`), showing live percentage bars, `MB/s` speed, ETA, and interactive **Cancel**, **Open File**, **Open Folder**, and **Update Now** buttons.
* **Synthesized Studio Audio Chimes & Sleek Glass Pairing Modal:** Built-in harmonic audio feedback and modern dark pairing confirmation.

### 3. 🎯 Live Screen Clicker (2.6x Precision Loupe) + Wireless Trackpad
* **Visual Tap-to-Click (`🎯 Screen Tap`)**: View a live screenshot of all displays (or Monitor 1 / 2), drag 1 finger to aim with a **floating 2.6x Magnifier Loupe**, fine-tune ±4px, pinch-to-zoom, and tap **`👆 Click`**, **`2x Click`**, **`Right`**, or **Scroll ▲/▼** with **Auto-Refresh After Click** and manual **`🔄 Refresh`** anytime.
* **Multi-Gesture Touchpad, Media & Display Controls, and Direct Unicode Input.**

### 4. 📊 Live System Telemetry, Dual-Engine File Explorer & Win+V Clipboard
* Live header bar & auto-refreshing Dashboard showing **CPU %**, **RAM**, **Disk**, **Battery**, **Active Window**, **Uptime**, and **Power Timers**, plus **Win+V Pin/Delete & Image Clipboard** and dual **SSH/HTTP** file explorer.

---

## 📦 Installation

### 💻 Windows PC (1-Click Setup)
1. Download **`PCControllerSetup.exe`** from [**GitHub Releases**](https://github.com/Ayoubvvch/pc-controller/releases).
2. Double-click to install (zero Python or external runtime needed — `.NET 4.x` is already built into Windows 10/11).
3. Future updates install inside the app with **one click**!
*(A portable standalone **`PCController.exe`** is also attached in Releases if you prefer no installation.)*

### 📱 Android Phone
Download **`PCRemote-v4.0.2.apk`** from [**GitHub Releases**](https://github.com/Ayoubvvch/pc-controller/releases) and install directly (upgrades seamlessly over v2.x / v3.x / v4.0.x with preserved signing key).
