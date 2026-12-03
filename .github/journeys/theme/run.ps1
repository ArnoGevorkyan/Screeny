param(
    [Parameter(Mandatory)][string] $App,
    [Parameter(Mandatory)][string] $Output
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
if (-not $IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or
    -not [Environment]::UserInteractive -or $session -eq 0 -or
    -not (Get-Process explorer -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)) {
    throw 'Theme journey needs a disposable GitHub-hosted interactive x64 Windows desktop.'
}
if (-not [IO.Path]::IsPathFullyQualified($App) -or -not (Test-Path -LiteralPath $App -PathType Leaf) -or
    [IO.Path]::GetFileName($App) -ne 'Screeny.exe') {
    throw 'App must be the absolute path to the built Screeny.exe.'
}
$outputPath = [IO.Path]::GetFullPath($Output)
$temp = [IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd('\') + '\'
if (-not $outputPath.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Theme observations must stay under RUNNER_TEMP.'
}
$profile = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ScreenTimeTracker'
if ((Test-Path -LiteralPath $profile) -or (Get-Process Screeny -ErrorAction SilentlyContinue)) {
    throw 'Theme journey refuses an existing ScreenTimeTracker profile or Screeny process.'
}

dotnet build "$PSScriptRoot/Probe.csproj" -c Release -v quiet
if ($LASTEXITCODE -ne 0) { throw "Theme probe build failed with exit $LASTEXITCODE." }
New-Item -ItemType Directory -Path $outputPath -Force | Out-Null
New-Item -ItemType Directory -Path $profile | Out-Null
try {
    python -I -B "$PSScriptRoot/fixture.py" (Join-Path $profile 'screentime.db')
    if ($LASTEXITCODE -ne 0) { throw "Theme fixture creation failed with exit $LASTEXITCODE." }
    dotnet "$PSScriptRoot/bin/Release/net10.0-windows/Probe.dll" $App $outputPath 2>&1 |
        Tee-Object -FilePath "$outputPath/theme.txt"
    if ($LASTEXITCODE -ne 0) { throw "Theme journey failed with exit $LASTEXITCODE." }
} catch {
    $log = Join-Path $profile 'app_log.txt'
    if (Test-Path -LiteralPath $log) {
        Get-Content -LiteralPath $log -Tail 20 |
            ForEach-Object {
                if ($_ -match '(App initialization failed|Application launch failed|Unhandled UI exception|Loading the main window failed): [\w.]+ \(0x[0-9A-F]+\)(; caused by [\w.]+ \(0x[0-9A-F]+\))?') {
                    Write-Host $Matches[0]
                }
            }
    }
    throw
} finally {
    if (Get-Process Screeny -ErrorAction SilentlyContinue) {
        Write-Warning 'Screeny is still running; leaving the owned synthetic profile in place.'
    } else {
        Remove-Item -LiteralPath $profile -Recurse -Force
    }
}
