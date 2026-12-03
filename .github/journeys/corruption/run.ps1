param(
    [Parameter(Mandatory)][string] $App,
    [Parameter(Mandatory)][string] $Output
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_REPOSITORY -ine 'ArnoGevorkyan/Screeny') {
    throw 'The corruption journey requires a disposable hosted Windows runner.'
}
$profileDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ScreenTimeTracker'
if ((Test-Path -LiteralPath $profileDir) -or (Get-Process Screeny -ErrorAction SilentlyContinue)) {
    throw 'Damaged history: expected no existing Screeny profile or process, found one.'
}
dotnet build "$PSScriptRoot/Probe.csproj" -c Release -v quiet
if ($LASTEXITCODE -ne 0) { throw "Damaged history: probe build failed with exit $LASTEXITCODE." }
New-Item -ItemType Directory -Path $profileDir | Out-Null
try {
    $db = Join-Path $profileDir 'screentime.db'
    New-Item -ItemType Directory -Path $Output -Force | Out-Null
    python -I -B "$PSScriptRoot/fixture.py" $db | Tee-Object -FilePath "$Output/corruption.txt"
    if ($LASTEXITCODE -ne 0) { throw "Damaged history: fixture failed with exit $LASTEXITCODE." }
    $hash = (Get-FileHash -LiteralPath $db).Hash
    & "$PSScriptRoot/bin/Release/net10.0-windows/Probe.exe" $App "$profileDir/app_log.txt" "$Output/corruption.png" |
        Tee-Object -FilePath "$Output/corruption.txt" -Append
    if ($LASTEXITCODE -ne 0) { throw "Damaged history: native probe failed with exit $LASTEXITCODE." }
    if (-not (Test-Path -LiteralPath $db -PathType Leaf) -or (Get-FileHash -LiteralPath $db).Hash -ne $hash) {
        throw 'Damaged history: expected the original ledger at the same path with the same bytes.'
    }
    if (Get-ChildItem -LiteralPath $profileDir -Filter 'screentime.db.corrupt.*') {
        throw 'Damaged history: expected no quarantined copies.'
    }
    'PASS original ledger unchanged after two launches, with no quarantined copy' |
        Tee-Object -FilePath "$Output/corruption.txt" -Append
} finally {
    if (-not (Get-Process Screeny -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $profileDir -Recurse -Force }
}
