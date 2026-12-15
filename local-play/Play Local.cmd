@echo off
setlocal
echo Dead Cells - Local co-op
echo.
echo 1. Shared keyboard (WASD and arrows with digits or numpad)
echo 2. Keyboard and one XInput controller
echo 3. Two XInput controllers
choice /c 123 /n /m "Controls [1-3]? "
if errorlevel 3 (set "mode=pads") else if errorlevel 2 (set "mode=mixed") else (set "mode=keyboard")
echo.
choice /c 123 /n /m "1. One window   2. Two monitors   3. Separate windows [1-3]? "
if errorlevel 3 (set "layout=split") else if errorlevel 2 (set "layout=monitors") else (set "layout=single")
echo.
echo 1. Choose in Player 1's lobby
echo 2. Continue local run (opens lobby if unavailable)
echo 3. Start new local run (replaces current local run)
choice /c 123 /n /m "Start [1-3]? "
if errorlevel 3 (set "run=new") else if errorlevel 2 (set "run=continue") else (set "run=lobby")
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-LocalCoop.ps1" -Controls "%mode%" -Layout "%layout%" -Run "%run%"
if errorlevel 1 pause
