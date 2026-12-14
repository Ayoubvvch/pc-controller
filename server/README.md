# 💻 PC Controller — Windows Server Package (v3.0.0)

> Lightweight, zero-pip background server + native Windows Glass Notification & System Tray Companion (`PCRemoteUI.exe`) for **PC Remote**.

---

## ⚡ Quick Start

### 1. Requirements
* Windows 10 or Windows 11 (64-bit).
* **Python 3.8+** installed with **"Add python.exe to PATH"** checked.
* **Zero external pip packages** — runs 100% on Python's built-in standard library + native .NET Framework 4.x helpers.

### 2. Running the Server
| Script | What it does |
| :--- | :--- |
| **`start.bat`** | Start the server, 24/7 watchdog, and **System Tray Glass UI** silently in the background. |
| **`stop.bat`** | Cleanly terminate the server, watchdog, and UI tray companion. |
| **`status.bat`** | Check running processes, version health, and local LAN IPs. |
| **`start_server.bat`** | Run `server.py` in a visible debug console window. |
| **`install_autostart.bat`** | Auto-start on Windows boot/logon. |
| **`uninstall_autostart.bat`** | Remove Windows autostart entries. |

---

## ✨ What's New in Server v3.0.0
* **Zero-CMD Silent Transfers + Glass Floating Toast HUD (`PCRemoteUI.exe`)**:
  * Sending files/folders to your phone (`scp` via hidden ConPTY) or receiving uploads from your phone NO LONGER flashes an ugly black CMD window.
  * Smooth 60fps per-pixel alpha-blended dark glass notifications slide in with real-time progress bars, speed (`MB/s`), ETA, Cancel button, **Open File / Open Folder** pills, and synthesized studio chimes.
* **System Tray Hub**: Live status, Downloads shortcut, test notification & sound button, Mute/Do Not Disturb toggles, server restart, and log viewer.
* **In-Memory CoreAudio Engine**: Instant `<1ms` volume & mute adjustments without spawning processes on every slider drag.
* **Live PC Telemetry & Input APIs**: CPU %, RAM, Disk, Battery, Uptime, Wireless Touchpad/Mouse, Unicode Keyboard typing, Media transport keys, Monitor Off, and Direct HTTP Folder Manifest Sync.
