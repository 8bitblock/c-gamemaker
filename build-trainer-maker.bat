@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\build-trainer-maker.ps1" %*
set EXITCODE=%ERRORLEVEL%
if not "%EXITCODE%"=="0" (
  echo.
  echo Trainer Maker build failed with exit code %EXITCODE%.
  pause
)
exit /b %EXITCODE%
