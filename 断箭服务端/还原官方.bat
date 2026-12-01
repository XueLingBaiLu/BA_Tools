@echo off
setlocal EnableExtensions
set "HERE=%~dp0"
set "GAME=%HERE%.."
taskkill /IM BaGate.exe /F >nul 2>&1
powershell -NoProfile -ExecutionPolicy Bypass -File "%HERE%metapatch.ps1" restore -Game "%GAME%"
echo.
echo Restored to official. You can now launch the game normally (online).
pause