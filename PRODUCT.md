# Product

<!-- impeccable:product-schema 1 -->

## Platform

web

(Windows desktop app. The dashboard and tray flyout are HTML rendered in WebView2 inside a .NET 8 host, so web design rules apply. Windows 11 conventions such as tray flyouts, Segoe UI Variable and Mica are the native expectation.)

## Stack
C# / .NET 8: a LocalSystem Windows service (collector), a WinForms tray app, and a WebView2 dashboard (local HTML/JS, offline). Data is stored in SQLite. Current phase: HTML mockup only; nothing is being built yet.

## Users
One person on their own Lenovo Windows 11 laptop. They are technical: they run coding agents, Java build tools, rclone/MEGA sync, Brave, Teams and Power BI work. The battery drains fast and Windows doesn't show where the energy goes. They look at it in short moments ("why is it at 40 % already?") and in reviews ("what drained it this week?").

## Product Purpose
Show where the battery goes and act on it. Shows battery % by hour, day and week; charging and draining sessions; drain rate in %/h and watts; and which app, process, child process, hidden process or service caused the drain. Covers drain during sleep and what woke the laptop. Success means the user can name the culprit within seconds and fix it from the same place.

## Positioning
Measures real battery watts every 30 s and splits that energy across the full process tree, including elevated, hidden and svchost-hosted services. Every drop on the timeline can be clicked to show who caused it, and the kill, suspend or rule action is right there. Windows' own battery-usage page only shows apps over coarse ranges and never covers sleep.

## Operating Context
Runs on battery during a workday. Lenovo laptop with classic S3 sleep (no Modern Standby): nothing runs while asleep, so sleep drain is hardware drain plus wakes. Real incident that prompted the app: a stuck `find.exe` scanning the whole drive used about 3.6 h of CPU; two Java (Gradle-type) daemons were using about 4.5 GB of RAM; rclone dedupe jobs were left running.

## Capabilities and Constraints
- Timeline: hour, day, week and custom ranges; charging, draining and asleep periods; %/h and W.
- Click a slice of the timeline to see the energy ranking for that period.
- Apps view: grouped by app, expandable into the process tree; Brave/Edge child processes typed as renderer, GPU or extension; tags for background, hidden, elevated and service.
- Sleep view: each sleep session with duration, % lost, %/h and wake source; disable a device's wake permission.
- Health: design vs full-charge capacity, cycle count, wear trend.
- Alerts: drain over X %/h, stuck process, unexpected wake, 80 %/20 %. Daily 9 pm summary; weekly Monday report and CSV export.
- Battery-saver on unplug: switch power plan, suspend or kill listed apps, restore on AC.
- Stuck-process rules: notify, one-click kill, auto-kill only for listed processes. Protected list: system processes, explorer, claude, rclone.
- Unusual-drain detection against a per-hour-of-week baseline; time-left predictor with what-if; startup audit with reversible disable; charging habits (time at 100 %, Lenovo Conservation Mode reminder); screen-on vs screen-off split.
- Per-process energy is an **estimate** (CPU, I/O and GPU weighted against measured battery mWh) and must be labelled as one.

## Evidence on Hand
No real data yet. Mockups use synthetic data based on the real incident (find.exe, java ×2, rclone, Brave, Teams, msedgewebview2, claude, TrafficMonitor, OpenCode), labelled as sample data.

## Product Principles
- Culprit in seconds: every view answers "what drained it" before anything else.
- Measure, then estimate honestly: battery watts are measured; per-app shares are labelled estimates.
- Act where you look: kill, suspend, rule or disable sits next to the evidence, and anything destructive needs confirmation and can be undone where possible.
- Never touch the protected list automatically.
- Quiet by default: the monitor itself must cost under 1 % CPU, and alerts are rare and specific.

## Accessibility & Inclusion
Follows Windows light and dark theme and system text scaling; keyboard navigable; charts are not colour-only (charging, draining and asleep differ by pattern and label too).
