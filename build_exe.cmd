@echo off
rem Builds WinRepair.exe from src\Program.cs using the .NET Framework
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

"%CSC%" /nologo /target:winexe /platform:anycpu /out:"WinRepair.exe"^
  /win32manifest:"src\app.manifest"^
  /reference:System.dll /reference:System.Core.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll^
  src\Program.cs src\AssemblyInfo.cs

if errorlevel 1 (
    echo.
    echo BUILD FAILED - see compiler errors above.
    pause
    exit /b 1
)

echo.
echo Built WinRepair.exe successfully.
echo Version is set in src\AssemblyInfo.cs - bump it before publishing an update.
if "%~1"=="" pause