@echo off
cd /d "%~dp0"
if not exist ".venv\Scripts\python.exe" (
    echo .venv not found. Install the dependencies first.
    pause
    exit /b 1
)
set "PYTHONUTF8=1"
set "PYTHONUNBUFFERED=1"
".venv\Scripts\python.exe" xtts_server.py
if errorlevel 1 pause
