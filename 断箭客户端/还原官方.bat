@echo off
rem Restore the game to official (undo the local-server URL patch).
rem
rem 2026-12-05: the old version did
rem     set "GAME=%HERE%.."
rem     powershell ... metapatch.ps1 restore -Game "%GAME%"
rem and then printed "Restored to official" **without checking the exit code**.
rem Two failures came out of that (both measured):
rem   * this folder is not always next to the game (the server package never is)
rem     -> metapatch printed "GAME NOT FOUND" (exit 4) and the .bat still said "Restored".
rem   * a patch made by the other package (or a stale delta shipped in the zip)
rem     -> metapatch refused, and the .bat still said "Restored".
rem Now: use this folder's parent only when it really holds BrokenArrow.exe, otherwise let
rem metapatch auto-detect the Steam install, and always report the real exit code.
setlocal EnableExtensions
set "HERE=%~dp0"
set "GAMEARG="
for %%I in ("%HERE%..") do if exist "%%~fI\BrokenArrow.exe" set GAMEARG=-Game "%%~fI"
taskkill /IM BaGate.exe /F >nul 2>&1
if not exist "%HERE%metapatch.ps1" (
  echo [FAIL] metapatch.ps1 is missing next to this file.
  pause
  exit /b 2
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%HERE%metapatch.ps1" restore %GAMEARG%
set "RC=%ERRORLEVEL%"
echo.
if "%RC%"=="0" (
  echo Restored to official. You can now launch the game normally ^(online^).
) else (
  if "%RC%"=="4" (
    echo [FAIL] Could not find the game folder ^(exit 4^).
    echo        Put this folder next to BrokenArrow.exe, or install the game through Steam.
  ) else (
    echo [FAIL] Restore did not run ^(exit %RC%^) - read the message above.
    echo        If it says the file is patched but the delta is unusable, use Steam:
    echo        Steam - Broken Arrow - Properties - Installed Files - Verify integrity.
  )
)
pause
exit /b %RC%
