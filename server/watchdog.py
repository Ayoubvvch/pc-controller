"""
PC Remote Watchdog Service (v3.0.0)
Keeps PC Controller Server & Native Glass UI Companion running 24/7.
"""

import json
import os
import subprocess
import sys
import time
import urllib.request
from datetime import datetime

SERVER_DIR = os.path.dirname(os.path.abspath(__file__))
SERVER_SCRIPT = os.path.join(SERVER_DIR, "server.py")
PYTHON_DIR = os.path.dirname(sys.executable)
PYTHONW_PATH = os.path.join(PYTHON_DIR, "pythonw.exe")
if not os.path.exists(PYTHONW_PATH):
    PYTHONW_PATH = sys.executable

LOG_FILE = os.path.join(SERVER_DIR, "watchdog.log")
NO_WIN = 0x08000000 if os.name == "nt" else 0
DETACHED = 0x00000008 if os.name == "nt" else 0


def log(msg):
    timestamp = datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    entry = f"[{timestamp}] [Watchdog] {msg}\n"
    try:
        with open(LOG_FILE, "a", encoding="utf-8") as f:
            f.write(entry)
    except Exception:
        pass
    if sys.stdout:
        try:
            sys.stdout.write(entry)
            sys.stdout.flush()
        except Exception:
            pass


def is_server_healthy(timeout=3):
    try:
        req = urllib.request.Request("http://127.0.0.1:5050/ping")
        with urllib.request.urlopen(req, timeout=timeout) as response:
            if response.status == 200:
                data = json.loads(response.read().decode("utf-8"))
                return data.get("status") == "success"
    except Exception:
        pass
    return False


def kill_stuck_server():
    try:
        output = subprocess.check_output("netstat -ano -p tcp", shell=True, text=True, creationflags=NO_WIN)
        for line in output.splitlines():
            if ":5050" in line and "LISTENING" in line:
                parts = line.strip().split()
                pid = parts[-1]
                if pid.isdigit() and int(pid) != os.getpid():
                    log(f"Killing unresponsive server process PID {pid}...")
                    subprocess.run(f"taskkill /F /PID {pid}", shell=True, capture_output=True, creationflags=NO_WIN)
    except Exception as e:
        log(f"Error while killing stuck process: {e}")


def start_server():
    log(f"Starting PC Controller Server: {PYTHONW_PATH} {SERVER_SCRIPT}")
    try:
        subprocess.Popen(
            [PYTHONW_PATH, SERVER_SCRIPT],
            cwd=SERVER_DIR,
            creationflags=NO_WIN | DETACHED,
            close_fds=True,
        )
        time.sleep(2.5)
        if is_server_healthy():
            log("PC Controller Server started and healthy.")
            return True
        log("Server launched; awaiting readiness on next check.")
        return False
    except Exception as e:
        log(f"Failed to start server: {e}")
        return False


def check_and_repair():
    if not is_server_healthy():
        time.sleep(2)
        if not is_server_healthy():
            log("Server down. Initiating recovery...")
            kill_stuck_server()
            time.sleep(1)
            start_server()
            return False
    return True


def main():
    if "--once" in sys.argv:
        healthy = check_and_repair()
        sys.exit(0 if healthy else 1)

    log("Watchdog service started (v3.0.0). Monitoring port 5050 every 10s...")
    consecutive_failures = 0

    while True:
        try:
            if is_server_healthy():
                consecutive_failures = 0
            else:
                consecutive_failures += 1
                log(f"Health check failed (count: {consecutive_failures})")
                if consecutive_failures >= 2:
                    log("Server unresponsive after 2 checks. Restarting...")
                    kill_stuck_server()
                    time.sleep(1)
                    start_server()
                    consecutive_failures = 0
        except Exception as e:
            log(f"Watchdog loop error: {e}")
        time.sleep(10)


if __name__ == "__main__":
    main()
