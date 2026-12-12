@echo off
setlocal EnableExtensions
set "ROOT=%~dp0"
cd /d "%ROOT%"

echo [1/3] Checking Python + pywebview...
set "PY="
for %%P in (
  "%LOCALAPPDATA%\Programs\Python\Python314\pythonw.exe"
  "%LOCALAPPDATA%\Programs\Python\Python313\pythonw.exe"
  "%LOCALAPPDATA%\Programs\Python\Python312\pythonw.exe"
  "%LOCALAPPDATA%\Programs\Python\Python311\pythonw.exe"
) do (
  if not defined PY if exist "%%~P" (
    "%%~P" -c "import webview" >nul 2>&1 && set "PY=%%~P"
  )
)

if not defined PY (
  echo    pywebview not found. Installing with pip...
  where py >nul 2>&1 && py -3 -m pip install --upgrade pywebview pillow
  if errorlevel 1 (
    where python >nul 2>&1 && python -m pip install --upgrade pywebview pillow
  )
  for %%P in (
    "%LOCALAPPDATA%\Programs\Python\Python314\pythonw.exe"
    "%LOCALAPPDATA%\Programs\Python\Python313\pythonw.exe"
    "%LOCALAPPDATA%\Programs\Python\Python312\pythonw.exe"
    "%LOCALAPPDATA%\Programs\Python\Python311\pythonw.exe"
  ) do (
    if not defined PY if exist "%%~P" (
      "%%~P" -c "import webview" >nul 2>&1 && set "PY=%%~P"
    )
  )
)

if not defined PY (
  echo    Python 3.11+ with pywebview is required: pip install pywebview pillow
  pause
  exit /b 1
)

echo [2/3] Checking engine build...
set "ENGINE_EXE=%ROOT%engine\bin\Release\net10.0-windows\DirectPassEngine.exe"
if not exist "%ENGINE_EXE%" (
  where dotnet >nul 2>&1
  if errorlevel 1 (
    echo    .NET SDK 10 not found. Install it from https://dot.net
    pause
    exit /b 1
  )
  dotnet build "%ROOT%engine\DirectPassEngine.csproj" -c Release --nologo -v quiet
  if errorlevel 1 (
    echo    Engine build failed.
    pause
    exit /b 1
  )
)

echo [3/3] Starting DirectPass (admin prompt expected)...
start "" "%PY%" "%ROOT%app.py"
exit /b 0
