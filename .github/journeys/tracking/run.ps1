param(
    [string]$App,
    [string]$Output,
    [ValidateSet('-2', '2')][string]$AdjustMinutes,
    [ValidateSet('day', 'range', 'unrelated')][string]$Rollover
)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_REPOSITORY -ine 'ArnoGevorkyan/Screeny') {
    throw 'Tracking journeys can change the clock and require a disposable hosted Windows runner.'
}
if ($AdjustMinutes) {
    $target = (Get-Date).AddMinutes([int]$AdjustMinutes)
    Set-Date -Date $target | Out-Null
    if ([Math]::Abs(((Get-Date) - $target).TotalSeconds) -gt 2) { throw 'Clock step did not take effect.' }
    exit 0
}

$PSNativeCommandUseErrorActionPreference = $false
$stage = 'arguments'
$createdProfile = $false
$failed = $false
$transcript = $false
$work = $null
$originalZone = $null
$stoppedClockServices = [Collections.Generic.List[string]]::new()
$profile = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ScreenTimeTracker'

try {
    if (-not [IO.Path]::IsPathFullyQualified($App) -or -not [IO.Path]::IsPathFullyQualified($Output)) {
        throw 'expected absolute App and Output paths; found a relative path'
    }
    $App = [IO.Path]::GetFullPath($App)
    $Output = [IO.Path]::GetFullPath($Output)
    if ([IO.Path]::GetFileName($App) -ine 'Screeny.exe' -or -not (Test-Path -LiteralPath $App -PathType Leaf)) {
        throw "expected an existing Screeny.exe; found $App"
    }
    $profilePrefix = $profile.TrimEnd('\') + '\'
    if ($Output.Equals($profile, [StringComparison]::OrdinalIgnoreCase) -or $Output.StartsWith($profilePrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "expected Output outside the test profile; found $Output"
    }
    New-Item -ItemType Directory -Path $Output -Force | Out-Null
    Start-Transcript -Path (Join-Path $Output 'tracking.log') -Force | Out-Null
    $transcript = $true
    $stage = 'preflight'
    if (Test-Path -LiteralPath $profile) { throw "expected absent profile; found $profile" }
    if (Get-Process Screeny, TrackerSmokeA, TrackerSmokeB -ErrorAction SilentlyContinue) {
        throw 'expected no existing Screeny or tracker fixture processes; found a matching process'
    }
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    if (-not [Environment]::UserInteractive -or $session -eq 0 -or
        -not (Get-Process explorer -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)) {
        throw "expected interactive Explorer desktop; found session=$session interactive=$([Environment]::UserInteractive)"
    }
    $python = (Get-Command python -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $fixture = Join-Path $PSScriptRoot 'fixture.py'
    $work = Join-Path $Output ("tracking-work-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work | Out-Null
    $stage = 'oracleControl'
    & $python -I -B $fixture control $work
    if ($LASTEXITCODE -ne 0) { throw "expected oracle control exit 0; found $LASTEXITCODE" }
    $stage = 'observerCompile'
    $out = Join-Path $work 'probe'
    $intermediate = (Join-Path $work 'obj') + [IO.Path]::DirectorySeparatorChar
    dotnet build (Join-Path $PSScriptRoot 'Probe.csproj') -c Release -o $out "-p:BaseIntermediateOutputPath=$intermediate" -v minimal
    if ($LASTEXITCODE -ne 0) { throw "expected probe build exit 0; found $LASTEXITCODE" }
    foreach ($name in @('TrackerSmokeA', 'TrackerSmokeB')) {
        Copy-Item -LiteralPath (Join-Path $out 'Probe.exe') -Destination (Join-Path $out "$name.exe") -Force
    }
    $probe = Join-Path $out 'Probe.exe'
    $probeArgs = @($App, (Join-Path $out 'TrackerSmokeA.exe'), (Join-Path $out 'TrackerSmokeB.exe'),
                  $python, $fixture, (Join-Path $profile 'screentime.db'))
    $pwsh = (Get-Process -Id $PID).Path
    $stage = 'clockSetup'
    $originalZone = (Get-TimeZone).Id
    Set-TimeZone -Id $(if ($Rollover) { 'UTC' } else { 'India Standard Time' })
    $minute = (Get-Date).TimeOfDay.TotalMinutes
    if ($minute -lt 5 -or $minute -gt 1425) { Set-TimeZone -Id 'UTC' }
    foreach ($name in @('vmictimesync', 'w32time')) {
        if ((Get-Service -Name $name -ErrorAction SilentlyContinue).Status -eq 'Running') {
            Stop-Service -Name $name -Force
            $stoppedClockServices.Add($name)
        }
    }
    $steps = if ($Rollover) { @("rollover-$Rollover") } else { @('-2', '2', 'tracking', 'zone') }
    foreach ($step in $steps) {
        $stage = $step
        if ((Test-Path -LiteralPath $profile) -or
            (Get-Process Screeny, TrackerSmokeA, TrackerSmokeB -ErrorAction SilentlyContinue)) {
            throw 'expected a clean test profile and no fixture or Screeny process'
        }
        New-Item -ItemType Directory -Path $profile -ErrorAction Stop | Out-Null
        $createdProfile = $true
        if ($step -eq 'tracking') {
            & $probe @probeArgs
            $probeExit = $LASTEXITCODE
        } elseif ($step -eq 'zone') {
            & $probe @probeArgs zone
            $probeExit = $LASTEXITCODE
        } else {
            $utc = [datetime]::UtcNow
            $elapsed = [Diagnostics.Stopwatch]::StartNew()
            try {
                if ($Rollover) {
                    $fake = [datetime]::new(2024, 2, 29, 23, 57, 32)
                    Set-Date -Date $fake | Out-Null
                    if ([Math]::Abs(((Get-Date) - $fake).TotalSeconds) -gt 2) { throw 'Leap-day clock setup missed.' }
                    & $probe @probeArgs $step | Tee-Object -FilePath (Join-Path $Output 'rollover.txt')
                } else {
                    & $probe @probeArgs $step $pwsh $PSCommandPath
                }
                $probeExit = $LASTEXITCODE
            } finally {
                $restore = $utc.Add($elapsed.Elapsed)
                Set-Date -Date $restore.ToLocalTime() | Out-Null
                $drift = [Math]::Abs(([datetime]::UtcNow - $restore).TotalSeconds)
                if ($drift -gt 3) { throw "Clock restore missed by $drift seconds." }
                Write-Host "RESTORE stepMinutes=$step driftSeconds=$drift"
            }
        }
        if ($probeExit -ne 0) {
            Write-Host "STOP stage=$stage expected=probe-exit-0 found=$probeExit"
            $failed = $true
        }
        if (Get-Process Screeny, TrackerSmokeA, TrackerSmokeB -ErrorAction SilentlyContinue) {
            throw 'expected probe to close all processes before profile cleanup'
        }
        Remove-Item -LiteralPath $profile -Recurse -Force -ErrorAction Stop
        $createdProfile = $false
    }
} catch {
    Write-Host "STOP stage=$stage expected=success found=$($_.Exception.Message)"
    $failed = $true
} finally {
    if ($originalZone) {
        try { Set-TimeZone -Id $originalZone }
        catch { Write-Host "STOP stage=cleanup expected=timezone-restored found=$($_.Exception.Message)"; $failed = $true }
    }
    foreach ($name in $stoppedClockServices) {
        try { Start-Service -Name $name -ErrorAction Stop }
        catch { Write-Host "STOP stage=cleanup expected=clock-service-restored found=$($_.Exception.Message)"; $failed = $true }
    }
    if ($createdProfile -and -not (Get-Process Screeny, TrackerSmokeA, TrackerSmokeB -ErrorAction SilentlyContinue)) {
        try { Remove-Item -LiteralPath $profile -Recurse -Force -ErrorAction Stop }
        catch { Write-Host "STOP stage=cleanup expected=profile-removed found=$($_.Exception.Message)"; $failed = $true }
    }
    if ($work -and (Test-Path -LiteralPath $work)) {
        try { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction Stop }
        catch { Write-Host "STOP stage=cleanup expected=work-removed found=$($_.Exception.Message)"; $failed = $true }
    }
    if ($transcript) { Stop-Transcript | Out-Null }
}
if ($failed) { exit 1 }
