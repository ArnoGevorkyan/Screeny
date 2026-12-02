param(
    [Parameter(Mandatory)][string] $App,
    [Parameter(Mandatory)][string] $Output,
    [ValidateSet('session-end', 'session-end-timeout')][string] $Mode
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$profileDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ScreenTimeTracker'
if ((Test-Path -LiteralPath $profileDir) -or (Get-Process Screeny -ErrorAction SilentlyContinue)) {
    throw 'Save, Reset and tray Exit: expected no existing Screeny profile or process, found one'
}
dotnet build "$PSScriptRoot/Probe.csproj" -c Release -v quiet
if ($LASTEXITCODE -ne 0) { throw "Save, Reset and tray Exit: expected probe build success, found exit $LASTEXITCODE" }
$fixture = Join-Path $PSScriptRoot 'fixture.py'
$db = Join-Path $profileDir 'screentime.db'
New-Item -ItemType Directory -Path $profileDir | Out-Null
try {
    python -I -B $fixture seed $db
    if ($LASTEXITCODE -ne 0) { throw "Save, Reset and tray Exit: expected synthetic ledger creation, found exit $LASTEXITCODE" }
    New-Item -ItemType Directory -Path $Output -Force | Out-Null
    $probeArgs = @($App, $fixture, $db)
    if ($Mode) { $probeArgs += "--$Mode" }
    & "$PSScriptRoot/bin/Release/net10.0-windows/Probe.exe" @probeArgs 2>&1 | Tee-Object -FilePath "$Output/locking.txt"
    if ($LASTEXITCODE -ne 0) { throw "Save, Reset and tray Exit: expected native journey success, found probe exit $LASTEXITCODE" }
} finally {
    if (-not (Get-Process Screeny -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $profileDir -Recurse -Force }
}
