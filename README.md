# 🎮 PC Controller (v3.1.0 — Revolutionary Edition)

> A sleek, zero-bloat client-server command center to remotely control, monitor, and exchange files seamlessly between your Android phone and Windows PC over Wi-Fi.

[![Android Build & Release](https://github.com/Ayoubvvch/pc-controller/actions/workflows/build-apk.yml/badge.svg)](https://github.com/Ayoubvvch/pc-controller/actions/workflows/build-apk.yml)
[![Latest Release](https://img.shields.io/github/v/release/Ayoubvvch/pc-controller?color=blue&label=Release)](https://github.com/Ayoubvvch/pc-controller/releases)
[![Platform](https://img.shields.io/badge/Platform-Android%20%7C%20Windows-green.svg)](https://github.com/Ayoubvvch/pc-controller)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

---

## 🏗️ Architecture (v3.0.0)

```
┌────────────────────────────────────────┐                     Wi-Fi / LAN                     ┌────────────────────────────────────────┐
│           Android Mobile App           │ ──────────────────────────────────────────────────> │      Windows Server + Glass UI Hub     │
│  • Material 3 Midnight Cyber UI        │                 HTTP/1.1 API (Port 5050)            │  • Python 3 Stdlib HTTP/1.1 Server     │
│  • Live Transfer Progress Cards        │ <────────────────────────────────────────────────── │  • Zero-CMD Glass Toast HUD + Chimes   │
│  • Wireless Trackpad & Unicode Input   │                UDP Discovery (Port 5051)            │  • Invisible ConPTY SSH/SCP Runner     │
│  • Live CPU / RAM / Disk / Battery HUD │                                                     │  • Windows System Tray Companion       │
│  • Dual Engine: Silent SSH + HTTP Sync │ <══════════════════════════════════════════════════ │  • In-Memory CoreAudio (<1ms Vol API)  │
│  • Win+V Pin/Delete & Image Clipboard  │              ConPTY SSH + HTTP Streams              │  • Sleek Glass Pairing Modal           │
└────────────────────────────────────────┘                                                     └────────────────────────────────────────┘
```

---

## ✨ What's Revolutionary in v3.0.0

### 1. 🪟 Zero-CMD Windows Glass Notifications & Studio Chimes (`PCRemoteUI.exe`)
* **No More Black CMD Windows:** File/folder transfers (`PC ➔ Phone`) run invisibly via Windows **ConPTY (`CreatePseudoConsole`)** instead of popping up a Command Prompt console.
* **60fps Layered Glass Toast HUD:** Smoothly slides in at the bottom-right corner without stealing focus (`WS_EX_NOACTIVATE`), showing live percentage bars, `MB/s` speed, ETA, and an interactive **Cancel** button.
* **Incoming Phone ➔ PC Toasts:** Uploads from Android stream live progress into a sleek Windows toast, finishing with **Open File** & **Open Folder** buttons.
* **Synthesized Studio Audio Chimes:** Crisp, built-in harmonic chimes for transfer start, completion, incoming file, clipboard sync, pairing request, and errors — zero external WAV files needed.
* **System Tray Hub:** Dark-themed Windows tray icon with Network Status, Downloads shortcut, Sound/Do-Not-Disturb toggles, Test Notification button, Restart Server, and Log viewer.
* **Sleek Glass Pairing Modal:** Replaces legacy `MessageBoxW` with a modern dark confirmation window.

### 2. 🎯 Live Screen Clicker (2.6x Precision Loupe) + Wireless Trackpad
* **Visual Tap-to-Click (`🎯 Screen Tap`)**: View a live screenshot of all displays (or Monitor 1 / 2), drag 1 finger to aim with a **floating 2.6x Magnifier Loupe** (never blocked by your thumb!), fine-tune ±4px, pinch-to-zoom, and tap **`👆 Click`**, **`2x Click`**, **`Right`**, or **Scroll ▲/▼** with **Auto-Refresh After Click** and manual **`🔄 Refresh`** anytime.
* **Multi-Gesture Touchpad**: Smooth 1-finger relative cursor control with adjustable sensitivity, tap-to-click, double-tap, 2-finger vertical scroll, and 2-finger right-click.
* **Media & Display Controls:** Instant `⏮ Prev`, `⏯ Play/Pause`, `⏭ Next`, Volume, Mute, and `🖥️ Display Off`.
* **Unicode Typing & Shortcuts:** Type directly onto Windows (including Arabic & emojis via Win32 `SendInput`) plus quick keys (`Esc`, `Space`, `Enter`, `Alt+Tab`, `Win+D`, `Ctrl+C/V/Z`, `F11`).

### 3. 📊 Live System Telemetry & Power Hub
* Live header bar & auto-refreshing Dashboard showing **CPU %**, **RAM**, **Disk**, **Battery**, **Active Window**, **Uptime**, and **Active Power Timers** with 1-tap quick Sleep/Shutdown/Lock/Screen Off.

### 4. 📂 Dual-Engine File Explorer & Live Cards
* In-directory live search filter, image preview directly from PC folders, and dual transfer modes (**Silent ConPTY SSH** with automatic **Direct HTTP** fallback — including full folder sync via `/api/files/manifest` and Android 10–15 `MediaStore` support).
* Sequential multi-file upload queue for Share Sheet (`SEND_MULTIPLE`) and live cancelable transfer cards inside the timeline.

### 5. 📋 Enhanced Win+V Clipboard & Persistent Timeline
* Pin/unpin and delete individual clipboard history items, preview & save **PC Clipboard Images** (`Win+Shift+S`), and persistent activity history across app launches.

---

## 📦 Installation

### 📱 Android Phone
Download **`PCRemote-v3.1.0.apk`** from [**GitHub Releases**](https://github.com/Ayoubvvch/pc-controller/releases) and install directly (upgrades seamlessly over v2.x / v3.0.0 with preserved signing key).

### 💻 Windows PC
Download **`pc-controller-server-windows.zip`** from [**GitHub Releases**](https://github.com/Ayoubvvch/pc-controller/releases), extract anywhere, and double-click **`start.bat`** (Python 3.8+ in PATH required; zero pip installs needed; C# helpers are pre-compiled and also auto-compile via Windows `.NET 4.x csc.exe` if cloned via git).
