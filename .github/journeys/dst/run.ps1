param(
    [Parameter(Mandatory = $true)][string] $App,
    [Parameter(Mandatory = $true)][string] $Output
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (-not [IO.Path]::IsPathFullyQualified($App) -or -not [IO.Path]::IsPathFullyQualified($Output)) { throw 'App and Output must be absolute paths.' }
if (-not (Test-Path -LiteralPath $App -PathType Leaf) -or [IO.Path]::GetFileName($App) -ne 'Screeny.exe') { throw 'App must be an existing Screeny.exe.' }
if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or -not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) { throw 'An interactive x64 Windows desktop is required.' }
$profile = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ScreenTimeTracker'
$outputFull = [IO.Path]::GetFullPath($Output).TrimEnd('\')
if ($outputFull -ieq $profile -or $outputFull.StartsWith($profile + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Output cannot be inside the test profile.' }
if ((Test-Path -LiteralPath $profile) -or (Get-Process Screeny -ErrorAction SilentlyContinue)) { throw 'Refusing existing ScreenTimeTracker profile or Screeny process.' }
New-Item -ItemType Directory -Path $outputFull -Force | Out-Null
$probe = $PSScriptRoot
dotnet build "$probe/Probe.csproj" -c Release -v quiet
if ($LASTEXITCODE -ne 0) { throw 'Probe build failed.' }
$zone = (Get-TimeZone).Id
$personalize = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize'
$theme = Get-ItemProperty -Path $personalize -Name AppsUseLightTheme -ErrorAction SilentlyContinue
$services = @('vmictimesync', 'w32time') | ForEach-Object { Get-Service -Name $_ -ErrorAction SilentlyContinue } | Where-Object { $_ }
$running = @($services | Where-Object Status -eq 'Running' | ForEach-Object Name)
$real = [datetime]::UtcNow
$timer = [Diagnostics.Stopwatch]::StartNew()
$owned = $false
$failures = [Collections.Generic.List[string]]::new()
try {
    Set-TimeZone -Id 'Eastern Standard Time'
    if ((Get-TimeZone).Id -ne 'Eastern Standard Time') { throw 'Timezone change failed.' }
    New-ItemProperty -Path $personalize -Name AppsUseLightTheme -Value 1 -PropertyType DWord -Force | Out-Null
    foreach ($service in $running) { Stop-Service -Name $service -Force }
    foreach ($pair in @(@('spring','2026-03-08'), @('fall','2026-11-01'))) {
        $scenario, $day = $pair
        try {
            if ((Test-Path -LiteralPath $profile) -or (Get-Process Screeny -ErrorAction SilentlyContinue)) { throw 'Profile or Screeny process appeared before scenario.' }
            Set-Date -Date ([datetime]::ParseExact("$day 14:30", 'yyyy-MM-dd HH:mm', [Globalization.CultureInfo]::InvariantCulture)) | Out-Null
            if ((Get-Date -Format yyyy-MM-dd) -ne $day) { throw 'Clock change failed.' }
            New-Item -ItemType Directory -Path $profile -ErrorAction Stop | Out-Null
            $owned = $true
            $db = Join-Path $profile 'screentime.db'
            python -I -B "$probe/fixture.py" $scenario $db
            if ($LASTEXITCODE -ne 0) { throw "Fixture failed: $scenario" }
            dotnet "$probe/bin/Release/net10.0-windows/Probe.dll" $App $outputFull $scenario
            if ($LASTEXITCODE -ne 0) { throw "Native observer failed: $scenario" }
        } catch {
            $failures.Add("$scenario`: $($_.Exception.Message)")
            Write-Host "FAIL scenario=$scenario error=$($_.Exception.Message)"
        } finally {
            if ($owned -and -not (Get-Process Screeny -ErrorAction SilentlyContinue)) {
                Remove-Item -LiteralPath $profile -Recurse -Force
                $owned = $false
            }
        }
    }
} finally {
    if ($owned -and -not (Get-Process Screeny -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $profile -Recurse -Force -ErrorAction Continue }
    Set-Date -Date ($real.Add($timer.Elapsed).ToLocalTime()) -ErrorAction Continue | Out-Null
    Set-TimeZone -Id $zone -ErrorAction Continue
    if ($null -eq $theme) { Remove-ItemProperty -Path $personalize -Name AppsUseLightTheme -ErrorAction SilentlyContinue }
    else { Set-ItemProperty -Path $personalize -Name AppsUseLightTheme -Value $theme.AppsUseLightTheme -ErrorAction Continue }
    foreach ($service in $running) { Start-Service -Name $service -ErrorAction Continue }
}
if ($failures.Count) { throw ($failures -join '; ') }
