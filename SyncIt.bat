@echo off
setlocal
set "APP_EXE=%LOCALAPPDATA%\Programs\SyncIt\SyncIt.exe"
if not exist "%APP_EXE%" (
    echo SyncIt is not installed. Run the installer first.
    exit /b 1
)
start "" "%APP_EXE%"
