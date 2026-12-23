@echo off
setlocal
set "PS1=%~dp0Pair-Phone.ps1"
if not exist "%PS1%" (
  echo Pair-Phone.ps1 not found. Keep it in the same folder as Pair-Phone.cmd.
  pause
  exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%PS1%" %*
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
  echo.
  echo Pairing script exited with code %RC%.
  pause
)
exit /b %RC%