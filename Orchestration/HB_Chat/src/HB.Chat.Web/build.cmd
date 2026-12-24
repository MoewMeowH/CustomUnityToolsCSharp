@echo off
rem ============================================================================
rem  Builds the React screen into ..\HB.Chat\wwwroot\v2. Called by HB_Chat.bat and HB_Chat_Desktop.bat.
rem  Installs packages only when package-lock.json changed since the last install.
rem  Exit code: 0 = built, 1 = install or build failed, 2 = no Node. On failure the last good build stays.
rem ============================================================================
setlocal EnableExtensions
cd /d "%~dp0"

where node >nul 2>nul
if errorlevel 1 (
    echo [WARN] Node.js was not found on PATH, so the new screen ^(/v2^) was not built. The app itself still works.
    exit /b 2
)

fc /b package-lock.json node_modules\.hb-lock >nul 2>nul
if not errorlevel 1 goto :build
echo [Build] new screen: installing packages...
rem --include=dev: vite and typescript are dev packages, and NODE_ENV=production would skip them.
call npm ci --include=dev --ignore-scripts --no-audit --no-fund --loglevel=error
if errorlevel 1 goto :fail
copy /y package-lock.json node_modules\.hb-lock >nul

:build
echo [Build] new screen...
call npm run build --silent -- --logLevel warn
if errorlevel 1 goto :fail
exit /b 0

:fail
rem Forget the installed mark, so the next run installs again in case node_modules is broken.
del node_modules\.hb-lock >nul 2>nul
echo [WARN] The new screen ^(/v2^) was not built - see the messages above. The app itself still works.
exit /b 1
