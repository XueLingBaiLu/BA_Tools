@echo off
setlocal EnableExtensions
set "HERE=%~dp0"
set "DOTNET_BUNDLE_EXTRACT_BASE_DIR=%HERE%_gate_extract"
set "GAME=%HERE%.."
set "IP="
set /p IP=Enter HOST LAN/virtual IP (Enter=config/default):
if "%IP%"=="" if exist "%HERE%config.txt" set /p IP=<"%HERE%config.txt"
if "%IP%"=="" set "IP=192.168.0.105"
echo [1/2] patch client REST to local gate (game root = %GAME%)
powershell -NoProfile -ExecutionPolicy Bypass -File "%HERE%metapatch.ps1" apply -Game "%GAME%"
if errorlevel 1 ( echo PATCH FAILED - see above. & pause & exit /b 1 )
echo [2/2] start BaGate (official-auth, lobby-host=%IP%)
start "BaGate" "%HERE%BaGate.exe" --port 5000 --official-auth --lobby-host %IP%
echo.
echo DONE. Now launch the game MANUALLY: Steam -^> Anti-Cheat Disabled.
echo Then Multiplayer -^> lobby browser -^> join the host lobby.
echo (server IP is read from config.txt; edit it if your server LAN IP differs)
pause