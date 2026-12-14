"""
PC Remote Control Server (v3.0.0 - Revolutionary Edition)
High-speed HTTP/1.1 Server for Remote PC Control via Local Network.
Zero external Python dependencies - Standard Python Library + Native Windows Helpers.
"""

import base64
import ctypes
from ctypes import wintypes
from datetime import datetime, timedelta
import http.server
import json
import os
import platform
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.parse
import urllib.request
import uuid

APP_VERSION = "3.1.0"
PORT = 5050
UI_PORT = 5052
UDP_DISCOVERY_PORT = 5051

BASE_DIR = os.path.dirname(os.path.abspath(__file__))
log_file_path = os.path.join(BASE_DIR, "server.log")

if sys.stdout is None:
    try:
        sys.stdout = open(log_file_path, "a", encoding="utf-8", buffering=1)
    except Exception:
        pass
elif sys.platform == "win32":
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

if sys.stderr is None:
    try:
        sys.stderr = open(log_file_path, "a", encoding="utf-8", buffering=1)
    except Exception:
        pass
elif sys.platform == "win32":
    try:
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

# Media & Custom Automation Config
MPV_PATH = r"C:\Apps\mpv\mpv.exe"
RAIN_VIDEO = r"F:\ZPCController\Rain.mp4"
MESSI_VIDEO = r"F:\ZPCController\Messi.mp4"

UI_EXE = os.path.join(BASE_DIR, "PCRemoteUI.exe")
UI_CS = os.path.join(BASE_DIR, "PCRemoteUI.cs")
VOL_EXE = os.path.join(BASE_DIR, "vol.exe")
VOL_CS = os.path.join(BASE_DIR, "vol.cs")
SCREENSHOT_EXE = os.path.join(BASE_DIR, "screenshot.exe")
SCREENSHOT_CS = os.path.join(BASE_DIR, "screenshot.cs")
SCREENSHOTS_DIR = os.path.join(BASE_DIR, "screenshots")
DOWNLOADS_DIR = os.path.join(os.path.expanduser("~"), "Downloads")

NO_WINDOW_FLAG = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0
DETACHED_FLAG = 0x00000008 if os.name == "nt" else 0

active_sleep_timer = None
active_sleep_details = None
pending_confirmation = None

# ---------------- Native Windows Helper Compiler & UI Bridge ----------------
def find_csc_compiler():
    candidates = [
        r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
        r"C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe",
    ]
    for p in candidates:
        if os.path.exists(p):
            return p
    return None

def ensure_native_helpers():
    """Compiles C# helpers silently if missing or if .cs source is newer than .exe."""
    if os.name != "nt":
        return
    csc = find_csc_compiler()
    if not csc:
        return

    targets = [
        (UI_CS, UI_EXE, ["/nologo", "/target:winexe", "/optimize+", "/platform:anycpu",
                         "/r:System.Windows.Forms.dll", "/r:System.Drawing.dll", "/r:System.Web.Extensions.dll"]),
        (SCREENSHOT_CS, SCREENSHOT_EXE, ["/nologo", "/target:exe", "/optimize+",
                                         "/r:System.Windows.Forms.dll", "/r:System.Drawing.dll"]),
        (VOL_CS, VOL_EXE, ["/nologo", "/target:exe", "/optimize+"]),
    ]
    for cs_path, exe_path, flags in targets:
        if not os.path.exists(cs_path):
            continue
        needs_build = not os.path.exists(exe_path)
        if not needs_build:
            try:
                needs_build = os.path.getmtime(cs_path) > os.path.getmtime(exe_path)
            except Exception:
                needs_build = False
        if needs_build:
            try:
                cmd = [csc] + flags + [f"/out:{exe_path}", cs_path]
                res = subprocess.run(cmd, capture_output=True, text=True, creationflags=NO_WINDOW_FLAG, timeout=25)
                if res.returncode == 0:
                    print(f"[BUILD] Compiled {os.path.basename(exe_path)} successfully.")
                else:
                    print(f"[BUILD] Warning compiling {os.path.basename(cs_path)}: {res.stdout} {res.stderr}")
            except Exception as e:
                print(f"[BUILD] Error compiling {os.path.basename(cs_path)}: {e}")

def is_ui_companion_alive(timeout=0.3):
    try:
        req = urllib.request.Request(f"http://127.0.0.1:{UI_PORT}/ping")
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return resp.status == 200
    except Exception:
        return False

_ui_launch_lock = threading.Lock()

def ensure_ui_companion():
    if os.name != "nt" or not os.path.exists(UI_EXE):
        return False
    if is_ui_companion_alive():
        return True
    with _ui_launch_lock:
        if is_ui_companion_alive():
            return True
        try:
            subprocess.Popen(
                [UI_EXE, "--port", str(PORT), "--ui-port", str(UI_PORT), "--server-dir", BASE_DIR],
                cwd=BASE_DIR,
                creationflags=NO_WINDOW_FLAG | DETACHED_FLAG,
                close_fds=True,
            )
            for _ in range(15):
                time.sleep(0.1)
                if is_ui_companion_alive(0.2):
                    return True
        except Exception as e:
            print(f"[UI] Failed to launch PCRemoteUI.exe: {e}")
    return False

def post_ui_endpoint(path, payload, timeout=0.6):
    if os.name != "nt":
        return None
    try:
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        req = urllib.request.Request(
            f"http://127.0.0.1:{UI_PORT}{path}",
            data=data,
            headers={"Content-Type": "application/json; charset=utf-8"},
            method="POST",
        )
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return json.loads(resp.read().decode("utf-8"))
    except Exception:
        return None

def push_ui_event_async(payload):
    def _worker():
        if not is_ui_companion_alive(0.15):
            ensure_ui_companion()
        post_ui_endpoint("/event", payload, timeout=0.8)
    threading.Thread(target=_worker, daemon=True).start()

def ui_toast(toast_id, title, subtitle="", kind="info", progress=-1, badge="", meta="",
             can_cancel=False, file_path="", folder_path="", duration_ms=4200, sound=""):
    payload = {
        "type": "toast",
        "id": toast_id or uuid.uuid4().hex[:10],
        "kind": kind,
        "title": title,
        "subtitle": subtitle,
        "badge": badge,
        "meta": meta,
        "progress": progress,
        "can_cancel": can_cancel,
        "file_path": file_path,
        "folder_path": folder_path,
        "duration_ms": duration_ms,
        "sound": sound,
    }
    push_ui_event_async(payload)

# ---------------- Network IP Detection ----------------
def get_primary_lan_ip():
    try:
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.settimeout(0.3)
        s.connect(("8.8.8.8", 80))
        ip = s.getsockname()[0]
        s.close()
        if ip and not ip.startswith("127."):
            return ip
    except Exception:
        pass
    return None

def get_local_ips():
    ips = []
    primary = get_primary_lan_ip()
    if primary:
        ips.append(primary)
    try:
        hostname = socket.gethostname()
        for ip in socket.gethostbyname_ex(hostname)[2]:
            if not ip.startswith("127.") and not ip.startswith("169.254.") and ip not in ips:
                ips.append(ip)
    except Exception:
        pass
    return ips

# ---------------- Windows Win32 APIs (Clipboard, Input, Telemetry) ----------------
CF_UNICODETEXT = 13
GMEM_MOVEABLE = 0x0002

if os.name == "nt":
    user32 = ctypes.windll.user32
    kernel32 = ctypes.windll.kernel32
    try:
        user32.SetProcessDPIAware()
    except Exception:
        pass

    user32.OpenClipboard.argtypes = [wintypes.HWND]
    user32.OpenClipboard.restype = wintypes.BOOL
    user32.CloseClipboard.argtypes = []
    user32.CloseClipboard.restype = wintypes.BOOL
    user32.EmptyClipboard.argtypes = []
    user32.EmptyClipboard.restype = wintypes.BOOL
    user32.GetClipboardData.argtypes = [wintypes.UINT]
    user32.GetClipboardData.restype = wintypes.HANDLE
    user32.SetClipboardData.argtypes = [wintypes.UINT, wintypes.HANDLE]
    user32.SetClipboardData.restype = wintypes.HANDLE

    kernel32.GlobalAlloc.argtypes = [wintypes.UINT, ctypes.c_size_t]
    kernel32.GlobalAlloc.restype = wintypes.HGLOBAL
    kernel32.GlobalLock.argtypes = [wintypes.HGLOBAL]
    kernel32.GlobalLock.restype = wintypes.LPVOID
    kernel32.GlobalUnlock.argtypes = [wintypes.HGLOBAL]
    kernel32.GlobalUnlock.restype = wintypes.BOOL
else:
    user32 = None
    kernel32 = None

def open_clipboard_retry(max_retries=10, delay=0.02):
    if not user32:
        return False
    for _ in range(max_retries):
        if user32.OpenClipboard(None):
            return True
        time.sleep(delay)
    return False

def get_win_clipboard():
    if not open_clipboard_retry():
        return None
    try:
        handle = user32.GetClipboardData(CF_UNICODETEXT)
        if not handle:
            return ""
        ptr = kernel32.GlobalLock(handle)
        if not ptr:
            return ""
        try:
            val = ctypes.c_wchar_p(ptr).value
            return val if val is not None else ""
        finally:
            kernel32.GlobalUnlock(handle)
    finally:
        user32.CloseClipboard()

def set_win_clipboard(text):
    if text is None:
        text = ""
    if not open_clipboard_retry():
        return False
    try:
        user32.EmptyClipboard()
        raw = (text + "\0").encode("utf-16le")
        hMem = kernel32.GlobalAlloc(GMEM_MOVEABLE, len(raw))
        if not hMem:
            return False
        ptr = kernel32.GlobalLock(hMem)
        if not ptr:
            return False
        try:
            ctypes.memmove(ptr, raw, len(raw))
        finally:
            kernel32.GlobalUnlock(hMem)
        user32.SetClipboardData(CF_UNICODETEXT, hMem)
        return True
    finally:
        user32.CloseClipboard()

def has_clipboard_image():
    if not user32:
        return False
    try:
        # CF_BITMAP = 2, CF_DIB = 8
        return bool(user32.IsClipboardFormatAvailable(2) or user32.IsClipboardFormatAvailable(8))
    except Exception:
        return False

# ---------------- SendInput Unicode Keyboard & Mouse Controls ----------------
if os.name == "nt":
    ULONG_PTR = ctypes.POINTER(ctypes.c_ulong) if ctypes.sizeof(ctypes.c_void_p) == 4 else ctypes.c_uint64

    class MOUSEINPUT(ctypes.Structure):
        _fields_ = [
            ("dx", wintypes.LONG),
            ("dy", wintypes.LONG),
            ("mouseData", wintypes.DWORD),
            ("dwFlags", wintypes.DWORD),
            ("time", wintypes.DWORD),
            ("dwExtraInfo", ULONG_PTR),
        ]

    class KEYBDINPUT(ctypes.Structure):
        _fields_ = [
            ("wVk", wintypes.WORD),
            ("wScan", wintypes.WORD),
            ("dwFlags", wintypes.DWORD),
            ("time", wintypes.DWORD),
            ("dwExtraInfo", ULONG_PTR),
        ]

    class HARDWAREINPUT(ctypes.Structure):
        _fields_ = [
            ("uMsg", wintypes.DWORD),
            ("wParamL", wintypes.WORD),
            ("wParamH", wintypes.WORD),
        ]

    class _INPUT_UNION(ctypes.Union):
        _fields_ = [("mi", MOUSEINPUT), ("ki", KEYBDINPUT), ("hi", HARDWAREINPUT)]

    class INPUT(ctypes.Structure):
        _fields_ = [("type", wintypes.DWORD), ("union", _INPUT_UNION)]

    class MEMORYSTATUSEX(ctypes.Structure):
        _fields_ = [
            ("dwLength", wintypes.DWORD),
            ("dwMemoryLoad", wintypes.DWORD),
            ("ullTotalPhys", ctypes.c_uint64),
            ("ullAvailPhys", ctypes.c_uint64),
            ("ullTotalPageFile", ctypes.c_uint64),
            ("ullAvailPageFile", ctypes.c_uint64),
            ("ullTotalVirtual", ctypes.c_uint64),
            ("ullAvailVirtual", ctypes.c_uint64),
            ("ullAvailExtendedVirtual", ctypes.c_uint64),
        ]

    class SYSTEM_POWER_STATUS(ctypes.Structure):
        _fields_ = [
            ("ACLineStatus", ctypes.c_byte),
            ("BatteryFlag", ctypes.c_byte),
            ("BatteryLifePercent", ctypes.c_byte),
            ("SystemStatusFlag", ctypes.c_byte),
            ("BatteryLifeTime", wintypes.DWORD),
            ("BatteryFullLifeTime", wintypes.DWORD),
        ]

    class FILETIME(ctypes.Structure):
        _fields_ = [("dwLowDateTime", wintypes.DWORD), ("dwHighDateTime", wintypes.DWORD)]

def _send_vk(vk, key_up=False):
    if not user32:
        return
    flags = 0x0002 if key_up else 0x0000
    user32.keybd_event(vk, 0, flags, 0)

def send_key_combo(*vks):
    for vk in vks:
        _send_vk(vk, False)
    time.sleep(0.02)
    for vk in reversed(vks):
        _send_vk(vk, True)

def send_unicode_text(text):
    if not user32 or not text:
        return
    INPUT_KEYBOARD = 1
    KEYEVENTF_UNICODE = 0x0004
    KEYEVENTF_KEYUP = 0x0002
    events = []
    # Encode to UTF-16LE pairs to handle surrogate pairs (emojis) cleanly
    encoded = text.encode("utf-16-le")
    for i in range(0, len(encoded), 2):
        code_unit = int.from_bytes(encoded[i:i + 2], "little")
        if code_unit == 0x000A:  # newline -> Enter
            for fl in (0, KEYEVENTF_KEYUP):
                inp = INPUT(type=INPUT_KEYBOARD)
                inp.union.ki = KEYBDINPUT(wVk=0x0D, wScan=0, dwFlags=fl, time=0, dwExtraInfo=0)
                events.append(inp)
        else:
            for fl in (KEYEVENTF_UNICODE, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP):
                inp = INPUT(type=INPUT_KEYBOARD)
                inp.union.ki = KEYBDINPUT(wVk=0, wScan=code_unit, dwFlags=fl, time=0, dwExtraInfo=0)
                events.append(inp)
    if events:
        arr = (INPUT * len(events))(*events)
        user32.SendInput(len(events), arr, ctypes.sizeof(INPUT))

