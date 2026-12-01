@echo off
setlocal EnableExtensions
set "HERE=%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%HERE%publish\BA_Client\metapatch.ps1" restore
echo.
echo Restored to official API.
pause