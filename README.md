# Battery Monitor

A Windows laptop battery monitor that shows **where the battery goes** and lets you act on it.

Windows' own battery page shows apps over coarse ranges and never covers sleep. Battery Monitor measures the real
battery draw every 30 seconds, splits that energy across every process (including hidden, elevated and
svchost-hosted services), and puts Suspend / Kill / rules right next to the evidence.

## What it does
- **Statement**: battery % over the last hour, day or week, with asleep and on-AC periods. Drag across the line to
  itemise any span: energy per app, its share, and how many battery percent it cost. Hover the line for time, % and watts.
- **Processes**: a live, Task Manager-style list grouped by app, sorted by power now, with Background / Service /
  Hidden / Elevated tags and Suspend / Kill (protected processes are never touched).
- **Sleep**: every sleep with % lost, %/h, wake source and hibernate.
- **Health**: design vs full-charge capacity, cycle count, wear history (from `powercfg /batteryreport`).
- **Startup**: Run keys, Startup folders, logon tasks and auto services, with reversible disable.
- **Charging**: charging sessions and habits.
- **Rules and alerts**: fast drain, stuck process, unexpected wake, 80 % / 20 %, optional auto-kill and a battery
  saver on unplug. Daily summary, weekly report and CSV export.

Per-app energy is an **estimate**: 70 % of the measured energy is split by CPU time (plus I/O and GPU), and 30 % is
shown as "Screen & system". Totals are measured at the battery.

## How it is built
- `src/BatteryMonitor.Service`: the collector, a LocalSystem Windows service. It samples every 30 s, stores data in
  SQLite (`C:\ProgramData\BatteryMonitor\data.db`) and answers a local named pipe (`BatteryMonitor.v1`).
- `src/BatteryMonitor.Tray`: a WinForms tray app hosting a WebView2 dashboard (`wwwroot/`, plain HTML/CSS/JS, offline).
- `src/BatteryMonitor.Shared`: models, database access and the pipe protocol.
- `tests/BatteryMonitor.Tests`: xUnit tests.
- `mockup/index.html`: the original design mockup. `DESIGN.md` and `PRODUCT.md` describe the design and the product.

The pipe allows reads for any local user. Changes (kill, suspend, rules, startup) are only allowed for the user at
the screen or an elevated administrator, and non-admins can only stop their own processes. Network clients are refused.

## Requirements
Windows 10/11 x64, the .NET 10 SDK (to build), the .NET 10 Desktop Runtime and the WebView2 runtime.
Battery readings use `GetSystemPowerStatus` and `CallNtPowerInformation`, so it needs a laptop with a battery.

## Build and test
    dotnet build BatteryMonitor.slnx
    dotnet test tests/BatteryMonitor.Tests

## Install
See [INSTALL.md](INSTALL.md). In short, from an elevated-capable PowerShell in the repo folder:

    .\install.ps1

## Fonts
The dashboard uses [Archivo](https://fonts.google.com/specimen/Archivo) (SIL Open Font License 1.1), bundled in
`assets/fonts` and `src/BatteryMonitor.Tray/wwwroot/fonts`.

## License
MIT. See [LICENSE](LICENSE).