SHORTCUT_MAP = {
    "esc": (0x1B,),
    "space": (0x20,),
    "enter": (0x0D,),
    "backspace": (0x08,),
    "tab": (0x09,),
    "delete": (0x2E,),
    "win": (0x5B,),
    "up": (0x26,),
    "down": (0x28,),
    "left": (0x25,),
    "right": (0x27,),
    "f5": (0x74,),
    "f11": (0x7A,),
    "alt_tab": (0x12, 0x09),
    "alt_f4": (0x12, 0x73),
    "win_d": (0x5B, 0x44),
    "ctrl_c": (0x11, 0x43),
    "ctrl_v": (0x11, 0x56),
    "ctrl_x": (0x11, 0x58),
    "ctrl_z": (0x11, 0x5A),
    "ctrl_a": (0x11, 0x41),
    "ctrl_w": (0x11, 0x57),
    "ctrl_t": (0x11, 0x54),
}

def handle_mouse_input(action, dx=0, dy=0, delta=0):
    if not user32:
        return False
    MOUSEEVENTF_MOVE = 0x0001
    MOUSEEVENTF_LEFTDOWN = 0x0002
    MOUSEEVENTF_LEFTUP = 0x0004
    MOUSEEVENTF_RIGHTDOWN = 0x0008
    MOUSEEVENTF_RIGHTUP = 0x0010
    MOUSEEVENTF_MIDDLEDOWN = 0x0020
    MOUSEEVENTF_MIDDLEUP = 0x0040
    MOUSEEVENTF_WHEEL = 0x0800

    if action == "move":
        user32.mouse_event(MOUSEEVENTF_MOVE, int(dx), int(dy), 0, 0)
    elif action == "left_click":
        user32.mouse_event(MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_LEFTUP, 0, 0, 0, 0)
    elif action == "double_click":
        user32.mouse_event(MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_LEFTUP, 0, 0, 0, 0)
        time.sleep(0.04)
        user32.mouse_event(MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_LEFTUP, 0, 0, 0, 0)
    elif action == "right_click":
        user32.mouse_event(MOUSEEVENTF_RIGHTDOWN | MOUSEEVENTF_RIGHTUP, 0, 0, 0, 0)
    elif action == "middle_click":
        user32.mouse_event(MOUSEEVENTF_MIDDLEDOWN | MOUSEEVENTF_MIDDLEUP, 0, 0, 0, 0)
    elif action == "scroll":
        user32.mouse_event(MOUSEEVENTF_WHEEL, 0, 0, int(delta), 0)
    else:
        return False
    return True

LAST_SCREEN_BOUNDS = {}

def click_at_normalized(norm_x, norm_y, action="left_click", screen_target="all", bounds=None, delta=0):
    if not user32:
        return False, None
    b = bounds or LAST_SCREEN_BOUNDS.get(screen_target)
    if not b or len(b) != 4 or b[2] <= 0 or b[3] <= 0:
        # Fallback to virtual screen metrics
        vx = user32.GetSystemMetrics(76)  # SM_XVIRTUALSCREEN
        vy = user32.GetSystemMetrics(77)  # SM_YVIRTUALSCREEN
        vw = user32.GetSystemMetrics(78) or 1920  # SM_CXVIRTUALSCREEN
        vh = user32.GetSystemMetrics(79) or 1080  # SM_CYVIRTUALSCREEN
        b = [vx, vy, vw, vh]

    nx = max(0.0, min(1.0, float(norm_x)))
    ny = max(0.0, min(1.0, float(norm_y)))
    abs_x = int(round(b[0] + nx * (b[2] - 1)))
    abs_y = int(round(b[1] + ny * (b[3] - 1)))

    user32.SetCursorPos(abs_x, abs_y)
    time.sleep(0.018)

    if action in ("move", "hover"):
        return True, (abs_x, abs_y)
    if action == "scroll_up":
        return handle_mouse_input("scroll", delta=abs(int(delta)) or 240), (abs_x, abs_y)
    if action == "scroll_down":
        return handle_mouse_input("scroll", delta=-(abs(int(delta)) or 240)), (abs_x, abs_y)
    ok = handle_mouse_input(action, delta=delta)
    return ok, (abs_x, abs_y)

def turn_monitors_off():
    if user32:
        # WM_SYSCOMMAND = 0x0112, SC_MONITORPOWER = 0xF170, 2 = Off
        user32.PostMessageW(0xFFFF, 0x0112, 0xF170, 2)

# ---------------- Background CPU Sampler & System Telemetry ----------------
_cached_cpu_percent = 0.0

def _cpu_sampler_loop():
    global _cached_cpu_percent
    if os.name != "nt" or not kernel32:
        return

    def ft_to_int(ft):
        return (ft.dwHighDateTime << 32) | ft.dwLowDateTime

    prev_idle = prev_kern = prev_user = 0
    while True:
        try:
            idle, kern, user = FILETIME(), FILETIME(), FILETIME()
            if kernel32.GetSystemTimes(ctypes.byref(idle), ctypes.byref(kern), ctypes.byref(user)):
                i_now = ft_to_int(idle)
                k_now = ft_to_int(kern)
                u_now = ft_to_int(user)
                if prev_kern > 0:
                    di = i_now - prev_idle
                    dk = k_now - prev_kern
                    du = u_now - prev_user
                    total = dk + du
                    if total > 0:
                        _cached_cpu_percent = round(max(0.0, min(100.0, ((total - di) / total) * 100.0)), 1)
                prev_idle, prev_kern, prev_user = i_now, k_now, u_now
        except Exception:
            pass
        time.sleep(1.5)

if os.name == "nt":
    threading.Thread(target=_cpu_sampler_loop, daemon=True, name="CpuSampler").start()

def get_foreground_window_title():
    if not user32:
        return ""
    try:
        hwnd = user32.GetForegroundWindow()
        if not hwnd:
            return ""
        length = user32.GetWindowTextLengthW(hwnd)
        if length <= 0:
            return ""
        buf = ctypes.create_unicode_buffer(length + 1)
        user32.GetWindowTextW(hwnd, buf, length + 1)
        return buf.value.strip()
    except Exception:
        return ""

def get_system_stats():
    hostname = platform.node() or socket.gethostname()
    os_str = f"{platform.system()} {platform.release()}"
    ips = get_local_ips()

    ram_total_gb = 0.0
    ram_used_gb = 0.0
    ram_percent = 0
    uptime_sec = 0
    battery = None

    if os.name == "nt" and kernel32:
        try:
            ms = MEMORYSTATUSEX()
            ms.dwLength = ctypes.sizeof(MEMORYSTATUSEX)
            if kernel32.GlobalMemoryStatusEx(ctypes.byref(ms)):
                ram_total_gb = round(ms.ullTotalPhys / (1024 ** 3), 1)
                ram_used_gb = round((ms.ullTotalPhys - ms.ullAvailPhys) / (1024 ** 3), 1)
                ram_percent = int(ms.dwMemoryLoad)
        except Exception:
            pass

        try:
            uptime_sec = int(kernel32.GetTickCount64() / 1000)
        except Exception:
            pass

        try:
            sps = SYSTEM_POWER_STATUS()
            if kernel32.GetSystemPowerStatus(ctypes.byref(sps)):
                if sps.BatteryFlag != 128 and sps.BatteryLifePercent <= 100:
                    battery = {
                        "percent": int(sps.BatteryLifePercent),
                        "plugged": sps.ACLineStatus == 1,
                    }
        except Exception:
            pass

    disk_total_gb = 0.0
    disk_free_gb = 0.0
    disk_percent = 0
    try:
        sys_drive = os.path.splitdrive(os.path.expanduser("~"))[0] + "\\" if os.name == "nt" else "/"
        usage = shutil.disk_usage(sys_drive)
        disk_total_gb = round(usage.total / (1024 ** 3), 1)
        disk_free_gb = round(usage.free / (1024 ** 3), 1)
        disk_percent = int(((usage.total - usage.free) / usage.total) * 100) if usage.total > 0 else 0
    except Exception:
        pass

    audio = get_system_audio_state()
    power_timer = get_active_power_status()
    active_transfers = get_active_transfer_count()

    return {
        "status": "success",
        "version": APP_VERSION,
        "hostname": hostname,
        "os": os_str,
        "ips": ips,
        "primary_ip": ips[0] if ips else "127.0.0.1",
        "local_time": datetime.now().strftime("%Y-%m-%d %I:%M:%S %p"),
        "uptime_sec": uptime_sec,
        "uptime_human": format_duration(uptime_sec) if uptime_sec > 0 else "Unknown",
        "cpu_percent": _cached_cpu_percent,
        "ram_used_gb": ram_used_gb,
        "ram_total_gb": ram_total_gb,
        "ram_percent": ram_percent,
        "disk_free_gb": disk_free_gb,
        "disk_total_gb": disk_total_gb,
        "disk_percent": disk_percent,
        "battery": battery,
        "volume": audio["volume"],
        "muted": audio["muted"],
        "active_window": get_foreground_window_title(),
        "power_timer": power_timer,
        "active_transfers": active_transfers,
        "ui_companion": is_ui_companion_alive(0.15),
    }

# ---------------- Clipboard History Manager ----------------
CLIPBOARD_HISTORY_FILE = os.path.join(BASE_DIR, "clipboard_history.json")
clipboard_history = []
clipboard_history_lock = threading.Lock()

def load_clipboard_history():
    global clipboard_history
    if os.path.exists(CLIPBOARD_HISTORY_FILE):
        try:
            with open(CLIPBOARD_HISTORY_FILE, "r", encoding="utf-8") as f:
                data = json.load(f)
                if isinstance(data, list):
                    for it in data:
                        if "id" not in it:
                            it["id"] = uuid.uuid4().hex[:10]
                        if "pinned" not in it:
                            it["pinned"] = False
                    clipboard_history = data
        except Exception:
            clipboard_history = []

def save_clipboard_history():
    try:
        with open(CLIPBOARD_HISTORY_FILE, "w", encoding="utf-8") as f:
            json.dump(clipboard_history[:60], f, ensure_ascii=False, indent=2)
    except Exception:
        pass

def _sort_clipboard_history():
    pinned = [it for it in clipboard_history if it.get("pinned")]
    unpinned = [it for it in clipboard_history if not it.get("pinned")]
    clipboard_history[:] = (pinned + unpinned)[:60]

def add_clipboard_history_item(text):
    global clipboard_history
    if not text or not text.strip():
        return
    with clipboard_history_lock:
        existing_pin = False
        existing_id = uuid.uuid4().hex[:10]
        filtered = []
        for item in clipboard_history:
            if item.get("text") == text:
                existing_pin = bool(item.get("pinned", False))
                existing_id = item.get("id") or existing_id
            else:
                filtered.append(item)
        clipboard_history = filtered
        item = {
            "id": existing_id,
            "text": text,
            "time": time.strftime("%I:%M %p"),
            "timestamp": time.time(),
            "len": len(text),
            "pinned": existing_pin,
        }
        clipboard_history.insert(0, item)
        _sort_clipboard_history()
        save_clipboard_history()

load_clipboard_history()

clipboard_lock = threading.Lock()
clipboard_cond = threading.Condition(clipboard_lock)
current_clipboard_text = ""
clipboard_version = 1

def win_clipboard_watcher():
    global current_clipboard_text, clipboard_version
    try:
        init_txt = get_win_clipboard()
        if init_txt:
            current_clipboard_text = init_txt
            add_clipboard_history_item(init_txt)
    except Exception:
        pass

    while True:
        try:
            time.sleep(0.4)
            txt = get_win_clipboard()
            if txt is not None and txt != current_clipboard_text:
                with clipboard_cond:
                    current_clipboard_text = txt
                    clipboard_version += 1
                    clipboard_cond.notify_all()
                if txt.strip():
                    add_clipboard_history_item(txt)
                preview = txt[:35].replace("\n", " ").strip()
                print(f"[CLIPBOARD] Windows clipboard updated (v{clipboard_version}, len={len(txt)}): '{preview}'")
        except Exception:
            pass

threading.Thread(target=win_clipboard_watcher, daemon=True).start()

# ---------------- Transfer Jobs Registry ----------------
TRANSFER_JOBS = {}
TRANSFER_JOBS_LOCK = threading.Lock()

def create_transfer_job(direction, name, size_str="", dest="", total_bytes=0, is_folder=False):
    job_id = uuid.uuid4().hex[:12]
    job = {
        "job_id": job_id,
        "direction": direction,  # ssh_out, http_out, upload_in
        "name": name,
        "size_str": size_str,
        "dest": dest,
        "total_bytes": total_bytes,
        "bytes_done": 0,
        "progress": 0,
        "speed": "",
        "eta": "",
        "status": "running",
        "message": "Starting...",
        "is_folder": is_folder,
        "cancelled": False,
        "created_at": time.time(),
        "updated_at": time.time(),
    }
    with TRANSFER_JOBS_LOCK:
        TRANSFER_JOBS[job_id] = job
        if len(TRANSFER_JOBS) > 30:
            oldest = sorted(TRANSFER_JOBS.keys(), key=lambda k: TRANSFER_JOBS[k]["created_at"])
            for k in oldest[:-30]:
                if TRANSFER_JOBS[k]["status"] != "running":
                    del TRANSFER_JOBS[k]
    return job_id

def update_transfer_job(job_id, **kwargs):
    with TRANSFER_JOBS_LOCK:
        job = TRANSFER_JOBS.get(job_id)
        if not job:
            return None
        for k, v in kwargs.items():
            job[k] = v
        job["updated_at"] = time.time()
        return dict(job)

def is_transfer_cancelled(job_id):
    with TRANSFER_JOBS_LOCK:
        job = TRANSFER_JOBS.get(job_id)
        return bool(job and job.get("cancelled"))

