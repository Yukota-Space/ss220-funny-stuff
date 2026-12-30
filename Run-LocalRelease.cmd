@echo off
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Run-LocalRelease.ps1" %*
pause