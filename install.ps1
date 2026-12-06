<#
.SYNOPSIS
  Installs (or upgrades) Battery Monitor: Windows service + tray app with autostart at sign-in.
.DESCRIPTION
  Builds (unless -NoBuild), copies the published files to C:\Program Files\BatteryMonitor, creates
  C:\ProgramData\BatteryMonitor, registers the "BatteryMonitor" service (LocalSystem, delayed auto-start,
  restart on failure), starts it, checks the pipe, and adds the tray to the signing-in user's Run key.
  Asks for administrator rights once. -WhatIf prints every action and changes nothing.
.PARAMETER NoBuild       Use the existing publish\ folder instead of running build\publish.ps1.
.PARAMETER ImportDevData Copy .devdata\data.db and rules.json into the data folder when there is no data.db yet.
.PARAMETER WhatIf        Only print what would be done.
.PARAMETER UserSid       Internal: SID of the user who started the install (passed on by the self-elevation).
.PARAMETER Elevated      Internal: set on the elevated re-launch.
.PARAMETER PublishHash   Internal: hash of publish\ taken before the UAC prompt; the elevated run refuses files that differ.
#>
[CmdletBinding()]
param(
    [switch]$NoBuild,
    [switch]$ImportDevData,
    [switch]$WhatIf,
    [string]$UserSid,
    [switch]$Elevated,
    [string]$PublishHash
)

$ErrorActionPreference = 'Stop'
$repo        = $PSScriptRoot
$ServiceName = 'BatteryMonitor'
$PipeName    = 'BatteryMonitor.v1'
$InstallDir  = Join-Path $env:ProgramFiles 'BatteryMonitor'
$DataDir     = Join-Path $env:ProgramData 'BatteryMonitor'
$ServiceExe  = Join-Path $InstallDir 'Service\BatteryMonitor.Service.exe'
$TrayExe     = Join-Path $InstallDir 'Tray\BatteryMonitor.Tray.exe'
$RunKeyPath  = 'Software\Microsoft\Windows\CurrentVersion\Run'

# One SHA-256 over every file of publish\Service and publish\Tray (relative path + file hash, sorted).
function Get-TreeHash([string]$Root) {
    $lines = foreach ($part in 'Service', 'Tray') {
        $dir = Join-Path $Root $part
        Get-ChildItem $dir -Recurse -File | Sort-Object FullName | ForEach-Object {
            $_.FullName.Substring($Root.Length).TrimStart('\') + ':' + (Get-FileHash $_.FullName -Algorithm SHA256).Hash
        }
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($lines -join "`n"))
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') } finally { $sha.Dispose() }
}

function Act([string]$Description, [scriptblock]$Body) {
    if ($WhatIf) { Write-Host "[WhatIf] $Description"; return }
    Write-Host "-> $Description"
    & $Body
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$isAdmin  = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $UserSid) { $UserSid = $identity.User.Value }

# 1. Build as the normal user, before elevating (keeps bin/obj files owned by the user).
if (-not $NoBuild) {
    Act 'Build: run build\publish.ps1' { & (Join-Path $repo 'build\publish.ps1') }
}
foreach ($exe in 'publish\Service\BatteryMonitor.Service.exe', 'publish\Tray\BatteryMonitor.Tray.exe') {
    if (-not (Test-Path (Join-Path $repo $exe))) {
        if ($WhatIf) { Write-Warning "$exe does not exist yet (it would be created by the build)." }
        else { throw "$exe is missing. Run build\publish.ps1 first or omit -NoBuild." }
    }
}

# 2. Elevate once.
if (-not $isAdmin -and -not $WhatIf) {
    Write-Host 'Administrator rights are needed. Asking once...'
    # The build output is checked again after the elevated run has copied it, so a file swapped while the UAC prompt
    # is open is refused instead of being installed to run as LocalSystem.
    $hash = Get-TreeHash (Join-Path $repo 'publish')
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-NoBuild',
                 '-UserSid', $UserSid, '-Elevated', '-PublishHash', $hash)
    if ($ImportDevData) { $argList += '-ImportDevData' }
    try {
        # Wait, and pass on the elevated run's result: a failed install must not look like a success here.
        $p = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList $argList -Verb RunAs -Wait -PassThru
        if ($p.ExitCode -ne 0) { Write-Host "The elevated install failed (exit $($p.ExitCode))." -ForegroundColor Red; exit $p.ExitCode }
    } catch {
        Write-Error 'Elevation was cancelled or failed; nothing was installed.'
        exit 1
    }
    return
}
if (-not $isAdmin) { Write-Host '[WhatIf] Would ask for administrator rights once (UAC) and continue elevated.' }