def cancel_transfer_job(job_id):
    with TRANSFER_JOBS_LOCK:
        job = TRANSFER_JOBS.get(job_id)
        if job:
            job["cancelled"] = True
            job["status"] = "cancelled"
            job["message"] = "Cancelled by user"
            job["updated_at"] = time.time()
    push_ui_event_async({"type": "cancel_job", "job_id": job_id})

def get_active_transfer_count():
    with TRANSFER_JOBS_LOCK:
        return sum(1 for j in TRANSFER_JOBS.values() if j.get("status") == "running")

# ---------------- Media & Power Helpers ----------------
def kill_mpv():
    try:
        subprocess.run(["taskkill", "/f", "/im", "mpv.exe"], capture_output=True, creationflags=NO_WINDOW_FLAG)
        subprocess.run(["taskkill", "/f", "/im", "mpv.com"], capture_output=True, creationflags=NO_WINDOW_FLAG)
    except Exception:
        pass

def parse_duration_seconds(duration_str, default_sec=15 * 60):
    s = duration_str.strip().lower()
    for prefix in ["after", "in", "بعد", "خلال", "في"]:
        if s.startswith(prefix + " "):
            s = s[len(prefix):].strip()
    if not s:
        return default_sec
    if s in ["ساعة", "ساعه", "1 ساعة", "hour", "1 hour", "1h"]:
        return 3600
    if s in ["ساعتين", "ساعتان", "2 hours", "2h"]:
        return 7200
    if s in ["نصف ساعة", "نص ساعة", "نصف ساعه", "نص ساعه", "half hour", "30min", "30m"]:
        return 1800
    if s in ["ثلث ساعة", "ثلث ساعه", "20min", "20m"]:
        return 1200
    if s in ["ربع ساعة", "ربع ساعه", "15min", "15m"]:
        return 900

    m = re.match(r"^([\d\.]+)\s*(h|hr|hours?|m|min|minutes?|s|sec|seconds?|دقيقة|دقائق|ساعة|ساعات|ثانية|ثواني)?$", s)
    if m:
        val = float(m.group(1))
        unit = (m.group(2) or "m").lower()
        if unit in ["h", "hr", "hour", "hours", "ساعة", "ساعات"]:
            return int(val * 3600)
        elif unit in ["s", "sec", "second", "seconds", "ثانية", "ثواني"]:
            return int(val)
        else:
            return int(val * 60)
    return default_sec

def format_duration(seconds):
    if seconds >= 3600:
        hrs = seconds / 3600
        return f"{hrs:.1f} hours" if hrs % 1 != 0 else ("1 hour" if int(hrs) == 1 else f"{int(hrs)} hours")
    elif seconds >= 60:
        mins = seconds // 60
        rem_sec = seconds % 60
        if rem_sec > 0:
            return f"{mins} min {rem_sec} sec"
        return f"{mins} minutes" if mins > 1 else "1 minute"
    else:
        return f"{seconds} seconds"

# ---------------- Absolute Persistent Power Scheduler ----------------
POWER_STATE_FILE = os.path.join(BASE_DIR, "power_timer.json")
active_power_thread = None
active_power_cancel_event = threading.Event()

def execute_system_power(action):
    global active_sleep_details
    kill_mpv()
    print(f"[POWER] Executing forced power action: {action}")
    if os.path.exists(POWER_STATE_FILE):
        try:
            os.remove(POWER_STATE_FILE)
        except Exception:
            pass
    active_sleep_details = None

    try:
        if user32:
            user32.keybd_event(0xB3, 0, 0, 0)
            user32.keybd_event(0xB3, 0, 2, 0)
    except Exception:
        pass

    try:
        subprocess.run(["schtasks", "/Delete", "/TN", "PCRemote_OneShotPower", "/F"],
                       capture_output=True, creationflags=NO_WINDOW_FLAG)
    except Exception:
        pass

    if action == "shutdown":
        subprocess.run(["shutdown", "/s", "/f", "/t", "0", "/c", "PC Remote Absolute Shutdown"], creationflags=NO_WINDOW_FLAG)
    elif action == "restart":
        subprocess.run(["shutdown", "/r", "/f", "/t", "0", "/c", "PC Remote Absolute Restart"], creationflags=NO_WINDOW_FLAG)
    elif action == "hibernate":
        subprocess.run(["shutdown", "/h"], creationflags=NO_WINDOW_FLAG)
    elif action == "sleep":
        try:
            ctypes.windll.powrprof.SetSuspendState(0, 1, 0)
        except Exception:
            pass
        ps_cmd = (
            "Add-Type -AssemblyName System.Windows.Forms; "
            "[System.Windows.Forms.Application]::SetSuspendState([System.Windows.Forms.PowerState]::Suspend, $true, $false)"
        )
        subprocess.run(["powershell", "-NoProfile", "-Command", ps_cmd], creationflags=NO_WINDOW_FLAG)

def schedule_power_timer(action, seconds, human_text):
    global active_power_thread, active_power_cancel_event, active_sleep_details
    cancel_power_timer()
    target_epoch = time.time() + seconds
    active_power_cancel_event.clear()

    state = {
        "action": action,
        "seconds": seconds,
        "target_epoch": target_epoch,
        "created_epoch": time.time(),
        "human_text": human_text,
        "created_at": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
    }
    try:
        with open(POWER_STATE_FILE, "w", encoding="utf-8") as f:
            json.dump(state, f, ensure_ascii=False, indent=2)
    except Exception as e:
        print(f"[POWER] Error saving power state: {e}")

    active_sleep_details = state

    if action == "shutdown":
        subprocess.run(["shutdown", "/s", "/f", "/t", str(seconds), "/c", f"Scheduled Shutdown in {human_text}"],
                       creationflags=NO_WINDOW_FLAG)
    elif action == "restart":
        subprocess.run(["shutdown", "/r", "/f", "/t", str(seconds), "/c", f"Scheduled Restart in {human_text}"],
                       creationflags=NO_WINDOW_FLAG)
    elif action in ["sleep", "hibernate"]:
        try:
            target_dt = datetime.now() + timedelta(seconds=seconds)
            st_time = target_dt.strftime("%H:%M:%S")
            sd_date = target_dt.strftime("%d/%m/%Y")
            if action == "sleep":
                tr_cmd = 'powershell -NoProfile -Command "Add-Type -AssemblyName System.Windows.Forms; [System.Windows.Forms.Application]::SetSuspendState([System.Windows.Forms.PowerState]::Suspend, $true, $false)"'
            else:
                tr_cmd = "shutdown /h"
            subprocess.run(
                ["schtasks", "/Create", "/TN", "PCRemote_OneShotPower", "/TR", tr_cmd,
                 "/SC", "ONCE", "/ST", st_time, "/SD", sd_date, "/F"],
                creationflags=NO_WINDOW_FLAG, capture_output=True
            )
        except Exception:
            pass

    def countdown_worker():
        while not active_power_cancel_event.is_set():
            remaining = target_epoch - time.time()
            if remaining <= 0:
                execute_system_power(action)
                break
            time.sleep(min(remaining, 1.0))

    active_power_thread = threading.Thread(target=countdown_worker, daemon=True, name=f"Power-{action}")
    active_power_thread.start()
    ui_toast(
        f"power_{action}",
        f"{action.title()} Scheduled",
        f"PC will {action} in {human_text}",
        kind="warning",
        badge=human_text,
        duration_ms=4000,
        sound="clip",
    )

def cancel_power_timer():
    global active_power_cancel_event, active_sleep_details
    active_power_cancel_event.set()
    try:
        subprocess.run(["shutdown", "/a"], capture_output=True, creationflags=NO_WINDOW_FLAG)
    except Exception:
        pass
    try:
        subprocess.run(["schtasks", "/Delete", "/TN", "PCRemote_OneShotPower", "/F"],
                       capture_output=True, creationflags=NO_WINDOW_FLAG)
    except Exception:
        pass
    if os.path.exists(POWER_STATE_FILE):
        try:
            os.remove(POWER_STATE_FILE)
        except Exception:
            pass
    had_timer = active_sleep_details is not None
    active_sleep_details = None
    kill_mpv()
    return had_timer

def get_active_power_status():
    global active_sleep_details
    if os.path.exists(POWER_STATE_FILE):
        try:
            with open(POWER_STATE_FILE, "r", encoding="utf-8") as f:
                state = json.load(f)
            remaining = int(state.get("target_epoch", 0) - time.time())
            if remaining > 0:
                state["remaining_seconds"] = remaining
                state["remaining_human"] = format_duration(remaining)
                active_sleep_details = state
                return state
        except Exception:
            pass
    return None

def init_power_scheduler():
    global active_power_thread, active_power_cancel_event, active_sleep_details
    if os.path.exists(POWER_STATE_FILE):
        try:
            with open(POWER_STATE_FILE, "r", encoding="utf-8") as f:
                state = json.load(f)
            target_epoch = state.get("target_epoch", 0)
            created_epoch = state.get("created_epoch", 0)
            action = state.get("action", "sleep")
            remaining = target_epoch - time.time()

            try:
                uptime_sec = ctypes.windll.kernel32.GetTickCount64() / 1000.0
                boot_epoch = time.time() - uptime_sec
            except Exception:
                boot_epoch = 0

            if remaining <= 0:
                print(f"[POWER] Discarding expired {action} timer.")
                try:
                    os.remove(POWER_STATE_FILE)
                except Exception:
                    pass
                active_sleep_details = None
                return

            if action in ["shutdown", "restart", "hibernate"] and created_epoch > 0 and created_epoch < boot_epoch:
                print(f"[POWER] Discarding stale {action} timer from previous boot.")
                try:
                    os.remove(POWER_STATE_FILE)
                except Exception:
                    pass
                active_sleep_details = None
                return

            print(f"[POWER] Resuming active {action} timer ({int(remaining)}s left)...")
            active_sleep_details = state
            active_power_cancel_event.clear()

            def resume_worker():
                while not active_power_cancel_event.is_set():
                    rem = target_epoch - time.time()
                    if rem <= 0:
                        execute_system_power(action)
                        break
                    time.sleep(min(rem, 1.0))

            active_power_thread = threading.Thread(target=resume_worker, daemon=True, name="PowerResume")
            active_power_thread.start()
        except Exception as e:
            print(f"[POWER] Error restoring power scheduler: {e}")

# ---------------- In-Memory + Fallback CoreAudio Volume Control ----------------
def get_system_audio_state():
    res = post_ui_endpoint("/audio", {}, timeout=0.25)
    if res and "volume" in res:
        return {"volume": int(res["volume"]), "muted": bool(res.get("muted", False))}
    try:
        if os.path.exists(VOL_EXE):
            out = subprocess.run([VOL_EXE], capture_output=True, text=True, creationflags=NO_WINDOW_FLAG).stdout.strip()
            if out.startswith("GET:"):
                return {"volume": int(out.replace("GET:", "").strip()), "muted": False}
    except Exception:
        pass
    return {"volume": 50, "muted": False}

def set_system_volume(level):
    val = max(0, min(100, int(level)))
    res = post_ui_endpoint("/audio", {"volume": val}, timeout=0.25)
    if res and res.get("status") == "ok":
        return val
    try:
        if os.path.exists(VOL_EXE):
            subprocess.run([VOL_EXE, str(val)], capture_output=True, text=True, creationflags=NO_WINDOW_FLAG)
            return val
    except Exception:
        pass
    return None

def get_system_volume():
    return str(get_system_audio_state()["volume"])

def toggle_system_mute():
    res = post_ui_endpoint("/audio", {"mute": True}, timeout=0.25)
    if res and res.get("status") == "ok":
        return bool(res.get("muted", False))
    try:
        if os.path.exists(VOL_EXE):
            out = subprocess.run([VOL_EXE, "mute"], capture_output=True, text=True, creationflags=NO_WINDOW_FLAG).stdout.strip()
            return "MUTED:True" in out
    except Exception:
        pass
    return None

def format_size(num_bytes):
    if num_bytes >= 1024 * 1024 * 1024:
        return f"{num_bytes / (1024 * 1024 * 1024):.2f} GB"
    elif num_bytes >= 1024 * 1024:
        return f"{num_bytes / (1024 * 1024):.1f} MB"
    elif num_bytes >= 1024:
        return f"{num_bytes / 1024:.1f} KB"
    else:
        return f"{num_bytes} B"

# ---------------- Universal Video Looper ----------------
LAST_LOOP_FILE = os.path.join(BASE_DIR, "last_loop_video.txt")

def get_last_loop_video():
    try:
        if os.path.exists(LAST_LOOP_FILE):
            with open(LAST_LOOP_FILE, "r", encoding="utf-8") as f:
                p = f.read().strip()
                if p and os.path.exists(p):
                    return p
    except Exception:
        pass
    if os.path.exists(MESSI_VIDEO):
        return MESSI_VIDEO
    return None

def set_last_loop_video(path):
    try:
        with open(LAST_LOOP_FILE, "w", encoding="utf-8") as f:
            f.write(path)
    except Exception:
        pass

def minimize_all_windows():
    try:
        if user32:
            user32.keybd_event(0x5B, 0, 0, 0)
            user32.keybd_event(0x4D, 0, 0, 0)
            user32.keybd_event(0x4D, 0, 2, 0)
            user32.keybd_event(0x5B, 0, 2, 0)
    except Exception:
        pass
    try:
        subprocess.run(["powershell", "-NoProfile", "-Command",
                        "(New-Object -ComObject Shell.Application).MinimizeAll()"],
                       capture_output=True, creationflags=NO_WINDOW_FLAG)
    except Exception:
        pass

def pin_mpv_to_foreground():
    def worker():
        if not user32:
            return
        for _ in range(12):
            time.sleep(0.15)
            hwnd = user32.FindWindowW("mpv", None)
            if hwnd:
                try:
                    user32.ShowWindow(hwnd, 3)
                    user32.SetForegroundWindow(hwnd)
                    user32.SetWindowPos(hwnd, -1, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0040)
                except Exception:
                    pass
                break
    threading.Thread(target=worker, daemon=True).start()

