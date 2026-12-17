@echo off
rem Builds WinRepair-Setup.exe from src\Setup.cs using the .NET Framework
rem C# compiler that ships with Windows. No downloads, no package installs.
rem Double-click this file (or run it from a terminal) to rebuild after
rem any source change, then ship the new exe to users.
setlocal
cd /d "%~dp0"

set "CSC="
if exist "%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not defined CSC if exist "%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"

if not defined CSC (
    echo ERROR: csc.exe was not found. This build needs the .NET Framework
    echo compiler that normally ships with Windows.
    pause
    exit /b 1
)

"%CSC%" /nologo /target:exe /platform:anycpu /out:"WinRepair-Setup.exe"^
  /reference:System.dll /reference:System.Core.dll^
  src\Setup.cs

if errorlevel 1 (
    echo.
    echo BUILD FAILED - see compiler errors above.
    pause
    exit /b 1
)

echo.
echo Built WinRepair-Setup.exe successfully.
if "%~1"=="" pause