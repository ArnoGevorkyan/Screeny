param(
    [Parameter(Mandatory = $true)][string]$App,
    [Parameter(Mandatory = $true)][string]$Scenario,
    [Parameter(Mandatory = $true)][string]$Output
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw "Refusing to run outside a disposable GitHub-hosted Windows runner."
}
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
if (-not [Environment]::UserInteractive -or $session -eq 0 -or
    -not (Get-Process explorer -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)) {
    throw "Expected an interactive Explorer desktop, found session $session."
}
if (Get-Process Screeny -ErrorAction SilentlyContinue) {
    throw "Screeny is already running."
}

$dataDir = Join-Path $env:LOCALAPPDATA 'ScreenTimeTracker'
if (Test-Path $dataDir) {
    throw "Expected clean ScreenTimeTracker profile, found existing $dataDir."
}

New-Item -ItemType Directory -Force -Path $Output | Out-Null
$db = Join-Path $dataDir 'screentime.db'
$fixture = Join-Path $PSScriptRoot 'fixture.py'
$probeProj = Join-Path $PSScriptRoot 'Probe.csproj'
$probeOut = Join-Path $env:RUNNER_TEMP "scre200-probe-$Scenario"
$origTz = (tzutil /g).Trim()

try {
    if ($Scenario -eq 'cache-invalidation') {
        tzutil /s "UTC"
        Write-Host "SETUP initial_tz=UTC original_tz=$origTz"
    }

    python -I -B $fixture "seed-$Scenario" $db
    dotnet build $probeProj -c Release -o $probeOut --nologo
    if ($Scenario -eq 'rangelist-tray' -or $Scenario -eq 'cache-invalidation' -or $Scenario -eq 'tray-restore-race') {
        dotnet build $probeProj -c Release -o (Join-Path $probeOut 'fixA') -p:AssemblyName=DogfoodFixtureA -p:Product="Dogfood Fixture A" --nologo
        dotnet build $probeProj -c Release -o (Join-Path $probeOut 'fixB') -p:AssemblyName=DogfoodFixtureB -p:Product="Dogfood Fixture B" --nologo
    }
    if ($Scenario -eq 'ui-a11y-edges') {
        dotnet build $probeProj -c Release -o (Join-Path $probeOut 'fixLong') -p:AssemblyName=DogfoodFixtureLong -p:Product="Dogfood Fixture Long" --nologo
    }
    $probeExe = Join-Path $probeOut 'Probe.exe'
    $logFile = Join-Path $Output 'observer.log'

    $ErrorActionPreference = 'Continue'
    & $probeExe $Scenario $App $fixture $db $Output 2>&1 | Tee-Object -FilePath $logFile
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'

    $appLog = Join-Path $dataDir 'app_log.txt'
    if (Test-Path $appLog) {
        Copy-Item $appLog (Join-Path $Output 'app_log.txt') -Force
        Write-Host "--- Screeny app_log.txt tail ---"
        Get-Content $appLog -Tail 40
    }
    Write-Host "PROBE_EXIT=$code"
    exit $code
}
finally {
    Get-Process Screeny, DogfoodFixtureA, DogfoodFixtureB, DogfoodFixtureLong -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    if ($Scenario -eq 'cache-invalidation' -and $origTz) {
        try { tzutil /s $origTz } catch { Write-Host "WARN failed to restore tz $origTz" }
    }
    if (Test-Path $dataDir) {
        Remove-Item $dataDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