def play_video_loop(video_path):
    if not video_path or not str(video_path).strip():
        return {"status": "error", "message": "❌ No video file specified."}

    raw = str(video_path).strip().strip('"').strip("'")
    target_video = raw
    if not os.path.exists(target_video):
        for cand_dir in [DOWNLOADS_DIR, r"F:\ZPCController", BASE_DIR, os.path.join(os.path.expanduser("~"), "Videos")]:
            cand = os.path.join(cand_dir, raw)
            if os.path.exists(cand):
                target_video = cand
                break
        else:
            return {"status": "error", "message": f"❌ Video file not found: {raw}"}

    mpv_exec = MPV_PATH if os.path.exists(MPV_PATH) else "mpv"
    kill_mpv()
    minimize_all_windows()
    set_system_volume(16)

    try:
        mpv_args = [mpv_exec, "--fs", "--ontop", "--ontop-level=system", "--focus-on=all",
                    "--no-border", "--loop-file=inf", target_video]
        subprocess.Popen(mpv_args, creationflags=NO_WINDOW_FLAG)
        pin_mpv_to_foreground()
        set_last_loop_video(target_video)
        fname = os.path.basename(target_video)
        return {
            "status": "success",
            "message": f"🎬 Playing '{fname}' in topmost looping fullscreen mode at 16% volume! 🔥\n💡 Send 'stop' or 'close' to exit."
        }
    except Exception as ex:
        return {"status": "error", "message": f"❌ Failed to launch video player: {str(ex)}"}

# ---------------- Screenshot & File Explorer ----------------
def _parse_screenshot_stdout(stdout_text, screen_target):
    bounds = None
    cursor = None
    try:
        line = (stdout_text or "").strip().splitlines()[-1]
        if line.startswith("OK:"):
            parts = line.split("|")
            if len(parts) >= 2:
                b = [int(v) for v in parts[1].split(",")]
                if len(b) == 4:
                    bounds = b
                    LAST_SCREEN_BOUNDS[screen_target] = b
            if len(parts) >= 3:
                c = [int(v) for v in parts[2].split(",")]
                if len(c) == 2:
                    cursor = c
    except Exception:
        pass
    return bounds, cursor

def capture_screen_frame(screen_target="all", quality=68):
    if not os.path.exists(SCREENSHOT_EXE):
        return None, None, None, "screenshot.exe not found"
    tmp_path = os.path.join(tempfile.gettempdir(), f"pc_live_{uuid.uuid4().hex[:10]}.jpg")
    try:
        res = subprocess.run(
            [SCREENSHOT_EXE, tmp_path, screen_target, str(int(quality))],
            capture_output=True, text=True, creationflags=NO_WINDOW_FLAG, timeout=8
        )
        if res.returncode == 0 and os.path.exists(tmp_path):
            bounds, cursor = _parse_screenshot_stdout(res.stdout, screen_target)
            with open(tmp_path, "rb") as f:
                data = f.read()
            return data, bounds, cursor, None
        return None, None, None, (res.stderr.strip() or res.stdout.strip() or "Capture failed")
    except Exception as e:
        return None, None, None, str(e)
    finally:
        if os.path.exists(tmp_path):
            try:
                os.remove(tmp_path)
            except Exception:
                pass

def take_screenshot(screen_target="all"):
    try:
        os.makedirs(SCREENSHOTS_DIR, exist_ok=True)
        filename = f"ss_{int(time.time())}.jpg"
        filepath = os.path.join(SCREENSHOTS_DIR, filename)
        if not os.path.exists(SCREENSHOT_EXE):
            return {"status": "error", "message": "❌ Screenshot utility (screenshot.exe) not found."}

        res = subprocess.run([SCREENSHOT_EXE, filepath, screen_target],
                             capture_output=True, text=True, creationflags=NO_WINDOW_FLAG)
        if res.returncode == 0 and os.path.exists(filepath):
            bounds, cursor = _parse_screenshot_stdout(res.stdout, screen_target)
            try:
                files = [os.path.join(SCREENSHOTS_DIR, f) for f in os.listdir(SCREENSHOTS_DIR)
                         if f.startswith("ss_") and f.endswith(".jpg")]
                files.sort(key=os.path.getmtime)
                for old_file in files[:-8]:
                    try:
                        os.remove(old_file)
                    except Exception:
                        pass
            except Exception:
                pass
            file_size = os.path.getsize(filepath)
            screen_desc = "All Displays" if screen_target == "all" else f"Display {screen_target}"
            return {
                "status": "success",
                "type": "image",
                "image_url": f"/screenshot/{filename}",
                "filename": filename,
                "bounds": bounds,
                "cursor": cursor,
                "screen": screen_target,
                "message": f"📸 Screenshot captured from {screen_desc} ({format_size(file_size)})"
            }
        err_msg = res.stderr.strip() or res.stdout.strip() or "Unknown failure"
        return {"status": "error", "message": f"❌ Could not capture screenshot: {err_msg}"}
    except Exception as e:
        return {"status": "error", "message": f"❌ Error during screen capture: {str(e)}"}

def is_drive_root(path):
    if not path or not str(path).strip():
        return True
    norm = os.path.normpath(str(path)).rstrip("\\/")
    return (len(norm) <= 2 and norm.endswith(":")) or norm in ["\\", "/"]

def check_folder_size_safe(folder_path, max_scan_bytes=524288000, max_scan_files=20000):
    if not folder_path or not os.path.exists(folder_path):
        return {"status": "error", "message": "Path does not exist"}
    if not os.path.isdir(folder_path):
        return {"status": "error", "message": "Path is not a folder"}
    if is_drive_root(folder_path):
        return {"status": "error", "is_drive": True, "message": "❌ Transferring an entire drive root is not allowed."}

    total_size = 0
    file_count = 0
    is_large = False
    try:
        for root, dirs, files in os.walk(folder_path, followlinks=False):
            dirs[:] = [d for d in dirs if not d.startswith("$") and d not in ["System Volume Information", "$RECYCLE.BIN"]]
            for f in files:
                if f.startswith("$"):
                    continue
                file_full = os.path.join(root, f)
                try:
                    if not os.path.islink(file_full):
                        total_size += os.path.getsize(file_full)
                        file_count += 1
                        if total_size >= max_scan_bytes:
                            is_large = True
                            break
                except (OSError, PermissionError):
                    pass
            if is_large or file_count >= max_scan_files:
                is_large = True
                break
    except Exception as e:
        print(f"[FOLDER_SIZE] Error scanning {folder_path}: {e}")

    folder_name = os.path.basename(os.path.normpath(folder_path)) or "Folder"
    size_str = format_size(total_size)
    if is_large:
        size_str = f"> {size_str}"

    return {
        "status": "success",
        "name": folder_name,
        "path": folder_path,
        "size_bytes": total_size,
        "size_str": size_str,
        "is_large": is_large,
        "is_drive": False,
        "file_count": file_count,
    }

def build_folder_manifest(folder_path, max_files=5000):
    if not folder_path or not os.path.isdir(folder_path) or is_drive_root(folder_path):
        return {"status": "error", "message": "Invalid or restricted folder path"}
    base = os.path.abspath(folder_path)
    folder_name = os.path.basename(base) or "Folder"
    items = []
    total_bytes = 0
    try:
        for root, dirs, files in os.walk(base, followlinks=False):
            dirs[:] = [d for d in dirs if not d.startswith("$") and d not in ["System Volume Information", "$RECYCLE.BIN"]]
            for f in files:
                if f.startswith("$"):
                    continue
                full = os.path.join(root, f)
                try:
                    if not os.path.islink(full):
                        sz = os.path.getsize(full)
                        rel = os.path.relpath(full, base).replace("\\", "/")
                        items.append({"rel_path": rel, "path": full, "size": sz})
                        total_bytes += sz
                        if len(items) >= max_files:
                            break
                except (OSError, PermissionError):
                    pass
            if len(items) >= max_files:
                break
    except Exception as e:
        return {"status": "error", "message": str(e)}

    return {
        "status": "success",
        "folder_name": folder_name,
        "total_bytes": total_bytes,
        "size_str": format_size(total_bytes),
        "file_count": len(items),
        "files": items,
    }

def browse_path(target_path=None):
    import string
    home = os.path.expanduser("~")
    shortcuts = [
        {"name": "Downloads", "path": os.path.join(home, "Downloads"), "icon": "📥"},
        {"name": "Desktop", "path": os.path.join(home, "Desktop"), "icon": "🖥️"},
        {"name": "Documents", "path": os.path.join(home, "Documents"), "icon": "📄"},
        {"name": "Pictures", "path": os.path.join(home, "Pictures"), "icon": "🖼️"},
        {"name": "Videos", "path": os.path.join(home, "Videos"), "icon": "🎬"},
    ]
    if os.path.exists(r"F:\ZPCController"):
        shortcuts.append({"name": "ZPCController", "path": r"F:\ZPCController", "icon": "🎮"})

    drives = []
    for letter in string.ascii_uppercase:
        d = f"{letter}:\\"
        if os.path.exists(d):
            drives.append(d)

    if not target_path or not target_path.strip():
        target_path = os.path.join(home, "Downloads")

    target_path = os.path.abspath(target_path)
    if not os.path.exists(target_path) or not os.path.isdir(target_path):
        target_path = os.path.join(home, "Downloads")

    parent = os.path.dirname(target_path)
    if parent == target_path:
        parent = None

    folders, files = [], []
    try:
        with os.scandir(target_path) as it:
            for entry in it:
                try:
                    name = entry.name
                    if name.startswith(".") or name.startswith("$") or name in [
                        "System Volume Information", "pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log"
                    ]:
                        continue
                    if entry.is_dir(follow_symlinks=False):
                        st = entry.stat()
                        last_time = max(st.st_mtime, getattr(st, "st_ctime", st.st_mtime))
                        folders.append({"name": name, "path": entry.path, "mtime": last_time})
                    elif entry.is_file(follow_symlinks=False):
                        st = entry.stat()
                        size = st.st_size
                        last_time = max(st.st_mtime, getattr(st, "st_ctime", st.st_mtime))
                        date_str = datetime.fromtimestamp(last_time).strftime("%Y-%m-%d %I:%M %p")
                        ext = os.path.splitext(name)[1].lower()
                        files.append({
                            "name": name,
                            "path": entry.path,
                            "size": size,
                            "size_str": f"{format_size(size)} • {date_str}",
                            "ext": ext,
                            "mtime": last_time,
                        })
                except (PermissionError, OSError):
                    continue
    except (PermissionError, OSError) as e:
        return {
            "status": "error", "message": f"Could not open directory: {str(e)}",
            "current_path": target_path, "parent_path": parent,
            "drives": drives, "shortcuts": shortcuts, "folders": [], "files": [],
        }

    folders.sort(key=lambda x: x.get("mtime", 0), reverse=True)
    files.sort(key=lambda x: x.get("mtime", 0), reverse=True)

    return {
        "status": "success",
        "current_path": target_path,
        "parent_path": parent,
        "drives": drives,
        "shortcuts": shortcuts,
        "folders": folders[:200],
        "files": files[:250],
    }

