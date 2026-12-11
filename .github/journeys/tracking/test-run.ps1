$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = New-Item -ItemType Directory -Path ([IO.Path]::Combine($env:RUNNER_TEMP, "tracking-exit-$([guid]::NewGuid())"))
$testProfile = [IO.Path]::Combine($root.FullName, 'profile')
$testProbe = [IO.Path]::Combine($root.FullName, 'Probe.cmd')

function Join-Path($Path, $ChildPath) {
    switch ($ChildPath) {
        'ScreenTimeTracker' { $testProfile }
        'Probe.exe' { $testProbe }
        default { Microsoft.PowerShell.Management\Join-Path $Path $ChildPath }
    }
}

function dotnet {
    New-Item -ItemType Directory -Path $args[([array]::IndexOf($args, '-o') + 1)] | Out-Null
    & cmd.exe /d /c exit 0
}
function Get-Date { if ($fakeDate) { $fakeDate } else { Microsoft.PowerShell.Utility\Get-Date } }
function Set-Date($Date) {
    $script:fakeDate = $Date
    & cmd.exe /d /c exit 0
}
function Get-TimeZone { @{ Id = 'test-original-zone' } }
function Set-TimeZone($Id) {
    if ($Id -eq 'test-original-zone') {
        Write-Host 'FIXTURE restoreZone'
        if ($failure -eq 'cleanup') { throw 'test cleanup failure' }
    }
}
function Get-Service($Name, $ErrorAction) {
    if ($Name -eq 'w32time') { @{ Status = 'Running' } }
}
function Stop-Service($Name, [switch]$Force) {}
function Start-Service($Name, $ErrorAction) { Write-Host "FIXTURE restoreService=$Name" }

try {
    $app = New-Item -ItemType File -Path (Join-Path $root.FullName 'Screeny.exe')
    Set-Content -LiteralPath $testProbe -Encoding ascii -Value @'
@echo off
set "step=%~7"
if not defined step set "step=tracking"
if "%step%"=="%SCREENY_TEST_FAILURE%" (
    >>"%SCREENY_TEST_MARKERS%" echo FIXTURE step=%step% exit=41
    exit /b 41
)
>>"%SCREENY_TEST_MARKERS%" echo FIXTURE step=%step% exit=0
exit /b 0
'@
    $regressions = @()
    foreach ($failure in @('tracking', 'zone', '-2', 'rollover-day', 'cleanup', 'none')) {
        $env:SCREENY_TEST_FAILURE = $failure
        $fakeDate = $null
        $output = Join-Path $root.FullName $failure
        $env:SCREENY_TEST_MARKERS = Join-Path $root.FullName "$failure.txt"
        $options = if ($failure -eq 'rollover-day') { @{ Rollover = 'day' } } else { @{} }
        & "$PSScriptRoot/run.ps1" -App $app.FullName -Output $output @options
        $observedExit = $LASTEXITCODE
        $lines = Get-Content -LiteralPath (Join-Path $output 'tracking.log')

        $steps = if ($options.Count) { @('rollover-day') } else { @('-2', '2', 'tracking', 'zone') }
        $expectedProbes = foreach ($step in $steps) {
            "FIXTURE step=$step exit=$(if ($step -eq $failure) { 41 } else { 0 })"
        }
        $expectedStop = switch ($failure) {
            'none' { '' }
            'cleanup' { 'STOP stage=cleanup expected=timezone-restored found=test cleanup failure' }
            default { "STOP stage=$failure expected=probe-exit-0 found=41" }
        }
        $expectedExit = if ($failure -eq 'none') { 0 } else { 1 }
        $probes = if (Test-Path -LiteralPath $env:SCREENY_TEST_MARKERS) {
            (Get-Content -LiteralPath $env:SCREENY_TEST_MARKERS) -join ';'
        }
        $stops = @($lines -like 'STOP stage=*') -join ';'
        $clean = $lines -contains 'FIXTURE restoreZone' -and $lines -contains 'FIXTURE restoreService=w32time' -and
            -not (Test-Path -LiteralPath $testProfile) -and -not (Get-ChildItem -LiteralPath $output -Directory)
        Write-Host "EXIT CHECK case=$failure observed=$observedExit expected=$expectedExit clean=$clean probes=$probes stops=$stops"
        if ($observedExit -ne $expectedExit -or -not $clean -or
            $probes -ne ($expectedProbes -join ';') -or $stops -ne $expectedStop) {
            $regressions += $failure
        }
    }
    if ($regressions) {
        Write-Host "REGRESSION cases=$($regressions -join ',')"
        throw 'Tracking runner exit or cleanup did not match expectations.'
    }
} finally {
    Remove-Item Env:SCREENY_TEST_FAILURE, Env:SCREENY_TEST_MARKERS -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $root.FullName -Recurse -Force
}
