@echo off
setlocal
set "APP_DIR=%~dp0"
set "PY="

for %%P in (
  "%LOCALAPPDATA%\Programs\Python\Python314\pythonw.exe"
  "%LOCALAPPDATA%\Programs\Python\Python313\pythonw.exe"
  "%LOCALAPPDATA%\Programs\Python\Python312\pythonw.exe"
) do (
  if not defined PY if exist "%%~P" (
    "%%~P" -c "import webview" >nul 2>&1 && set "PY=%%~P"
  )
)

if not defined PY (
  echo Python with pywebview was not found. Install via: pip install pywebview pillow
  pause
  exit /b 1
)

start "" "%PY%" "%APP_DIR%app.py"
exit /b 0
