<#
.SYNOPSIS
  Publishes the Service and the Tray as single-file win-x64 Release builds into <repo>\publish\{Service,Tray}.
.PARAMETER SelfContained
  Bundle the .NET runtime (much larger). Default is framework-dependent (needs the .NET 10 runtimes installed).
#>
[CmdletBinding()]
param([switch]$SelfContained)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = (Get-Command dotnet -ErrorAction Stop).Source }
$out = Join-Path $repo 'publish'
$sc = if ($SelfContained) { 'true' } else { 'false' }

# Native DLLs (WebView2Loader, e_sqlite3...) stay next to the exe. Bundled, they are unpacked to %TEMP%\.net at start,
# and a temp cleanup while the app runs deletes the ones not loaded yet: the dashboard then cannot open.
foreach ($name in 'Service', 'Tray') {
    $proj = Join-Path $repo "src\BatteryMonitor.$name\BatteryMonitor.$name.csproj"
    $dest = Join-Path $out $name
    if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
    Write-Host "Publishing $name -> $dest (self-contained: $sc)"
    & $dotnet publish $proj -c Release -r win-x64 --self-contained $sc `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false -p:DebugType=none `
        -o $dest --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $name (exit $LASTEXITCODE)" }
}

# The dashboard content must sit next to the tray exe (DashboardForm uses AppContext.BaseDirectory\wwwroot).
$www = Join-Path $out 'Tray\wwwroot'
if (-not (Test-Path (Join-Path $www 'index.html'))) {
    Copy-Item (Join-Path $repo 'src\BatteryMonitor.Tray\wwwroot') $www -Recurse -Force
}
if (-not (Test-Path (Join-Path $www 'fonts'))) { throw 'wwwroot\fonts is missing from the tray publish.' }

foreach ($name in 'Service', 'Tray') {
    $exe = Get-ChildItem (Join-Path $out $name) -Filter 'BatteryMonitor.*.exe' | Select-Object -First 1
    $size = (Get-ChildItem (Join-Path $out $name) -Recurse -File | Measure-Object Length -Sum).Sum
    '{0}: {1} ({2:N1} MB exe, {3:N1} MB folder)' -f $name, $exe.Name, ($exe.Length / 1MB), ($size / 1MB)
}
