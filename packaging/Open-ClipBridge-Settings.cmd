@echo off
setlocal
set "EXE=%~dp0ClipBridge.exe"
if not exist "%EXE%" (
  echo ClipBridge.exe not found. Keep this file in the dist folder.
  pause
  exit /b 1
)
start "" "%EXE%" --settings