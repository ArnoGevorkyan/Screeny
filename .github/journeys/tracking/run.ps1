param(
    [Parameter(Mandatory = $true)][string]$App,
    [Parameter(Mandatory = $true)][string]$Output
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$stage = 'arguments'
$createdProfile = $false
$transcript = $false
$work = $null
$originalZone = $null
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
    if (Test-Path -LiteralPath $profile) { throw "expected absent profile before launch; found $profile" }
    New-Item -ItemType Directory -Path $profile -ErrorAction Stop | Out-Null
    $createdProfile = $true
    $stage = 'native'
    if ((Get-Date).TimeOfDay.TotalMinutes -gt 1430) {
        $originalZone = (Get-TimeZone).Id
        Set-TimeZone -Id $(if ($originalZone -eq 'Tokyo Standard Time') { 'UTC' } else { 'Tokyo Standard Time' })
    }
    & (Join-Path $out 'Probe.exe') $App (Join-Path $out 'TrackerSmokeA.exe') (Join-Path $out 'TrackerSmokeB.exe') $python $fixture (Join-Path $profile 'screentime.db')
    if ($LASTEXITCODE -ne 0) { throw "expected probe exit 0; found $LASTEXITCODE" }
} catch {
    Write-Host "STOP stage=$stage expected=success found=$($_.Exception.Message)"
    $failed = $true
} finally {
    if ($originalZone) {
        try { Set-TimeZone -Id $originalZone }
        catch { Write-Host "STOP stage=cleanup expected=timezone-restored found=$($_.Exception.Message)"; $failed = $true }
    }
    if ($createdProfile) {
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
