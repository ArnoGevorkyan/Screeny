param(
    [Parameter(Mandatory)][string] $App,
    [Parameter(Mandatory)][string] $Output
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$env:PYTHONIOENCODING = 'utf-8'
$profileDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ScreenTimeTracker'
if ((Test-Path -LiteralPath $profileDir) -or (Get-Process Screeny -ErrorAction SilentlyContinue)) {
    throw 'Dashboard reports: expected a clean Screeny profile and no running Screeny instance, found an existing profile or process'
}

$probe = Join-Path $PSScriptRoot 'Probe.csproj'
$fixture = Join-Path $PSScriptRoot 'fixture.py'
$db = Join-Path $profileDir 'screentime.db'
dotnet build $probe -c Release -v quiet
if ($LASTEXITCODE -ne 0) { throw "Dashboard reports: expected probe build success, found exit $LASTEXITCODE" }

$zone = (Get-TimeZone).Id
$shiftZone = (Get-Date).TimeOfDay.TotalHours -ge 23.75
$started = $false
try {
    if ($shiftZone) { Set-TimeZone -Id 'Tokyo Standard Time' }
    $day = (Get-Date).Date
    $started = $true
    python -I -B $fixture seed $db
    if ($LASTEXITCODE -ne 0) { throw "Dashboard reports: expected synthetic ledger creation, found exit $LASTEXITCODE" }
    New-Item -ItemType Directory -Path $Output -Force | Out-Null
    dotnet "$PSScriptRoot/bin/Release/net10.0-windows/Probe.dll" $App $fixture $db 2>&1 | Tee-Object -FilePath "$Output/reports.txt"
    if ($LASTEXITCODE -ne 0) { throw "Dashboard reports: expected presets, the long visit, and first-day Cancel/Done to match SQLite, found probe exit $LASTEXITCODE" }
    if ((Get-Date).Date -ne $day) { throw "Dashboard reports: expected local date $day, found $((Get-Date).Date)" }
} finally {
    if ($started -and (Test-Path -LiteralPath $profileDir) -and -not (Get-Process Screeny -ErrorAction SilentlyContinue)) {
        Remove-Item -LiteralPath $profileDir -Recurse -Force
    }
    if ($shiftZone) { Set-TimeZone -Id $zone }
}
