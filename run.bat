@echo off
setlocal

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"
set "COVE_EXE=%ROOT%\target\release\cove-lite.exe"

if not exist "%COVE_EXE%" (
  echo [cove-lite] exe not found: "%COVE_EXE%"
  echo Please build release first: cargo build --release
  exit /b 1
)

if "%~1"=="" (
  set /p "PROMPT=Input task prompt: "
) else (
  set "PROMPT=%*"
)

if "%PROMPT%"=="" (
  echo Empty prompt. Cancelled.
  exit /b 1
)

pushd "%ROOT%" >nul
"%COVE_EXE%" run --workspace "%ROOT%" --prompt "%PROMPT%"
set "CODE=%ERRORLEVEL%"
popd >nul

exit /b %CODE%
