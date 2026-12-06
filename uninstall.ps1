<#
.SYNOPSIS
  Removes Battery Monitor: tray, service, autostart entry and Program Files folder.
.PARAMETER RemoveData  Also delete C:\ProgramData\BatteryMonitor (database, rules, reports). Kept by default.
.PARAMETER WhatIf      Only print what would be done.
.PARAMETER UserSid     Internal: SID of the user who started the uninstall.
.PARAMETER Elevated    Internal: set on the elevated re-launch.
#>
[CmdletBinding()]
param(
    [switch]$RemoveData,
    [switch]$WhatIf,
    [string]$UserSid,
    [switch]$Elevated
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'BatteryMonitor'
$InstallDir  = Join-Path $env:ProgramFiles 'BatteryMonitor'
$DataDir     = Join-Path $env:ProgramData 'BatteryMonitor'
$RunKeyPath  = 'Software\Microsoft\Windows\CurrentVersion\Run'

function Act([string]$Description, [scriptblock]$Body) {
    if ($WhatIf) { Write-Host "[WhatIf] $Description"; return }
    Write-Host "-> $Description"
    & $Body
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$isAdmin  = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $UserSid) { $UserSid = $identity.User.Value }

if (-not $isAdmin -and -not $WhatIf) {
    Write-Host 'Administrator rights are needed. Asking once...'
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-UserSid', $UserSid, '-Elevated')
    if ($RemoveData) { $argList += '-RemoveData' }
    try {
        $p = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList $argList -Verb RunAs -Wait -PassThru
        if ($p.ExitCode -ne 0) { Write-Host "The elevated uninstall failed (exit $($p.ExitCode))." -ForegroundColor Red; exit $p.ExitCode }
    }
    catch { Write-Error 'Elevation was cancelled or failed; nothing was removed.'; exit 1 }
    return
}
if (-not $isAdmin) { Write-Host '[WhatIf] Would ask for administrator rights once (UAC) and continue elevated.' }

try {
    Act 'Stop the tray app if it is running, and wait until it has exited' {
        $tray = Get-Process -Name 'BatteryMonitor.Tray' -ErrorAction SilentlyContinue
        if ($tray) { $tray | Stop-Process -Force; $tray | Wait-Process -Timeout 15 -ErrorAction SilentlyContinue }
    }

    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($svc) {
        Act "Stop the $ServiceName service (it resumes anything battery saver suspended)" {
            if ($svc.Status -ne 'Stopped') {
                Stop-Service -Name $ServiceName -Force
                (Get-Service $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
            }
        }
        Act "Delete the $ServiceName service" {
            & sc.exe delete $ServiceName | Out-Null
            $deadline = (Get-Date).AddSeconds(15)
            while ((Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
        }
    } else {
        Write-Host "[skip] service $ServiceName is not installed."
    }

    $runKey = "Registry::HKEY_USERS\$UserSid\$RunKeyPath"
    Act "Remove the autostart value $runKey\BatteryMonitor" {
        if (Get-ItemProperty -Path $runKey -Name 'BatteryMonitor' -ErrorAction SilentlyContinue) {
            Remove-ItemProperty -Path $runKey -Name 'BatteryMonitor' -Force
        }
    }

    Act 'Remove the Event Log source "BatteryMonitor"' {
        if ([System.Diagnostics.EventLog]::SourceExists('BatteryMonitor')) {
            [System.Diagnostics.EventLog]::DeleteEventSource('BatteryMonitor')
        }
    }

    Act "Delete $InstallDir" {
        if (Test-Path $InstallDir) { Remove-Item $InstallDir -Recurse -Force }
    }

    if ($RemoveData) {
        Act "Delete the data folder $DataDir (database, rules, reports)" {
            if (Test-Path $DataDir) { Remove-Item $DataDir -Recurse -Force }
        }
    } else {
        Write-Host "Kept $DataDir (use -RemoveData to delete it)."
    }

    Write-Host ''
    Write-Host 'Battery Monitor removed.' -ForegroundColor Cyan
    if ($WhatIf) { Write-Host 'WhatIf: nothing was changed.' -ForegroundColor Yellow }
}
catch {
    Write-Host "UNINSTALL FAILED: $($_.Exception.Message)" -ForegroundColor Red
    $failed = $true
}
finally {
    if ($Elevated) { Read-Host 'Press Enter to close this window' | Out-Null }
}
if ($failed) { exit 1 }