# ---------------- Action Dispatcher ----------------
def execute_action(action_type, param=None):
    global active_sleep_timer, active_sleep_details, pending_confirmation
    cmd = action_type.strip().lower()

    def run_delayed(func, delay=1.0):
        def worker():
            time.sleep(delay)
            func()
        threading.Thread(target=worker, daemon=True).start()

    if cmd in ["yes", "y", "نعم", "ايوه", "ok"]:
        if pending_confirmation and (time.time() - pending_confirmation.get("time", 0) <= 60):
            action_to_do = pending_confirmation["action"]
            pending_confirmation = None
            if action_to_do == "sleep":
                run_delayed(lambda: execute_system_power("sleep"), 1.2)
                return {"status": "success", "message": "💤 Confirmed! Entering Sleep mode... Goodnight!"}
            elif action_to_do == "shutdown":
                run_delayed(lambda: execute_system_power("shutdown"), 1.2)
                return {"status": "warning", "message": "🛑 Confirmed! Shutting down the PC immediately."}
            elif action_to_do == "restart":
                run_delayed(lambda: execute_system_power("restart"), 1.2)
                return {"status": "warning", "message": "🔄 Confirmed! Restarting the PC immediately."}
            elif action_to_do == "hibernate":
                run_delayed(lambda: execute_system_power("hibernate"), 1.2)
                return {"status": "success", "message": "⚡ Confirmed! Entering Hibernate mode..."}
        else:
            pending_confirmation = None
            return {"status": "info", "message": "ℹ️ No pending action awaiting confirmation (or 60s expired)."}

    elif cmd in ["no", "n", "لا", "رفض"]:
        if pending_confirmation:
            action_name = pending_confirmation["action"]
            pending_confirmation = None
            return {"status": "success", "message": f"✅ Cancelled '{action_name}' action successfully. Your PC is safe."}
        return {"status": "info", "message": "ℹ️ No pending action to cancel."}

    is_timed_sleep = (cmd.startswith("sleep ") or cmd.startswith("نوم ") or cmd.startswith("سكون ") or cmd.startswith("slp ")) and not (cmd.startswith("sleep rain") or cmd.startswith("sleeprain"))
    is_timed_shutdown = cmd.startswith("shutdown ") or cmd.startswith("طفي ") or cmd.startswith("إطفاء ") or cmd.startswith("إيقاف ") or cmd.startswith("sd ") or cmd.startswith("poweroff ")
    is_timed_hibernate = cmd.startswith("hibernate ") or cmd.startswith("سبات ") or cmd.startswith("hib ")
    is_timed_restart = cmd.startswith("restart ") or cmd.startswith("reboot ") or cmd.startswith("إعادة تشغيل ")

    if is_timed_sleep:
        dur_part = cmd
        for p in ["sleep", "نوم", "سكون", "slp"]:
            if dur_part.startswith(p + " "):
                dur_part = dur_part[len(p) + 1:].strip()
                break
        sec = parse_duration_seconds(dur_part, default_sec=15 * 60)
        dur_human = format_duration(sec)
        target_str = (datetime.now() + timedelta(seconds=sec)).strftime("%I:%M %p")
        schedule_power_timer("sleep", sec, dur_human)
        return {"status": "success", "message": f"💤 Sleep scheduled!\n\n⏱️ In: {dur_human}\n🕒 Target: {target_str}\n💡 Send 'cancel' or 'stop' to abort."}

    elif is_timed_shutdown:
        dur_part = cmd
        for p in ["shutdown", "طفي", "إطفاء", "إيقاف", "sd", "poweroff"]:
            if dur_part.startswith(p + " "):
                dur_part = dur_part[len(p) + 1:].strip()
                break
        sec = parse_duration_seconds(dur_part, default_sec=15 * 60)
        dur_human = format_duration(sec)
        target_str = (datetime.now() + timedelta(seconds=sec)).strftime("%I:%M %p")
        schedule_power_timer("shutdown", sec, dur_human)
        return {"status": "success", "message": f"🛑 Shutdown scheduled!\n\n⏱️ In: {dur_human}\n🕒 Target: {target_str}\n💡 Send 'cancel' or 'stop' to abort."}

    elif is_timed_hibernate:
        dur_part = cmd
        for p in ["hibernate", "سبات", "hib"]:
            if dur_part.startswith(p + " "):
                dur_part = dur_part[len(p) + 1:].strip()
                break
        sec = parse_duration_seconds(dur_part, default_sec=15 * 60)
        dur_human = format_duration(sec)
        target_str = (datetime.now() + timedelta(seconds=sec)).strftime("%I:%M %p")
        schedule_power_timer("hibernate", sec, dur_human)
        return {"status": "success", "message": f"⚡ Hibernate scheduled!\n\n⏱️ In: {dur_human}\n🕒 Target: {target_str}\n💡 Send 'cancel' or 'stop' to abort."}

    elif is_timed_restart:
        dur_part = cmd
        for p in ["restart", "reboot", "إعادة تشغيل"]:
            if dur_part.startswith(p + " "):
                dur_part = dur_part[len(p) + 1:].strip()
                break
        sec = parse_duration_seconds(dur_part, default_sec=15 * 60)
        dur_human = format_duration(sec)
        target_str = (datetime.now() + timedelta(seconds=sec)).strftime("%I:%M %p")
        schedule_power_timer("restart", sec, dur_human)
        return {"status": "success", "message": f"🔄 Restart scheduled!\n\n⏱️ In: {dur_human}\n🕒 Target: {target_str}\n💡 Send 'cancel' or 'stop' to abort."}

    elif cmd in ["sleep", "نوم", "سكون", "suspend"]:
        pending_confirmation = {"action": "sleep", "time": time.time()}
        return {"status": "warning", "message": "⚠️ Safety Confirmation:\nPut PC to Sleep now?\n\n👉 Send **yes** to confirm or **no** to cancel."}

    elif cmd in ["shutdown", "طفي", "إيقاف", "إطفاء"]:
        pending_confirmation = {"action": "shutdown", "time": time.time()}
        return {"status": "warning", "message": "⚠️ Safety Confirmation:\nShut down PC completely?\n\n👉 Send **yes** to confirm or **no** to cancel."}

    elif cmd in ["restart", "reboot", "إعادة تشغيل"]:
        pending_confirmation = {"action": "restart", "time": time.time()}
        return {"status": "warning", "message": "⚠️ Safety Confirmation:\nRestart the PC now?\n\n👉 Send **yes** to confirm or **no** to cancel."}

    elif cmd in ["hibernate", "سبات"]:
        pending_confirmation = {"action": "hibernate", "time": time.time()}
        return {"status": "warning", "message": "⚠️ Safety Confirmation:\nPut PC into Hibernate mode?\n\n👉 Send **yes** to confirm or **no** to cancel."}

    elif (cmd.startswith("sleep rain") or cmd == "sleep rain" or
          cmd.startswith("rain") or cmd.startswith("sr ") or cmd == "sr" or
          cmd.startswith("srm ") or cmd == "srm"):
        is_minimized = ("minimized" in cmd or "minimize" in cmd or "min" in cmd or
                        "مصغر" in cmd or "مخفي" in cmd or cmd.startswith("srm"))
        cleaned = cmd
        for word in ["sleep rain", "rain", "srm", "sr", "minimized", "minimize", "min", "مصغر", "مخفي"]:
            cleaned = cleaned.replace(word, "")
        sec = parse_duration_seconds(cleaned.strip(), default_sec=15 * 60)
        dur_human = format_duration(sec)

        kill_mpv()
        set_system_volume(28)
        if not os.path.exists(RAIN_VIDEO):
            return {"status": "error", "message": f"❌ Video file not found: {RAIN_VIDEO}"}
        mpv_exec = MPV_PATH if os.path.exists(MPV_PATH) else "mpv"
        if is_minimized:
            minimize_all_windows()
            subprocess.Popen([mpv_exec, "--window-minimized=yes", "--loop-file=inf", RAIN_VIDEO], creationflags=NO_WINDOW_FLAG)
            threading.Thread(target=lambda: (time.sleep(0.5), minimize_all_windows()), daemon=True).start()
            mode_desc = "with all windows minimized (Desktop only)"
        else:
            subprocess.Popen([mpv_exec, "--fs", "--ontop", "--ontop-level=system", "--focus-on=all",
                              "--no-border", "--loop-file=inf", RAIN_VIDEO], creationflags=NO_WINDOW_FLAG)
            pin_mpv_to_foreground()
            mode_desc = "in topmost fullscreen looping mode"
        schedule_power_timer("sleep", sec, dur_human)
        return {
            "status": "success",
            "message": f"🌧️ Playing Rain.mp4 at 28% volume {mode_desc}!\n\n⏱️ Duration: {dur_human}\n💤 PC will sleep when timer completes."
        }

    elif (cmd.startswith("loop ") or cmd.startswith("play ") or cmd.startswith("video ") or
          cmd in ["loop", "video", "looper", "فيديو", "تكرار"] or
          cmd in ["messi", "ميسي", "m", "messi mp4", "messi.mp4"]):
        if cmd in ["messi", "ميسي", "m", "messi mp4", "messi.mp4"]:
            if os.path.exists(MESSI_VIDEO):
                return play_video_loop(MESSI_VIDEO)
            last_vid = get_last_loop_video()
            if last_vid and os.path.exists(last_vid):
                return play_video_loop(last_vid)
            return {"status": "error", "message": f"❌ Video file not found: {MESSI_VIDEO}"}

        arg = ""
        for prefix in ["loop ", "play ", "video "]:
            if cmd.startswith(prefix):
                arg = action_type[len(prefix):].strip().strip('"').strip("'")
                break
        if arg:
            if arg.lower() in ["stop", "close", "cancel", "kill", "exit", "إيقاف", "الغاء"]:
                kill_mpv()
                return {"status": "success", "message": "⏹️ Video playback stopped."}
            return play_video_loop(arg)

        last_vid = get_last_loop_video()
        if last_vid and os.path.exists(last_vid):
            res = play_video_loop(last_vid)
            res["message"] = f"🔁 Replaying last video: '{os.path.basename(last_vid)}' at 16% volume!\n💡 Send 'stop' to close."
            return res
        return {
            "status": "info",
            "message": "🎬 Universal Video Looper:\n• Tap '🎬 Looper' to pick or upload a video\n• Or send: loop <path-to-video>"
        }

    elif cmd in ["cancel", "abort", "إلغاء", "stop", "إيقاف", "close"]:
        had_timer = cancel_power_timer()
        kill_mpv()
        if had_timer:
            return {"status": "success", "message": "✅ Media stopped and scheduled power timer cancelled!"}
        return {"status": "success", "message": "✅ Media player closed and timers verified clear."}

    elif cmd in ["lock", "قفل"]:
        run_delayed(lambda: user32.LockWorkStation() if user32 else None, 0.4)
        return {"status": "success", "message": "🔒 PC screen locked successfully."}

    elif cmd in ["screen off", "monitor off", "display off", "اطفاء الشاشة", "شاشة طفي"]:
        run_delayed(turn_monitors_off, 0.3)
        return {"status": "success", "message": "🖥️ Monitors powered off (PC remains awake). Move mouse or press any key to wake."}

    elif cmd in ["mute", "صامت", "كتم"]:
        is_muted = toggle_system_mute()
        cur_int = get_system_audio_state()["volume"]
        return {
            "status": "success", "type": "volume", "volume": cur_int,
            "muted": bool(is_muted),
            "message": "🔇 PC audio muted." if is_muted else "🔊 PC audio unmuted."
        }

    elif (cmd in ["+", "++", "vol+", "sound+"] or cmd.startswith("s +") or cmd.startswith("vol +") or cmd.startswith("sound +") or
          cmd in ["-", "--", "vol-", "sound-"] or cmd.startswith("s -") or cmd.startswith("vol -") or cmd.startswith("sound -")):
        delta = 5
        nums = re.findall(r"\d+", cmd)
        if nums:
            delta = int(nums[0])
        if "-" in cmd:
            delta = -delta
        cur_int = get_system_audio_state()["volume"]
        new_v = max(0, min(100, cur_int + delta))
        set_system_volume(new_v)
        return {"status": "success", "type": "volume", "volume": new_v,
                "message": f"🔊 PC system volume: {new_v}% ({'+' if delta >= 0 else ''}{delta}%)."}

    elif (cmd.startswith("sound") or cmd.startswith("vol") or cmd.startswith("volume") or
          cmd.startswith("صوت") or cmd.startswith("s ") or cmd == "s" or bool(re.match(r"^s\d+$", cmd))):
        nums = re.findall(r"\d+", cmd)
        if nums:
            val = max(0, min(100, int(nums[0])))
            set_system_volume(val)
            return {"status": "success", "type": "volume", "volume": val, "message": f"🔊 PC system volume set to {val}%."}
        cur_int = get_system_audio_state()["volume"]
        return {"status": "success", "type": "volume", "volume": cur_int,
                "message": f"🔊 PC system volume: {cur_int}%\nAdjust volume using the slider below:"}

    elif cmd in ["status", "حالة", "info", "معلومات", "ping", "test"]:
        stats = get_system_stats()
        power_status = stats.get("power_timer")
        extra_status = ""
        if power_status:
            act_name = power_status.get("action", "").title()
            rem = power_status.get("remaining_human", "")
            extra_status = f"\n\n⏱️ Active Power Timer: {act_name} in {rem}"
        bat_line = ""
        if stats.get("battery"):
            b = stats["battery"]
            bat_line = f"\n🔋 Battery: {b['percent']}% {'⚡ Charging' if b['plugged'] else ''}"
        return {
            "status": "success",
            "message": (
                f"🟢 PC Controller v{APP_VERSION} — Online & Healthy!\n\n"
                f"💻 Hostname: {stats['hostname']} ({stats['os']})\n"
                f"⚡ CPU: {stats['cpu_percent']}%  |  🧠 RAM: {stats['ram_used_gb']}/{stats['ram_total_gb']} GB ({stats['ram_percent']}%)\n"
                f"💾 Disk Free: {stats['disk_free_gb']} / {stats['disk_total_gb']} GB\n"
                f"🔊 Volume: {stats['volume']}%{' (Muted)' if stats['muted'] else ''}{bat_line}\n"
                f"🕒 Uptime: {stats['uptime_human']}\n"
                f"🌐 LAN IPs: {', '.join(stats['ips'])}"
                f"{extra_status}"
            )
        }

    elif cmd.startswith("cmd "):
        shell_cmd = action_type[4:].strip()
        try:
            res = subprocess.run(shell_cmd, shell=True, capture_output=True, text=True, timeout=12, creationflags=NO_WINDOW_FLAG)
            out = res.stdout or res.stderr or "(Executed with no text output)"
            if len(out) > 1500:
                out = out[:1500] + "\n... (Truncated)"
            return {"status": "success" if res.returncode == 0 else "error", "message": f"💻 Command Output:\n{out}"}
        except subprocess.TimeoutExpired:
            return {"status": "error", "message": "⏱️ Command execution timed out (12s)."}
        except Exception as e:
            return {"status": "error", "message": f"❌ Error executing command: {str(e)}"}

    elif cmd.startswith("open "):
        target = action_type[5:].strip()
        try:
            os.startfile(target)
            ui_toast(f"open_{int(time.time())}", "Opened on PC", os.path.basename(target) or target,
                     kind="info", badge="Launched", duration_ms=2800, sound="clip")
            return {"status": "success", "message": f"🚀 Opening on PC: {target}"}
        except Exception as e:
            return {"status": "error", "message": f"❌ Could not open: {str(e)}"}

    elif cmd.startswith("type "):
        txt = action_type[5:]
        send_unicode_text(txt)
        return {"status": "success", "message": f"⌨️ Typed on PC ({len(txt)} chars)"}

    elif (cmd.startswith("screenshot") or cmd.startswith("ss") or
          cmd.startswith("screen") or cmd.startswith("شاشة") or cmd.startswith("لقطة")):
        target = "all"
        if "1" in cmd or "واحد" in cmd or "أولى" in cmd:
            target = "1"
        elif "2" in cmd or "اثنين" in cmd or "ثانية" in cmd:
            target = "2"
        return take_screenshot(target)

    elif cmd in ["files", "dir", "ls", "ملفات", "مستندات", "browse"]:
        res = browse_path(DOWNLOADS_DIR)
        flist = "\n".join([f"📁 {f['name']}" for f in res["folders"][:5]] +
                          [f"📄 {f['name']} ({f['size_str']})" for f in res["files"][:8]])
        return {"status": "info", "message": f"📂 Downloads Folder:\n\n{flist}\n\n💡 Open 📁 PC Files to browse & transfer."}

    elif cmd in ["clip", "clipboard", "حافظة", "الحافظة", "getclip"]:
        clip_txt = get_win_clipboard()
        if clip_txt:
            preview = clip_txt if len(clip_txt) <= 500 else clip_txt[:500] + "\n...(Truncated)"
            return {"status": "success", "message": f"📋 PC Clipboard Content:\n\n{preview}"}
        return {"status": "info", "message": "📋 PC clipboard is currently empty."}

    elif cmd.startswith("setclip ") or cmd.startswith("copy ") or cmd.startswith("نسخ ") or cmd.startswith("clip ") or cmd.startswith("clipboard ") or cmd.startswith("paste "):
        txt_to_set = action_type.split(" ", 1)[1] if " " in action_type else ""
        if txt_to_set:
            global current_clipboard_text, clipboard_version
            with clipboard_cond:
                success = set_win_clipboard(txt_to_set)
                if txt_to_set != current_clipboard_text:
                    current_clipboard_text = txt_to_set
                    clipboard_version += 1
                    clipboard_cond.notify_all()
                if success and txt_to_set:
                    add_clipboard_history_item(txt_to_set)
            if success:
                prev_one = txt_to_set[:48].replace("\n", " ").strip()
                ui_toast("clip_sync", "Clipboard Synced from Phone", prev_one,
                         kind="clipboard", badge="Ctrl+V", duration_ms=2600, sound="clip")
            return {
                "status": "success" if success else "error",
                "message": f"📋 Copied to PC clipboard:\n'{txt_to_set}'" if success else "❌ Could not set PC clipboard"
            }
        return {"status": "error", "message": "Please specify the text to copy."}

    elif cmd in ["history", "clip history", "clips", "سجل", "سجل الحافظة"]:
        with clipboard_history_lock:
            items = list(clipboard_history)
        if not items:
            return {"status": "info", "message": "📋 PC clipboard history is empty."}
        lines = [f"📋 Windows Clipboard History ({len(items)} items):\n"]
        for idx, it in enumerate(items[:10], start=1):
            t = it.get("text", "").replace("\n", " ").strip()
            preview = t[:60] + "..." if len(t) > 60 else t
            pin = "📌 " if it.get("pinned") else ""
            lines.append(f"{idx}. {pin}[{it.get('time', '')}] {preview}")
        return {"status": "success", "message": "\n".join(lines)}

    else:
        return {
            "status": "unknown",
            "message": (
                f"❓ Unknown command: '{action_type}'\n\n"
                "📌 Supported Commands:\n"
                "• screenshot / ss / ss 1 / ss 2\n"
                "• sound <0-100> / mute / + / -\n"
                "• sleep <dur> / shutdown <dur> / restart <dur>\n"
                "• sleep rain <dur> / loop <path> / stop\n"
                "• screen off / lock / status\n"
                "• clip <text> / type <text> / open <app|url> / cmd <shell>"
            )
        }

