@echo off
rem  Launches the tkinter window without a console window.
setlocal
cd /d "%~dp0"
where pythonw >nul 2>nul
if errorlevel 1 (
    echo pythonw.exe was not found on PATH. Run: python -m gamemaster gui
    pause
    exit /b 1
)
start "" pythonw -m gamemaster gui
endlocal
