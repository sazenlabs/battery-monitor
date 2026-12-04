# Install Battery Monitor

Needs Windows 10/11 x64, the .NET 10 Desktop Runtime and the WebView2 runtime (both already on this machine).
Use `-SelfContained` on `build\publish.ps1` to bundle the runtime instead.

## Install
In a PowerShell window in this folder:

    .\install.ps1

It builds, asks for administrator rights once (UAC), copies the program to `C:\Program Files\BatteryMonitor`,
registers and starts the `BatteryMonitor` service (LocalSystem, delayed auto-start, restarts after a failure),
checks that the pipe answers, and makes the tray start at your sign-in.

Options: `-WhatIf` (print every step, change nothing), `-NoBuild` (use the existing `publish\` folder),
`-ImportDevData` (copy `.devdata\data.db` and `rules.json` if there is no database yet).

## Update
Run `.\install.ps1` again. It stops the tray and service, replaces the files and starts them again.
Data is kept.

## Uninstall
    .\uninstall.ps1             # keeps your data
    .\uninstall.ps1 -RemoveData # also deletes C:\ProgramData\BatteryMonitor

## Where things are
- Program: `C:\Program Files\BatteryMonitor\{Service,Tray}`
- Data (database `data.db`, `rules.json`, `reports\`): `C:\ProgramData\BatteryMonitor` (SYSTEM and Administrators full, installing user read)
- Tray window size and WebView2 cache: `%LOCALAPPDATA%\BatteryMonitor`

## Logs
Event Viewer > Windows Logs > Application, source `BatteryMonitor` (Information and above).
In a dev console run the service logs to the console instead.

## Security
Anyone signed in locally can read data over the pipe. Stopping or suspending a process, saving rules and changing
startup items is allowed only for the user signed in at the screen, or an elevated administrator.
Non-admins can only stop their own processes; elevated administrators can stop others (protected processes never).
Network clients are refused.