# ---------------------------------------------------------
# Security & Device Pairing Architecture
# ---------------------------------------------------------
AUTH_DEVICES_FILE = os.path.join(BASE_DIR, "authorized_devices.json")
authorized_devices = {}
authorized_devices_lock = threading.Lock()
pending_pair_requests = {}
pending_pair_events = {}
pending_pair_lock = threading.Lock()
active_prompts = set()
active_prompts_lock = threading.Lock()

def load_authorized_devices():
    global authorized_devices
    if os.path.exists(AUTH_DEVICES_FILE):
        try:
            with open(AUTH_DEVICES_FILE, "r", encoding="utf-8") as f:
                data = json.load(f)
                if isinstance(data, dict):
                    authorized_devices = data
                    print(f"[AUTH] Loaded {len(authorized_devices)} authorized device(s).")
        except Exception as e:
            print(f"[AUTH] Error loading authorized devices: {e}")
            authorized_devices = {}

def save_authorized_devices():
    try:
        with open(AUTH_DEVICES_FILE, "w", encoding="utf-8") as f:
            json.dump(authorized_devices, f, ensure_ascii=False, indent=2)
    except Exception as e:
        print(f"[AUTH] Error saving authorized devices: {e}")

load_authorized_devices()

def is_token_authorized(token):
    if not token:
        return False
    with authorized_devices_lock:
        for dev_data in authorized_devices.values():
            if dev_data.get("auth_token") == token:
                return True
    return False

def get_authorized_device_by_id(device_id):
    if not device_id:
        return None
    with authorized_devices_lock:
        return authorized_devices.get(device_id)

def authorize_device(device_id, device_name, client_ip):
    try:
        import secrets
        token = secrets.token_hex(24)
    except Exception:
        token = os.urandom(24).hex()
    with authorized_devices_lock:
        authorized_devices[device_id] = {
            "device_name": device_name,
            "ip": client_ip,
            "auth_token": token,
            "paired_at": time.strftime("%Y-%m-%d %H:%M:%S"),
        }
        save_authorized_devices()
    return token

def revoke_device(device_id=None, token=None):
    with authorized_devices_lock:
        to_delete = []
        for d_id, d_data in authorized_devices.items():
            if (device_id and d_id == device_id) or (token and d_data.get("auth_token") == token):
                to_delete.append(d_id)
        for d_id in to_delete:
            del authorized_devices[d_id]
        if to_delete:
            save_authorized_devices()

def apply_pair_decision(device_id, approved):
    with pending_pair_lock:
        req_meta = pending_pair_requests.get(device_id, {})
        device_name = req_meta.get("device_name", "Mobile Device")
        client_ip = req_meta.get("ip", "")
        if approved:
            token = authorize_device(device_id, device_name, client_ip)
            pending_pair_requests[device_id] = {"status": "approved", "auth_token": token}
            print(f"[AUTH] Device '{device_name}' ({client_ip}) AUTHORIZED.")
            ui_toast(f"pair_{device_id[:6]}", "Device Paired", f"{device_name} ({client_ip}) authorized",
                     kind="success", badge="Paired", duration_ms=3500, sound="done")
        else:
            pending_pair_requests[device_id] = {"status": "rejected", "message": "Pairing was declined on PC."}
            print(f"[AUTH] Device '{device_name}' ({client_ip}) REJECTED.")
        ev = pending_pair_events.get(device_id)
        if ev:
            ev.set()

def prompt_user_pairing(device_id, device_name, client_ip):
    ev = threading.Event()
    with pending_pair_lock:
        pending_pair_requests[device_id] = {"status": "pending", "device_name": device_name, "ip": client_ip}
        pending_pair_events[device_id] = ev

    # Prefer modern glass pairing modal in PCRemoteUI.exe
    if ensure_ui_companion():
        res = post_ui_endpoint("/event", {
            "type": "pair_request",
            "device_id": device_id,
            "device_name": device_name,
            "ip": client_ip,
        }, timeout=1.0)
        if res and res.get("status") == "ok":
            if ev.wait(timeout=65):
                return
            apply_pair_decision(device_id, False)
            return

    # Headless/fallback MessageBoxW if PCRemoteUI.exe unavailable
    text = (
        f"A mobile device is requesting permission to control this PC:\n\n"
        f"Device: {device_name}\nIP: {client_ip}\nID: {device_id[:8]}...\n\nAllow access?"
    )
    flags = 0x00000004 | 0x00000020 | 0x00040000 | 0x00001000 | 0x00010000
    try:
        res = ctypes.windll.user32.MessageBoxW(0, text, "PC Controller — Device Pairing", flags)
    except Exception:
        res = 7
    apply_pair_decision(device_id, res == 6)

def request_device_pairing(device_id, device_name, client_ip):
    with active_prompts_lock:
        if device_id in active_prompts:
            return
        active_prompts.add(device_id)
    with pending_pair_lock:
        pending_pair_requests[device_id] = {"status": "pending", "device_name": device_name, "ip": client_ip}

    def _worker():
        try:
            prompt_user_pairing(device_id, device_name, client_ip)
        finally:
            with active_prompts_lock:
                active_prompts.discard(device_id)

    threading.Thread(target=_worker, daemon=True).start()

