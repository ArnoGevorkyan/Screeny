param(
    [Parameter(Mandatory)][string] $App,
    [Parameter(Mandatory)][string] $Output
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$env:PYTHONIOENCODING = 'utf-8'
if (-not $IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    -not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) {
    throw 'Dashboard reports need a disposable GitHub-hosted interactive Windows desktop.'
}
$profileDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ScreenTimeTracker'
if ((Test-Path -LiteralPath $profileDir) -or (Get-Process Screeny -ErrorAction SilentlyContinue)) {
    throw 'Dashboard reports: expected a clean Screeny profile and no running Screeny instance, found an existing profile or process'
}

$probe = Join-Path $PSScriptRoot 'Probe.csproj'
$fixture = Join-Path $PSScriptRoot 'fixture.py'
$db = Join-Path $profileDir 'screentime.db'
dotnet build $probe -c Release -v quiet
if ($LASTEXITCODE -ne 0) { throw "Dashboard reports: expected probe build success, found exit $LASTEXITCODE" }

$running = @('vmictimesync', 'w32time') | ForEach-Object { Get-Service -Name $_ -ErrorAction SilentlyContinue } |
    Where-Object Status -eq 'Running'
$real = [datetime]::UtcNow
$timer = [Diagnostics.Stopwatch]::StartNew()
$failures = [Collections.Generic.List[string]]::new()
try {
    foreach ($service in $running) { Stop-Service -Name $service.Name -Force }
    foreach ($day in @('2026-12-06', '2026-12-07', '2024-03-06')) {
        if ((Test-Path -LiteralPath $profileDir) -or (Get-Process Screeny -ErrorAction SilentlyContinue)) {
            throw 'Dashboard reports: expected a clean Screeny profile and no running Screeny instance before the case'
        }
        try {
            Set-Date -Date ([datetime]::ParseExact("$day 14:30", 'yyyy-MM-dd HH:mm', [Globalization.CultureInfo]::InvariantCulture)) | Out-Null
            if ((Get-Date -Format yyyy-MM-dd) -ne $day) { throw "Clock did not reach $day" }
            python -I -B $fixture seed $db
            if ($LASTEXITCODE -ne 0) { throw "Synthetic ledger creation exited with $LASTEXITCODE" }
            $caseOutput = Join-Path $Output $day
            New-Item -ItemType Directory -Path $caseOutput -Force | Out-Null
            dotnet "$PSScriptRoot/bin/Release/net10.0-windows/Probe.dll" $App $fixture $db $caseOutput 2>&1 |
                Tee-Object -FilePath "$caseOutput/reports.txt"
            if ($LASTEXITCODE -ne 0) { throw "Probe exited with $LASTEXITCODE. See reports.txt for the failed check." }
            if ((Get-Date -Format yyyy-MM-dd) -ne $day) { throw "Clock left $day" }
        } catch {
            $failures.Add("$day`: $($_.Exception.Message)")
        } finally {
            if ((Test-Path -LiteralPath $profileDir) -and -not (Get-Process Screeny -ErrorAction SilentlyContinue)) {
                Remove-Item -LiteralPath $profileDir -Recurse -Force
            }
        }
    }
} finally {
    try {
        Set-Date -Date ($real.Add($timer.Elapsed).ToLocalTime()) | Out-Null
    } finally {
        foreach ($service in $running) { Start-Service -Name $service.Name }
    }
}
if ($failures.Count) { throw ('Dashboard reports: ' + ($failures -join '; ')) }
