@echo off
setlocal

rem  Build the two exes and zip them the way a release ships them.
rem    package.bat            -> dist\GameMaster-v0.0.0-dev-win64.zip
rem    package.bat v1.0.0     -> dist\GameMaster-v1.0.0-win64.zip
rem  The release workflow calls this with the pushed tag as the argument.

set ROOT=%~dp0
set VERSION=%~1
if "%VERSION%"=="" set VERSION=v0.0.0-dev

set STAGE=%ROOT%dist\GameMaster-%VERSION%-win64
set ZIP=%ROOT%dist\GameMaster-%VERSION%-win64.zip

call "%ROOT%build.bat"
if errorlevel 1 (
    echo PACKAGE FAILED: build
    exit /b 1
)

if exist "%STAGE%" rmdir /s /q "%STAGE%"
mkdir "%STAGE%" || exit /b 1

copy /y "%ROOT%bin\GameMaster.exe"   "%STAGE%" >nul || exit /b 1
copy /y "%ROOT%bin\DummyTarget.exe"  "%STAGE%" >nul || exit /b 1
copy /y "%ROOT%README.md"            "%STAGE%" >nul || exit /b 1

rem  Compress-Archive ships with Windows (PowerShell 5+), so packaging needs no extra tooling.
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
    "Compress-Archive -Path '%STAGE%\*' -DestinationPath '%ZIP%' -Force"
if errorlevel 1 (
    echo PACKAGE FAILED: Compress-Archive
    exit /b 1
)

echo.
echo Packaged  -^>  %ZIP%
endlocal
