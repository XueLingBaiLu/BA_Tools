@echo off
setlocal
set "HERE=%~dp0"
set "DOTNET_BUNDLE_EXTRACT_BASE_DIR=%HERE%_gate_extract"
powershell -NoProfile -ExecutionPolicy Bypass -File "%HERE%launcher-server.ps1"