# ---------------- HTTP/1.1 Server Handler ----------------
class RemoteHandler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def _send_cors_headers(self):
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
        self.send_header("Access-Control-Allow-Headers", "Content-Type, X-Filename, X-Filename-B64, X-Auth-Token, X-Play-Loop, Range")
        self.send_header("Access-Control-Expose-Headers", "X-Screen-Bounds, X-Cursor-Pos, X-Screen-Target")

    def _send_json(self, code, data):
        body = json.dumps(data, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self._send_cors_headers()
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _read_json_body(self):
        content_len = int(self.headers.get("Content-Length", 0))
        if content_len <= 0:
            return {}, ""
        raw = self.rfile.read(content_len).decode("utf-8", errors="replace").strip()
        try:
            return json.loads(raw), raw
        except Exception:
            return {}, raw

    def _is_local(self):
        return self.client_address[0] in ("127.0.0.1", "::1")

    def do_OPTIONS(self):
        self.send_response(204)
        self._send_cors_headers()
        self.send_header("Content-Length", "0")
        self.end_headers()

    def _is_authenticated(self):
        parsed = urllib.parse.urlparse(self.path)
        if parsed.path in ["/ping", "/api/auth/pair_request", "/api/auth/pair_status"]:
            return True
        if parsed.path.startswith("/internal/") and self._is_local():
            return True

        token = self.headers.get("X-Auth-Token", "").strip()
        if not token:
            params = urllib.parse.parse_qs(parsed.query)
            token = params.get("token", [""])[0].strip()
        return is_token_authorized(token)

    def _send_unauthorized(self):
        self._send_json(401, {
            "status": "error",
            "code": "UNAUTHORIZED",
            "message": "🔒 Access Denied: Please pair your device with this PC first."
        })

    def do_GET(self):
        try:
            self._handle_get()
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            pass

    def _handle_get(self):
        parsed = urllib.parse.urlparse(self.path)
        if parsed.path == "/ping":
            self._send_json(200, {
                "status": "success",
                "message": "pong",
                "version": APP_VERSION,
                "hostname": platform.node() or socket.gethostname(),
            })
            return

        if parsed.path == "/api/auth/pair_status":
            params = urllib.parse.parse_qs(parsed.query)
            device_id = params.get("device_id", [""])[0].strip()
            if not device_id:
                self._send_json(200, {"status": "error", "message": "Missing device_id"})
                return
            existing = get_authorized_device_by_id(device_id)
            if existing and existing.get("auth_token"):
                self._send_json(200, {
                    "status": "approved",
                    "auth_token": existing["auth_token"],
                    "device_name": existing.get("device_name", ""),
                })
                return
            with pending_pair_lock:
                st = pending_pair_requests.get(device_id)
            self._send_json(200, st if st else {"status": "not_found"})
            return

        if not self._is_authenticated():
            self._send_unauthorized()
            return

        if parsed.path in ["/", "/status"]:
            self._send_json(200, execute_action("status"))
        elif parsed.path == "/api/system/stats":
            self._send_json(200, get_system_stats())
        elif parsed.path in ["/api/browse", "/browse"]:
            params = urllib.parse.parse_qs(parsed.query)
            self._send_json(200, browse_path(params.get("path", [""])[0]))
        elif parsed.path in ["/api/files/folder_info", "/api/folder_info"]:
            params = urllib.parse.parse_qs(parsed.query)
            data = check_folder_size_safe(params.get("path", [""])[0])
            self._send_json(200, data or {"status": "error", "message": "Folder not found"})
        elif parsed.path == "/api/files/manifest":
            params = urllib.parse.parse_qs(parsed.query)
            self._send_json(200, build_folder_manifest(params.get("path", [""])[0]))
        elif parsed.path == "/api/transfers":
            params = urllib.parse.parse_qs(parsed.query)
            job_id = params.get("id", [""])[0].strip()
            with TRANSFER_JOBS_LOCK:
                if job_id:
                    job = TRANSFER_JOBS.get(job_id)
                    self._send_json(200, {"status": "success", "job": job} if job else {"status": "not_found"})
                else:
                    jobs = sorted(TRANSFER_JOBS.values(), key=lambda j: j["created_at"], reverse=True)[:20]
                    self._send_json(200, {"status": "success", "jobs": jobs})
        elif parsed.path in ["/api/download", "/download"]:
            self._serve_file_download(parsed)
        elif parsed.path == "/api/screen/frame":
            params = urllib.parse.parse_qs(parsed.query)
            screen_target = params.get("screen", ["all"])[0].strip() or "all"
            try:
                q = max(25, min(95, int(params.get("q", ["68"])[0])))
            except Exception:
                q = 68
            self._serve_live_screen_frame(screen_target, q)
        elif parsed.path.startswith("/screenshot/"):
            filename = os.path.basename(parsed.path.replace("/screenshot/", "").strip())
            filepath = os.path.join(SCREENSHOTS_DIR, filename)
            if os.path.exists(filepath) and os.path.isfile(filepath):
                file_size = os.path.getsize(filepath)
                self.send_response(200)
                self._send_cors_headers()
                self.send_header("Content-Type", "image/jpeg")
                self.send_header("Content-Length", str(file_size))
                self.send_header("Cache-Control", "no-cache")
                self.end_headers()
                with open(filepath, "rb") as f:
                    while True:
                        chunk = f.read(131072)
                        if not chunk:
                            break
                        self.wfile.write(chunk)
            else:
                self._send_json(404, {"status": "error", "message": "Screenshot not found"})
        elif parsed.path in ["/api/clipboard", "/clipboard"]:
            params = urllib.parse.parse_qs(parsed.query)
            try:
                client_version = int(params.get("version", [0])[0])
            except Exception:
                client_version = 0
            try:
                wait_timeout = min(30, max(0, int(params.get("wait", [0])[0])))
            except Exception:
                wait_timeout = 0
            with clipboard_cond:
                if client_version < clipboard_version or wait_timeout == 0:
                    data = {"version": clipboard_version, "text": current_clipboard_text, "has_image": has_clipboard_image()}
                else:
                    clipboard_cond.wait(timeout=wait_timeout)
                    data = {"version": clipboard_version, "text": current_clipboard_text, "has_image": has_clipboard_image()}
            self._send_json(200, data)
        elif parsed.path in ["/api/clipboard/history", "/clipboard/history"]:
            with clipboard_history_lock:
                items = list(clipboard_history)
            self._send_json(200, {
                "status": "success",
                "count": len(items),
                "current": current_clipboard_text,
                "has_image": has_clipboard_image(),
                "history": items,
            })
        elif parsed.path == "/api/clipboard/image":
            tmp_png = os.path.join(tempfile.gettempdir(), f"pc_clip_{uuid.uuid4().hex[:8]}.png")
            res = post_ui_endpoint("/event", {"type": "clipboard_image", "path": tmp_png}, timeout=2.0)
            if res and res.get("has_image") and os.path.exists(tmp_png):
                try:
                    sz = os.path.getsize(tmp_png)
                    self.send_response(200)
                    self._send_cors_headers()
                    self.send_header("Content-Type", "image/png")
                    self.send_header("Content-Length", str(sz))
                    self.end_headers()
                    with open(tmp_png, "rb") as f:
                        self.wfile.write(f.read())
                finally:
                    try:
                        os.remove(tmp_png)
                    except Exception:
                        pass
            else:
                self._send_json(404, {"status": "empty", "message": "No image in PC clipboard"})
        elif parsed.path in ["/api/volume", "/volume"]:
            st = get_system_audio_state()
            self._send_json(200, {"status": "success", "type": "volume", "volume": st["volume"], "muted": st["muted"]})
        else:
            self._send_json(404, {"status": "error", "message": "Endpoint not found"})

    def _serve_live_screen_frame(self, screen_target="all", quality=68):
        data, bounds, cursor, err = capture_screen_frame(screen_target, quality)
        if data is None:
            self._send_json(500, {"status": "error", "message": err or "Screen capture failed"})
            return
        self.send_response(200)
        self._send_cors_headers()
        self.send_header("Content-Type", "image/jpeg")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-cache")
        self.send_header("X-Screen-Target", screen_target)
        if bounds:
            self.send_header("X-Screen-Bounds", ",".join(str(x) for x in bounds))
        if cursor:
            self.send_header("X-Cursor-Pos", ",".join(str(x) for x in cursor))
        self.end_headers()
        self.wfile.write(data)

    def _serve_file_download(self, parsed):
        params = urllib.parse.parse_qs(parsed.query)
        file_path = params.get("path", [""])[0] or params.get("file", [""])[0]
        show_toast = params.get("toast", ["1"])[0] != "0"

        if not file_path or not os.path.exists(file_path) or not os.path.isfile(file_path):
            self._send_json(404, {"status": "error", "message": "File not found"})
            return

        file_size = os.path.getsize(file_path)
        filename = os.path.basename(file_path)
        encoded_name = urllib.parse.quote(filename)

        start, end = 0, file_size - 1
        range_hdr = self.headers.get("Range")
        is_partial = False
        if range_hdr and range_hdr.startswith("bytes="):
            try:
                spec = range_hdr.replace("bytes=", "").split("-")[0:2]
                start = int(spec[0]) if spec[0] else 0
                end = int(spec[1]) if spec[1] else file_size - 1
                end = min(end, file_size - 1)
                if start <= end < file_size:
                    is_partial = True
            except Exception:
                start, end = 0, file_size - 1

        send_len = max(0, end - start + 1) if file_size > 0 else 0
        self.send_response(206 if is_partial else 200)
        self._send_cors_headers()
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Content-Length", str(send_len))
        if is_partial:
            self.send_header("Content-Range", f"bytes {start}-{end}/{file_size}")
        self.send_header("Content-Disposition", f'attachment; filename="{encoded_name}"; filename*=UTF-8\'\'{encoded_name}')
        self.end_headers()

        notify_pc = show_toast and not is_partial and file_size >= 512 * 1024
        toast_id = f"http_dl_{uuid.uuid4().hex[:8]}"
        if notify_pc:
            ui_toast(toast_id, f"Sending {filename}", f"{format_size(file_size)} • HTTP Direct",
                     kind="transfer_out", progress=0, badge="0%", duration_ms=0, sound="start")

        sent = 0
        t0 = time.time()
        last_ui = t0
        try:
            with open(file_path, "rb") as f:
                f.seek(start)
                remaining = send_len
                while remaining > 0:
                    chunk = f.read(min(262144, remaining))
                    if not chunk:
                        break
                    self.wfile.write(chunk)
                    sent += len(chunk)
                    remaining -= len(chunk)
                    now = time.time()
                    if notify_pc and (now - last_ui >= 0.12 or remaining == 0):
                        last_ui = now
                        pct = int((sent * 100) / send_len) if send_len > 0 else 100
                        spd = sent / max(0.05, now - t0)
                        ui_toast(toast_id, f"Sending {filename}", f"{format_size(sent)} / {format_size(send_len)} • {format_size(int(spd))}/s",
                                 kind="transfer_out", progress=pct, badge=f"{pct}%", duration_ms=0)
            if notify_pc:
                ui_toast(toast_id, "Sent to Phone", f"{filename} ({format_size(send_len)})",
                         kind="success", progress=100, badge="100%", duration_ms=4000, sound="done")
        except Exception:
            if notify_pc:
                ui_toast(toast_id, f"Transfer Interrupted", filename, kind="warning", progress=-1, duration_ms=3000)

    def do_POST(self):
        try:
            self._handle_post()
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            pass

    def _handle_post(self):
        parsed = urllib.parse.urlparse(self.path)

        # Local-only IPC callbacks from PCRemoteUI.exe
        if parsed.path.startswith("/internal/"):
            if not self._is_local():
                self._send_json(403, {"status": "error", "message": "Forbidden"})
                return
            payload, _ = self._read_json_body()
            if parsed.path == "/internal/pair_decision":
                dev_id = str(payload.get("device_id", "")).strip()
                approved = bool(payload.get("approved", False))
                apply_pair_decision(dev_id, approved)
                self._send_json(200, {"status": "ok"})
            elif parsed.path == "/internal/transfer_update":
                job_id = str(payload.get("job_id", "")).strip()
                update_transfer_job(
                    job_id,
                    status=payload.get("status", "running"),
                    progress=int(payload.get("progress", 0)),
                    speed=str(payload.get("speed", "")),
                    eta=str(payload.get("eta", "")),
                    message=str(payload.get("message", "")),
                )
                self._send_json(200, {"status": "ok"})
            elif parsed.path == "/internal/transfer_cancel":
                job_id = str(payload.get("job_id", "")).strip()
                cancel_transfer_job(job_id)
                self._send_json(200, {"status": "ok"})
            elif parsed.path == "/internal/restart_server":
                self._send_json(200, {"status": "restarting"})
                threading.Thread(target=lambda: (time.sleep(0.3), os._exit(0)), daemon=True).start()
            else:
                self._send_json(404, {"status": "error"})
            return

        if parsed.path == "/api/auth/pair_request":
            payload, _ = self._read_json_body()
            device_id = str(payload.get("device_id", "")).strip()
            device_name = str(payload.get("device_name", "Unknown Mobile Device")).strip()
            client_ip = self.client_address[0]
            if not device_id:
                self._send_json(200, {"status": "error", "message": "Missing device_id"})
                return
            existing = get_authorized_device_by_id(device_id)
            if existing and existing.get("auth_token"):
                self._send_json(200, {
                    "status": "approved",
                    "auth_token": existing["auth_token"],
                    "message": "Device is already authorized",
                })
                return
            request_device_pairing(device_id, device_name, client_ip)
            self._send_json(200, {"status": "pending", "message": "Pairing prompt displayed on PC"})
            return

        if parsed.path == "/api/auth/unpair":
            payload, _ = self._read_json_body()
            revoke_device(str(payload.get("device_id", "")).strip(), self.headers.get("X-Auth-Token", "").strip())
            self._send_json(200, {"status": "success", "message": "Device unpaired"})
            return

        if not self._is_authenticated():
            self._send_unauthorized()
            return

        if parsed.path in ["/upload", "/api/upload"]:
            self._handle_upload()
        elif parsed.path in ["/command", "/api/command", "/"]:
            payload, raw = self._read_json_body()
            if payload:
                command_text = payload.get("command") or payload.get("action") or payload.get("msg") or payload.get("text") or ""
            elif "=" in raw and not raw.startswith("{"):
                command_text = urllib.parse.parse_qs(raw).get("command", [""])[0]
            else:
                command_text = raw
            command_text = str(command_text).strip().strip('"').strip("'")
            print(f"[RECV] Command: '{command_text}' from {self.client_address[0]}")
            self._send_json(200, execute_action(command_text))
        elif parsed.path in ["/api/clipboard", "/clipboard"]:
            payload, raw = self._read_json_body()
            new_text = (payload.get("text") or payload.get("clip") or "") if isinstance(payload, dict) and payload else raw
            global current_clipboard_text, clipboard_version
            with clipboard_cond:
                success = set_win_clipboard(new_text)
                if new_text != current_clipboard_text:
                    current_clipboard_text = new_text
                    clipboard_version += 1
                    clipboard_cond.notify_all()
                if success and new_text:
                    add_clipboard_history_item(new_text)
            if success:
                prev = new_text[:52].replace("\n", " ").strip()
                ui_toast("clip_sync", "Clipboard Synced from Phone", prev or "(Text copied)",
                         kind="clipboard", badge="Ctrl+V", duration_ms=2600, sound="clip")
            self._send_json(200 if success else 500, {
                "status": "success" if success else "error",
                "version": clipboard_version,
                "message": "📋 Text copied to PC clipboard!" if success else "❌ Could not set PC clipboard",
            })
        elif parsed.path == "/api/clipboard/pin":
            payload, _ = self._read_json_body()
            item_id = str(payload.get("id", "")).strip()
            txt = payload.get("text", "")
            pinned_state = False
            with clipboard_history_lock:
                for it in clipboard_history:
                    if (item_id and it.get("id") == item_id) or (txt and it.get("text") == txt):
                        it["pinned"] = not bool(it.get("pinned", False))
                        pinned_state = it["pinned"]
                        break
                _sort_clipboard_history()
                save_clipboard_history()
            self._send_json(200, {"status": "success", "pinned": pinned_state})
        elif parsed.path == "/api/clipboard/delete":
            payload, _ = self._read_json_body()
            item_id = str(payload.get("id", "")).strip()
            txt = payload.get("text", "")
            with clipboard_history_lock:
                clipboard_history[:] = [
                    it for it in clipboard_history
                    if not ((item_id and it.get("id") == item_id) or (txt and it.get("text") == txt))
                ]
                save_clipboard_history()
            self._send_json(200, {"status": "success"})
        elif parsed.path in ["/api/clipboard/clear", "/clipboard/clear"]:
            params = urllib.parse.parse_qs(parsed.query)
            clear_all = params.get("all", ["0"])[0] == "1"
            with clipboard_history_lock:
                if clear_all:
                    clipboard_history[:] = []
                else:
                    clipboard_history[:] = [it for it in clipboard_history if it.get("pinned")]
                save_clipboard_history()
            self._send_json(200, {"status": "success", "message": "Clipboard history cleared"})
        elif parsed.path in ["/api/volume", "/volume"]:
            payload, _ = self._read_json_body()
            if payload.get("mute") is True:
                toggle_system_mute()
            elif "delta" in payload:
                try:
                    cur_int = get_system_audio_state()["volume"]
                    set_system_volume(max(0, min(100, cur_int + int(payload["delta"]))))
                except Exception:
                    pass
            elif "volume" in payload or "val" in payload:
                nv = payload.get("volume", payload.get("val"))
                if nv is not None:
                    try:
                        set_system_volume(int(nv))
                    except Exception:
                        pass
            st = get_system_audio_state()
            self._send_json(200, {"status": "success", "type": "volume", "volume": st["volume"], "muted": st["muted"]})
        elif parsed.path == "/api/media":
            payload, _ = self._read_json_body()
            act = str(payload.get("action", "")).lower().strip()
            vk_map = {
                "play_pause": 0xB3, "play": 0xB3, "pause": 0xB3,
                "next": 0xB0, "prev": 0xB1, "previous": 0xB1, "stop": 0xB2,
                "vol_up": 0xAF, "vol_down": 0xAE,
            }
            if act == "mute":
                toggle_system_mute()
            elif act in vk_map and user32:
                send_key_combo(vk_map[act])
            else:
                self._send_json(400, {"status": "error", "message": f"Unknown media action: {act}"})
                return
            st = get_system_audio_state()
            self._send_json(200, {"status": "success", "action": act, "volume": st["volume"], "muted": st["muted"]})
        elif parsed.path == "/api/input/mouse":
            payload, _ = self._read_json_body()
            ok = handle_mouse_input(
                str(payload.get("action", "move")).lower(),
                payload.get("dx", 0),
                payload.get("dy", 0),
                payload.get("delta", 0),
            )
            self._send_json(200 if ok else 400, {"status": "success" if ok else "error"})
        elif parsed.path == "/api/input/click_at":
            payload, _ = self._read_json_body()
            nx = payload.get("norm_x", 0.5)
            ny = payload.get("norm_y", 0.5)
            action = str(payload.get("action", "left_click")).lower()
            screen_target = str(payload.get("screen", "all")).lower()
            bounds = payload.get("bounds")
            delta = payload.get("delta", 240)
            do_refresh = bool(payload.get("refresh", True))
            delay_ms = max(50, min(1500, int(payload.get("delay_ms", 350))))
            q = max(25, min(95, int(payload.get("q", 68))))

            ok, abs_pos = click_at_normalized(nx, ny, action, screen_target, bounds, delta)
            if not ok:
                self._send_json(400, {"status": "error", "message": "Invalid click parameters"})
                return
            if do_refresh:
                time.sleep(delay_ms / 1000.0)
                self._serve_live_screen_frame(screen_target, q)
            else:
                self._send_json(200, {"status": "success", "x": abs_pos[0], "y": abs_pos[1]})
        elif parsed.path == "/api/input/key":
            payload, _ = self._read_json_body()
            text = payload.get("text")
            shortcut = str(payload.get("shortcut", "")).lower().strip()
            if text:
                send_unicode_text(str(text))
                self._send_json(200, {"status": "success"})
            elif shortcut in SHORTCUT_MAP:
                send_key_combo(*SHORTCUT_MAP[shortcut])
                self._send_json(200, {"status": "success"})
            else:
                self._send_json(400, {"status": "error", "message": "Missing text or valid shortcut"})
        elif parsed.path == "/api/screen/off":
            threading.Thread(target=lambda: (time.sleep(0.2), turn_monitors_off()), daemon=True).start()
            self._send_json(200, {"status": "success", "message": "🖥️ Monitors powered off."})
        elif parsed.path == "/api/notify/test":
            ui_toast(f"test_{int(time.time())}", "PC Controller v3.0 Connected",
                     "Smooth Windows glass notifications & studio sound active!",
                     kind="success", progress=100, badge="100%", duration_ms=4000, sound="done")
            self._send_json(200, {"status": "success", "message": "✨ Test notification displayed on PC!"})
        elif parsed.path == "/api/transfers/cancel":
            payload, _ = self._read_json_body()
            job_id = str(payload.get("job_id", "")).strip()
            cancel_transfer_job(job_id)
            self._send_json(200, {"status": "success", "job_id": job_id, "message": "Transfer cancelled"})
        elif parsed.path == "/api/transfers/http_notify":
            payload, _ = self._read_json_body()
            tid = str(payload.get("id", "http_folder"))
            state = str(payload.get("state", "progress"))
            title = str(payload.get("title", "Transferring to Phone"))
            subtitle = str(payload.get("subtitle", ""))
            pct = int(payload.get("progress", 0))
            if state == "done":
                ui_toast(tid, title, subtitle, kind="success", progress=100, badge="100%", duration_ms=4200, sound="done")
            elif state == "error":
                ui_toast(tid, title, subtitle, kind="error", progress=-1, badge="Failed", duration_ms=4500, sound="error")
            else:
                ui_toast(tid, title, subtitle, kind="transfer_out", progress=pct, badge=f"{pct}%", duration_ms=0,
                         sound="start" if state == "start" else "")
            self._send_json(200, {"status": "ok"})
        elif parsed.path in ["/api/files/send_ssh", "/api/send_ssh", "/send_ssh"]:
            self._handle_send_ssh()
        else:
            self._send_json(404, {"status": "error", "message": "Endpoint not found"})

    def _handle_upload(self):
        job_id = None
        target_path = None
        try:
            os.makedirs(DOWNLOADS_DIR, exist_ok=True)
            raw_filename = ""
            b64_name = self.headers.get("X-Filename-B64")
            if b64_name:
                try:
                    raw_filename = base64.b64decode(b64_name).decode("utf-8")
                except Exception:
                    pass
            if not raw_filename:
                raw_name = self.headers.get("X-Filename", "")
                if raw_name:
                    raw_filename = urllib.parse.unquote(raw_name)
            if not raw_filename or not raw_filename.strip():
                ct = self.headers.get("Content-Type", "")
                ext = ".jpg" if "image/jpeg" in ct else ".png" if "image/png" in ct else ".pdf" if "application/pdf" in ct else ".bin"
                raw_filename = f"upload_{int(time.time())}{ext}"

            safe_filename = os.path.basename(raw_filename.strip()).replace("/", "").replace("\\", "")
            if not safe_filename:
                safe_filename = f"upload_{int(time.time())}.bin"

            base_name, ext = os.path.splitext(safe_filename)
            target_path = os.path.join(DOWNLOADS_DIR, safe_filename)
            counter = 1
            while os.path.exists(target_path):
                safe_filename = f"{base_name} ({counter}){ext}"
                target_path = os.path.join(DOWNLOADS_DIR, safe_filename)
                counter += 1

            content_len = int(self.headers.get("Content-Length", 0))
            size_total_str = format_size(content_len) if content_len > 0 else "Streaming"
            job_id = create_transfer_job("upload_in", safe_filename, size_total_str, DOWNLOADS_DIR, total_bytes=content_len)

            ui_toast(
                job_id,
                f"Receiving {safe_filename}",
                f"From Phone • {size_total_str}",
                kind="transfer_in",
                progress=0 if content_len > 0 else -2,
                badge="0%",
                can_cancel=True,
                duration_ms=0,
                sound="start",
            )

            bytes_received = 0
            t0 = time.time()
            last_ui = t0

            with open(target_path, "wb") as out_file:
                while bytes_received < content_len:
                    if is_transfer_cancelled(job_id):
                        raise RuntimeError("Upload cancelled on PC")
                    chunk_size = min(262144, content_len - bytes_received)
                    chunk = self.rfile.read(chunk_size)
                    if not chunk:
                        break
                    out_file.write(chunk)
                    bytes_received += len(chunk)

                    now = time.time()
                    if now - last_ui >= 0.11 or bytes_received == content_len:
                        last_ui = now
                        pct = int((bytes_received * 100) / content_len) if content_len > 0 else -2
                        spd = bytes_received / max(0.05, now - t0)
                        spd_str = f"{format_size(int(spd))}/s"
                        sub = f"{format_size(bytes_received)} / {size_total_str} • {spd_str}"
                        update_transfer_job(job_id, bytes_done=bytes_received, progress=max(0, pct), speed=spd_str, message=sub)
                        ui_toast(
                            job_id,
                            f"Receiving {safe_filename}",
                            sub,
                            kind="transfer_in",
                            progress=pct,
                            badge=f"{pct}%" if pct >= 0 else "...",
                            can_cancel=True,
                            duration_ms=0,
                        )

            size_str = format_size(bytes_received)
            update_transfer_job(job_id, status="completed", progress=100, bytes_done=bytes_received, message="Saved to Downloads")
            print(f"[UPLOAD] Saved '{safe_filename}' ({size_str}) to {DOWNLOADS_DIR}")

            play_loop = self.headers.get("X-Play-Loop", "").lower() in ["true", "1", "yes"]
            loop_msg = ""
            if play_loop and os.path.exists(target_path):
                play_video_loop(target_path)
                loop_msg = "\n\n🎬 Video immediately started in Fullscreen Loop mode at 16% volume!"

            ui_toast(
                job_id,
                "Received from Phone",
                f"{safe_filename} ({size_str}) → Downloads",
                kind="success",
                progress=100,
                badge="Saved",
                can_cancel=False,
                file_path=target_path,
                folder_path=DOWNLOADS_DIR,
                duration_ms=5200,
                sound="received",
            )

            self._send_json(200, {
                "status": "success",
                "job_id": job_id,
                "filename": safe_filename,
                "size": bytes_received,
                "path": target_path,
                "message": f"📥 File saved to PC Downloads:\n📁 {safe_filename} ({size_str}){loop_msg}",
            })
        except Exception as ex:
            if target_path and os.path.exists(target_path):
                try:
                    os.remove(target_path)
                except Exception:
                    pass
            if job_id:
                cancelled = is_transfer_cancelled(job_id)
                update_transfer_job(job_id, status="cancelled" if cancelled else "failed", message=str(ex))
                ui_toast(
                    job_id,
                    "Upload Cancelled" if cancelled else "Upload Failed",
                    str(ex),
                    kind="warning" if cancelled else "error",
                    progress=-1,
                    can_cancel=False,
                    duration_ms=3800,
                    sound="error",
                )
            self._send_json(500, {"status": "error", "message": f"❌ Failed to save uploaded file: {str(ex)}"})

    def _handle_send_ssh(self):
        payload, _ = self._read_json_body()
        file_path = str(payload.get("path", "")).strip()
        raw_dest = str(payload.get("dest", "")).strip()
        phone_ip = str(payload.get("phone_ip", "")).strip() or self.client_address[0]
        is_folder = bool(payload.get("is_folder", False)) or (file_path and os.path.isdir(file_path))

        if not file_path or not os.path.exists(file_path):
            self._send_json(400, {"status": "error", "message": "❌ Requested path does not exist on PC"})
            return
        if is_drive_root(file_path):
            self._send_json(400, {"status": "error", "message": "❌ Transferring an entire drive root is not allowed."})
            return

        item_name = os.path.basename(os.path.normpath(file_path)) or ("Folder" if is_folder else "File")
        total_bytes = 0
        file_count = 1
        if is_folder:
            sz_info = check_folder_size_safe(file_path)
            size_str = sz_info.get("size_str", "Folder") if sz_info else "Folder"
            total_bytes = sz_info.get("size_bytes", 0) if sz_info else 0
            file_count = sz_info.get("file_count", 0) if sz_info else 0
        else:
            try:
                total_bytes = os.path.getsize(file_path)
                size_str = format_size(total_bytes)
            except Exception:
                size_str = "File"

        if raw_dest:
            dest_dir = raw_dest
        elif not is_folder:
            ext = os.path.splitext(item_name)[1].lower()
            media_exts = {".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".heic", ".heif", ".svg", ".raw", ".dng",
                          ".mp4", ".mkv", ".mov", ".avi", ".webm", ".flv", ".wmv", ".3gp", ".m4v", ".ts"}
            dest_dir = "/sdcard/Pictures/" if ext in media_exts else "/sdcard/Download/"
        else:
            dest_dir = "/sdcard/Download/"

        if not dest_dir.endswith("/"):
            dest_dir += "/"

        job_id = create_transfer_job("ssh_out", item_name, size_str, dest_dir, total_bytes=total_bytes, is_folder=is_folder)
        key_path = os.path.expanduser(r"~/.ssh/id_ed25519")
        norm_src = os.path.normpath(file_path)

        # Delegate to PCRemoteUI.exe for zero-CMD ConPTY progress & sleek Windows glass toast
        delegated = False
        if ensure_ui_companion():
            res = post_ui_endpoint("/event", {
                "type": "ssh_transfer",
                "job_id": job_id,
                "source": norm_src,
                "dest": dest_dir,
                "phone_ip": phone_ip,
                "item_name": item_name,
                "size_str": size_str,
                "key_path": key_path if os.path.exists(key_path) else "",
                "is_folder": is_folder,
                "total_bytes": total_bytes,
                "file_count": file_count,
            }, timeout=1.0)
            delegated = bool(res and res.get("status") == "ok")

        if not delegated:
            # Silent headless Python fallback (still zero CMD popup!)
            threading.Thread(
                target=_silent_scp_fallback,
                args=(job_id, norm_src, dest_dir, phone_ip, key_path, is_folder),
                daemon=True,
            ).start()

        item_type = "Folder" if is_folder else "File"
        self._send_json(200, {
            "status": "success",
            "job_id": job_id,
            "filename": item_name,
            "size": size_str,
            "dest": dest_dir,
            "message": f"🚀 Silent {item_type} transfer started!\n📁 Item: {item_name} ({size_str})\n📍 Phone: {dest_dir}\n✨ Progress shown via sleek notification on PC & live card here.",
        })

    def log_message(self, format, *args):
        try:
            msg = f"[{datetime.now().strftime('%H:%M:%S')}] {args[0]} - {args[1]} {args[2]}\n"
            if sys.stdout:
                sys.stdout.write(msg)
                sys.stdout.flush()
        except Exception:
            pass

def _silent_scp_fallback(job_id, source, dest_dir, phone_ip, key_path, is_folder):
    key_args = ["-i", key_path] if (key_path and os.path.exists(key_path)) else []
    r_flag = ["-r"] if is_folder else []
    targets = ([f"root@{phone_ip}", "phone"] if phone_ip else ["phone"])
    ok = False
    for host in targets:
        if is_transfer_cancelled(job_id):
            return
        try:
            subprocess.run(["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=4", "-o", "StrictHostKeyChecking=no"]
                           + key_args + [host, f"mkdir -p '{dest_dir}'"],
                           capture_output=True, creationflags=NO_WINDOW_FLAG, timeout=8)
            res = subprocess.run(["scp"] + r_flag + ["-o", "BatchMode=yes", "-o", "ConnectTimeout=5",
                                 "-o", "StrictHostKeyChecking=no"] + key_args + [source, f"{host}:{dest_dir}"],
                                 capture_output=True, creationflags=NO_WINDOW_FLAG)
            if res.returncode == 0:
                ok = True
                break
        except Exception:
            pass
    if is_transfer_cancelled(job_id):
        update_transfer_job(job_id, status="cancelled", message="Cancelled")
    elif ok:
        update_transfer_job(job_id, status="completed", progress=100, message="Transfer completed")
    else:
        update_transfer_job(job_id, status="failed", message="SSH unreachable on phone")

# ---------------- UDP Discovery Responder ----------------
def start_udp_discovery_responder():
    def discovery_worker():
        while True:
            sock = None
            try:
                sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
                sock.bind(("", UDP_DISCOVERY_PORT))
                while True:
                    try:
                        data, addr = sock.recvfrom(1024)
                        message = data.decode("utf-8", errors="ignore").strip()
                        if "PC_REMOTE_DISCOVER" in message or "PING" in message or "DISCOVER" in message:
                            hostname = platform.node() or socket.gethostname()
                            resp_data = json.dumps({
                                "service": "pc-remote-controller",
                                "version": APP_VERSION,
                                "port": PORT,
                                "hostname": hostname,
                                "os": f"{platform.system()} {platform.release()}",
                                "status": "ready",
                            })
                            sock.sendto(resp_data.encode("utf-8"), addr)
                    except Exception:
                        break
            except Exception:
                pass
            finally:
                if sock:
                    try:
                        sock.close()
                    except Exception:
                        pass
            time.sleep(2)

    threading.Thread(target=discovery_worker, daemon=True, name="UDPDiscoveryResponder").start()

def run():
    ensure_native_helpers()
    init_power_scheduler()
    start_udp_discovery_responder()
    ensure_ui_companion()

    while True:
        httpd = None
        try:
            httpd = http.server.ThreadingHTTPServer(("0.0.0.0", PORT), RemoteHandler)
            httpd.allow_reuse_address = True
            httpd.daemon_threads = True
            ips = get_local_ips()
            print("=" * 60)
            print(f"🚀 PC Controller Server v{APP_VERSION} is RUNNING on port {PORT}")
            for ip in ips:
                print(f"   👉 http://{ip}:{PORT}")
            print("=" * 60)
            httpd.serve_forever()
        except KeyboardInterrupt:
            print("\nServer shutting down gracefully.")
            if httpd:
                try:
                    httpd.server_close()
                except Exception:
                    pass
            break
        except Exception as e:
            print(f"⚠️ Server loop encountered error: {e}. Restarting in 2 seconds...")
            if httpd:
                try:
                    httpd.server_close()
                except Exception:
                    pass
            time.sleep(2)

if __name__ == "__main__":
    run()
