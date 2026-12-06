@echo off
rem LumenBox: Windows runs this file as SYSTEM when setup finishes.
if not exist C:\LumenBox mkdir C:\LumenBox
powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\LumenBox\setup.ps1 -Stage Machine >> C:\LumenBox\setupcomplete.log 2>&1
exit /b 0
