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

# Paths under $Root (and $Root itself) that someone other than this user, SYSTEM, Administrators or TrustedInstaller
# can change. The install runs files from this folder as administrator and LocalSystem, so another user who can write
# here could take over the machine. Returns "path: who" lines; empty when only trusted accounts can write.
function Get-ForeignWriters([string]$Root, [string[]]$Items, [string]$UserSid) {
    $trusted = @('S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464', 'S-1-3-0', $UserSid)
    # Write data, append, write EA/attributes, delete child, delete, write DAC, take ownership, generic all/write.
    $mask = 0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000 -bor 0x40000000
    $paths = @($Root)
    foreach ($i in $Items) {
        $p = Join-Path $Root $i
        if (-not (Test-Path -LiteralPath $p)) { continue }
        $paths += $p
        if ((Get-Item -LiteralPath $p -Force).PSIsContainer) {
            $paths += Get-ChildItem -LiteralPath $p -Recurse -Force -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName -notmatch '\\(bin|obj)(\\|$)' } | ForEach-Object FullName
        }
    }
    $found = New-Object System.Collections.Generic.List[string]
    foreach ($p in $paths) {
        $acl = Get-Acl -LiteralPath $p
        $owner = try { (New-Object Security.Principal.NTAccount $acl.Owner).Translate([Security.Principal.SecurityIdentifier]).Value } catch { $acl.Owner }
        if ($trusted -notcontains $owner) { $found.Add("${p}: owner $($acl.Owner)") }
        foreach ($r in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
            if ($r.AccessControlType -ne 'Allow') { continue }
            if (([int64]$r.FileSystemRights -band $mask) -eq 0) { continue }
            if ($trusted -contains $r.IdentityReference.Value) { continue }
            $name = try { $r.IdentityReference.Translate([Security.Principal.NTAccount]).Value } catch { $r.IdentityReference.Value }
            $found.Add("${p}: $name can write")
        }
    }
    return $found | Select-Object -Unique
}

function Assert-OnlyTrustedWriters([string]$Root, [string[]]$Items, [string]$UserSid) {
    $foreign = @(Get-ForeignWriters $Root $Items $UserSid)
    if ($foreign.Count -eq 0) { return }
    $foreign | Select-Object -First 10 | ForEach-Object { Write-Host "  $_" -ForegroundColor Yellow }
    if ($foreign.Count -gt 10) { Write-Host "  ...and $($foreign.Count - 10) more" -ForegroundColor Yellow }
    Write-Host "Other accounts can change files in $Root, and this script runs them as administrator." -ForegroundColor Red
    Write-Host 'Limit the folder to your account, SYSTEM and Administrators, then run this again:' -ForegroundColor Red
    Write-Host "  icacls `"$Root`" /inheritance:r /grant:r `"*${UserSid}:(OI)(CI)F`" `"*S-1-5-18:(OI)(CI)F`" `"*S-1-5-32-544:(OI)(CI)F`""
    throw 'Stopped: the repository folder can be changed by other accounts.'
}

function Act([string]$Description, [scriptblock]$Body) {
    if ($WhatIf) { Write-Host "[WhatIf] $Description"; return }
    Write-Host "-> $Description"
    & $Body
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$isAdmin  = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $UserSid) { $UserSid = $identity.User.Value }
# This script runs as administrator from the repository folder: only trusted accounts may be able to change it.
if (-not $WhatIf) { Assert-OnlyTrustedWriters $PSScriptRoot @('uninstall.ps1') $UserSid }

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
