# WinRepair

A tiny, transparent Windows maintenance tool — plain C#, no downloads, no telemetry.

WinRepair is a single ~75 KB executable compiled with the .NET Framework C#
compiler that ships with Windows. It does four jobs from one resizable window:

| Feature | What it does |
|---|---|
| **Check System Health** | Runs `DISM /Online /Cleanup-Image /CheckHealth` |
| **Repair System Image** | Runs `DISM /Online /Cleanup-Image /RestoreHealth`, with optional `sfc /scannow` afterwards |
| **Check for Updates** | Searches the Windows Update Agent for updates that are not yet installed; you pick which ones to install |
| **Driver Repair** | Lists problem devices and attempts to re-enable/reinstall them |
| **Driver Inventory** | Scans every installed driver via WMI (`Win32_PnPSignedDriver` + `Win32_PnPEntity`): hardware ID (`PCI\VEN_xxxx&DEV_xxxx`), manufacturer, version, and signature status — exportable to CSV |

## Why it exists

Windows already ships every tool WinRepair uses. This app just puts them in
one window, shows you the real output, and never hides anything. No driver
database, no account, no network calls except the Windows Update Agent you
explicitly trigger.

## Building

Requirements: Windows 7 SP1+ with the .NET Framework C# compiler (ships with
Windows 8+; optional on Windows 7). Nothing to install.

```bat
build_exe.cmd      &rem builds WinRepair.exe
build_setup.cmd    &rem builds WinRepair-Setup.exe (UAC installer)
```

The setup exe compiles the app **on the user's machine** from the `src\`
folder — ship `WinRepair-Setup.exe` together with `src\`.

## Where things live

- Program files: `%ProgramFiles%\WinRepair\`
- Settings: `%APPDATA%\.WinRepair\WinRepair.config` (per user)
- Log: `%APPDATA%\.WinRepair\WinRepair.log` (per user)

## Source layout

```
src/Program.cs       main application (WinForms UI + DISM/SFC/WMI logic)
src/AssemblyInfo.cs  assembly identity and version (bump here)
src/app.manifest     UAC manifest (requires admin)
src/Setup.cs         installer (WinRepair-Setup.exe)
src/Uninstall.cs     uninstaller (UnWinRepair.exe)
```

## Version history

- **1.8.0.0** — Driver Inventory tab: full hardware-ID + signature scan, CSV export
- **1.7.0.0** — renamed to WinRepair; C# installer; per-user config/log
- **1.6.0.0** — Driver Repair tab; dark mode; hardware-ID driver matching
- **1.5.0.0** — initial compiled application

## License

[MIT](LICENSE) — free to use, modify, and distribute; keep the copyright notice.