$summary = [System.Collections.Generic.List[string]]::new()
try {
    $existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($existing) { $summary.Add('Existing installation found: upgrading.') }

    # 3. Copy the new files to a staging folder under Program Files (administrators only) and check them, before
    #    anything running is touched: a failure here leaves the installed version working.
    $staging = Join-Path $InstallDir '.staging'
    Act "Copy publish\ to $staging and check it" {
        if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $staging | Out-Null
        foreach ($part in 'Service', 'Tray') { Copy-Item (Join-Path $repo "publish\$part") (Join-Path $staging $part) -Recurse -Force }
        if ($PublishHash -and (Get-TreeHash $staging) -ne $PublishHash) {
            Remove-Item $staging -Recurse -Force
            throw 'The files in publish\ changed after the install started. Nothing was installed; run it again.'
        }
    }

    # 4. Stop the tray and the service so files can be replaced.
    Act 'Stop the tray app if it is running, and wait until it has exited' {
        $tray = Get-Process -Name 'BatteryMonitor.Tray' -ErrorAction SilentlyContinue
        if ($tray) { $tray | Stop-Process -Force; $tray | Wait-Process -Timeout 15 -ErrorAction SilentlyContinue }
    }
    if ($WhatIf -and -not $existing) { Write-Host '[WhatIf] (service not installed yet: nothing to stop)' }
    if ($existing) {
        Act "Stop the $ServiceName service (it undoes anything battery saver suspended)" {
            if ($existing.Status -ne 'Stopped') {
                Stop-Service -Name $ServiceName -Force
                (Get-Service $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
            }
        }
    }

    # 5. Program files: swap each folder in; on a failure the old folder is put back.
    foreach ($part in 'Service', 'Tray') {
        $src = Join-Path $staging $part
        $dst = Join-Path $InstallDir $part
        $old = "$dst.old"
        Act "Replace $dst with the checked files" {
            if (Test-Path $old) { Remove-Item $old -Recurse -Force }
            if (Test-Path $dst) { Rename-Item $dst $old }
            try { Move-Item $src $dst }
            catch {
                if ((Test-Path $old) -and -not (Test-Path $dst)) { Rename-Item $old $dst }
                throw "Could not replace ${dst}: $($_.Exception.Message). The previous version was kept."
            }
            if (Test-Path $old) { Remove-Item $old -Recurse -Force -ErrorAction SilentlyContinue }
        }
    }
    Act "Remove $staging" { if (Test-Path $staging) { Remove-Item $staging -Recurse -Force } }

    # 6. Data folder. The tray opens weekly report files directly, so the installing user gets read access.
    Act "Create $DataDir (SYSTEM + Administrators full, user $UserSid read)" {
        New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
        & icacls.exe $DataDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "*${UserSid}:(OI)(CI)RX" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "icacls failed (exit $LASTEXITCODE)" }
    }
    if ($ImportDevData) {
        $devDir = Join-Path $repo '.devdata'
        if (Test-Path (Join-Path $DataDir 'data.db')) {
            Write-Host "[skip] $DataDir\data.db already exists; not importing dev data."
            $summary.Add('Dev data NOT imported (data.db already exists).')
        } else {
            Act "Import dev data from $devDir (data.db, rules.json)" {
                foreach ($f in 'data.db', 'data.db-wal', 'data.db-shm', 'rules.json') {
                    $p = Join-Path $devDir $f
                    if (Test-Path $p) { Copy-Item $p $DataDir -Force }
                }
            }
            $summary.Add('Dev data imported.')
        }
    }

    # 7. Event log source (the service also tries to create it itself).
    Act 'Register the Event Log source "BatteryMonitor" (Application log)' {
        if (-not [System.Diagnostics.EventLog]::SourceExists('BatteryMonitor')) {
            [System.Diagnostics.EventLog]::CreateEventSource('BatteryMonitor', 'Application')
        }
    }

    # 8. Service.
    if ($existing) {
        Act "Update the $ServiceName service registration" {
            & sc.exe config $ServiceName binPath= "`"$ServiceExe`"" | Out-Null
        }
    } else {
        Act "Create the $ServiceName service (LocalSystem)" {
            New-Service -Name $ServiceName -BinaryPathName "`"$ServiceExe`"" -DisplayName 'Battery Monitor' `
                -Description 'Samples battery use and per-app energy, and applies Battery Monitor rules.' `
                -StartupType Automatic | Out-Null
        }
    }
    Act 'Set start type to delayed-auto' { & sc.exe config $ServiceName start= delayed-auto | Out-Null }
    Act 'Set recovery: restart after 1 minute, three times' {
        & sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
    }
    Act 'Start the service and wait until it is Running (up to 30 s)' {
        Start-Service -Name $ServiceName
        (Get-Service $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
    }
    Act "Check that the pipe $PipeName answers a status request (up to 30 s)" {
        $ok = $false
        $deadline = (Get-Date).AddSeconds(30)
        while (-not $ok -and (Get-Date) -lt $deadline) {
            try {
                $c = New-Object System.IO.Pipes.NamedPipeClientStream('.', $PipeName, [System.IO.Pipes.PipeDirection]::InOut)
                $c.Connect(2000)
                $w = New-Object System.IO.StreamWriter($c); $w.NewLine = "`n"; $w.AutoFlush = $true
                $r = New-Object System.IO.StreamReader($c)
                $w.WriteLine('{"op":"status"}')
                $reply = $r.ReadLine()
                $c.Dispose()
                if ($reply -and $reply -match '"percent"') { $ok = $true }
            } catch { Start-Sleep -Milliseconds 700 }
        }
        if (-not $ok) { throw 'The service is running but the pipe did not answer within 30 s. See Event Viewer > Application > BatteryMonitor.' }
        Write-Host '   pipe answered.'
    }

    # 9. Tray autostart for the installing user (their hive, even though this process may be elevated as another account).
    $runKey = "Registry::HKEY_USERS\$UserSid\$RunKeyPath"
    Act "Autostart the tray at sign-in: $runKey\BatteryMonitor" {
        if (-not (Test-Path "Registry::HKEY_USERS\$UserSid")) {
            throw "The registry hive of $UserSid is not loaded (user not signed in?)."
        }
        New-ItemProperty -Path $runKey -Name 'BatteryMonitor' -Value "`"$TrayExe`"" -PropertyType String -Force | Out-Null
    }

    # 10. Start the tray without elevation: explorer.exe launches it with the shell's (normal) token.
    Act 'Start the tray (non-elevated, via explorer.exe)' {
        Start-Process -FilePath "$env:WINDIR\explorer.exe" -ArgumentList "`"$TrayExe`""
        Start-Sleep -Seconds 4
        if (Get-Process -Name 'BatteryMonitor.Tray' -ErrorAction SilentlyContinue) { Write-Host '   tray is running.' }
        else { $summary.Add('Tray did not start yet: start it from Program Files\BatteryMonitor\Tray or sign out and in.') }
    }

    Write-Host ''
    Write-Host '=== Battery Monitor ===' -ForegroundColor Cyan
    Write-Host "Program : $InstallDir"
    Write-Host "Data    : $DataDir"
    Write-Host "Service : $ServiceName (LocalSystem, delayed auto-start, restart on failure)"
    Write-Host 'Tray    : starts at your sign-in (HKCU Run)'
    Write-Host 'Logs    : Event Viewer > Windows Logs > Application > source "BatteryMonitor"'
    $summary | ForEach-Object { Write-Host "Note    : $_" }
    if ($WhatIf) { Write-Host 'WhatIf: nothing was changed.' -ForegroundColor Yellow }
}
catch {
    Write-Host ''
    Write-Host "INSTALL FAILED: $($_.Exception.Message)" -ForegroundColor Red
    $failed = $true
}
finally {
    if ($Elevated) { Read-Host 'Press Enter to close this window' | Out-Null }
}
if ($failed) { exit 1 }
