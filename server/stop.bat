@echo off
cd /d "%~dp0"
title PC Controller - Stop Server

echo ========================================================
echo          PC Controller Windows Server - Stopping
echo ========================================================
echo.

powershell -NoProfile -ExecutionPolicy Bypass -Command "$procs = Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like '*server.py*' -or $_.CommandLine -like '*watchdog.py*' -or $_.Name -eq 'PCRemoteUI.exe' }; if ($procs) { $procs | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }; Write-Host '[OK] PC Controller Server, Watchdog, and Glass UI stopped.' -ForegroundColor Green } else { Write-Host '[INFO] No running PC Controller processes were found.' -ForegroundColor Yellow }"

echo.
echo ========================================================
timeout /t 3 >nul
