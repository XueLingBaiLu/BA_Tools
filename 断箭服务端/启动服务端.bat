@echo off
setlocal EnableExtensions
set "HERE=%~dp0"
set "DOTNET_BUNDLE_EXTRACT_BASE_DIR=%HERE%_gate_extract"
set "IP="
set /p IP=Enter THIS machine LAN/virtual IP (Enter=config/default):
if "%IP%"=="" if exist "%HERE%config.txt" set /p IP=<"%HERE%config.txt"
if "%IP%"=="" set "IP=192.168.0.105"
echo [1/3] patch official API -^> local gate ...
powershell -NoProfile -ExecutionPolicy Bypass -File "%HERE%metapatch.ps1" apply
echo [2/3] start BaGate (official-auth, lobby-host=%IP%) ...
start "BaGate" "%HERE%BaGate.exe" --port 5000 --official-auth --lobby-host=127.0.0.1
echo [3/3] start BaServer lobby+room (room-host=%IP%) ...
start "BaServer-lobby" "%HERE%BaServer.exe" --role=lobby --port=30298 --room-host=%IP%
start "BaServer-room" "%HERE%BaServer.exe" --role=room --port=30299 --room-host=%IP%
echo.
echo Server + gate up, API patched. Launch game MANUALLY (Steam -^> Anti-Cheat Disabled) and host a lobby.
echo Joiners: run CLIENT pack with config.txt = %IP%.
echo To revert API: »¹Ô­¹Ù·½.bat
pause