@echo off
setlocal

set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set ROOT=%~dp0
set BIN=%ROOT%bin

if not exist "%CSC%" (
    echo ERROR: csc.exe not found at %CSC%
    exit /b 1
)
if not exist "%BIN%" mkdir "%BIN%"

echo Building GameMaster.exe ...
"%CSC%" /nologo /target:winexe /platform:x64 /unsafe /optimize+ ^
    /win32manifest:"%ROOT%app.manifest" ^
    /out:"%BIN%\GameMaster.exe" ^
    /reference:System.dll ^
    /reference:System.Drawing.dll ^
    /reference:System.Windows.Forms.dll ^
    /reference:System.Xml.dll ^
    "%ROOT%src\*.cs"
if errorlevel 1 (
    echo BUILD FAILED: GameMaster
    exit /b 1
)

echo Building DummyTarget.exe ...
"%CSC%" /nologo /target:exe /platform:x64 /optimize+ ^
    /out:"%BIN%\DummyTarget.exe" ^
    /reference:System.dll ^
    "%ROOT%tools\DummyTarget.cs"
if errorlevel 1 (
    echo BUILD FAILED: DummyTarget
    exit /b 1
)

rem  Test binaries are built only with "build.bat test". They link the engine
rem  sources directly so they exercise the same code the GUI runs.
if /i not "%~1"=="test" goto :done

set ENGINE="%ROOT%src\Native.cs" "%ROOT%src\ProcessMemory.cs" "%ROOT%src\ScanEngine.cs"

echo Building Harness.exe ...
"%CSC%" /nologo /target:exe /platform:x64 /unsafe /out:"%BIN%\Harness.exe" ^
    /reference:System.dll "%ROOT%tests\Harness.cs" %ENGINE%
if errorlevel 1 (
    echo BUILD FAILED: Harness
    exit /b 1
)

echo Building PerfProbe.exe ...
"%CSC%" /nologo /target:exe /platform:x64 /unsafe /out:"%BIN%\PerfProbe.exe" ^
    /reference:System.dll "%ROOT%tests\PerfProbe.cs" %ENGINE%
if errorlevel 1 (
    echo BUILD FAILED: PerfProbe
    exit /b 1
)

echo Building NearbyProbe.exe ...
"%CSC%" /nologo /target:exe /platform:x64 /unsafe /out:"%BIN%\NearbyProbe.exe" ^
    /reference:System.dll "%ROOT%tests\NearbyProbe.cs" %ENGINE%
if errorlevel 1 (
    echo BUILD FAILED: NearbyProbe
    exit /b 1
)

echo Building ProcessListProbe.exe ...
"%CSC%" /nologo /target:exe /platform:x64 /unsafe /out:"%BIN%\ProcessListProbe.exe" ^
    /reference:System.dll "%ROOT%tests\ProcessListProbe.cs" %ENGINE%
if errorlevel 1 (
    echo BUILD FAILED: ProcessListProbe
    exit /b 1
)

echo Building SaveDataProbe.exe ...
"%CSC%" /nologo /target:exe /platform:x64 /unsafe /out:"%BIN%\SaveDataProbe.exe" ^
    /reference:System.dll /reference:System.Xml.dll ^
    "%ROOT%tests\SaveDataProbe.cs" "%ROOT%src\SaveData.cs" %ENGINE%
if errorlevel 1 (
    echo BUILD FAILED: SaveDataProbe
    exit /b 1
)

:done
echo.
echo Build OK  -^>  %BIN%
endlocal
