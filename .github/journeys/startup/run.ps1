param([Parameter(Mandatory)][string] $App)

$ErrorActionPreference = 'Stop'
$profileDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ScreenTimeTracker'
if ((Test-Path -LiteralPath $profileDir) -or (Get-Process Screeny -ErrorAction SilentlyContinue)) {
    throw 'Launch feedback requires a disposable desktop with no Screeny profile or process.'
}

Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class LaunchDialog
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr window, StringBuilder name, int count);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
'@

$appPath = (Resolve-Path -LiteralPath $App).Path
$leasePath = Join-Path $profileDir 'screentime.db.owner'
$log = Join-Path $profileDir 'app_log.txt'

function Test-Launch([string] $Case, [bool] $Startup, [int] $ExitCode, [string] $Diagnostic) {
    if (Test-Path -LiteralPath $log) { Remove-Item -LiteralPath $log }
    $launch = [Diagnostics.ProcessStartInfo]::new($appPath)
    $launch.UseShellExecute = $false
    $launch.WorkingDirectory = Split-Path -Parent $appPath
    if ($Startup) { $launch.ArgumentList.Add('--startup') }
    $process = [Diagnostics.Process]::Start($launch)
    try {
        if (-not $Startup) {
            $deadline = [Diagnostics.Stopwatch]::StartNew()
            $handle = [IntPtr]::Zero
            while ($deadline.Elapsed.TotalSeconds -lt 15 -and -not $process.HasExited) {
                $process.Refresh()
                $handle = $process.MainWindowHandle
                if ($handle -ne [IntPtr]::Zero) { break }
                Start-Sleep -Milliseconds 100
            }
            if ($handle -eq [IntPtr]::Zero) { throw "${Case}: expected a dialog, found none." }
            $class = [Text.StringBuilder]::new(64)
            [void][LaunchDialog]::GetClassName($handle, $class, $class.Capacity)
            if ($class.ToString() -ne '#32770' -or $process.MainWindowTitle -cne 'Screeny') {
                throw "${Case}: expected the Screeny native launch dialog."
            }
            if (-not [LaunchDialog]::PostMessage($handle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)) {
                throw "${Case}: could not request that the launch dialog close."
            }
        }
        if (-not $process.WaitForExit(10000)) {
            throw "${Case}: expected exit $ExitCode, but the process remained open."
        }
        if ($process.ExitCode -ne $ExitCode) {
            throw "${Case}: expected exit $ExitCode, found $($process.ExitCode)."
        }
        if ($Diagnostic) {
            $entries = @(if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log })
            if ($entries.Count -ne 1 -or $entries[0] -cnotmatch "^\[[0-9 :.-]+\] $Diagnostic$") {
                throw "${Case}: expected one redacted launch diagnostic."
            }
        } elseif (Test-Path -LiteralPath $log) {
            throw "${Case}: quiet startup contention should not log a failure."
        }
        Write-Host "PASS $Case"
    } finally {
        if (-not $process.HasExited) {
            $process.Kill()
            $process.WaitForExit()
        }
        $process.Dispose()
    }
}

New-Item -ItemType Directory -Path $profileDir | Out-Null
try {
    New-Item -ItemType Directory -Path $leasePath | Out-Null
    $denied = 'Screeny launch failed: UnauthorizedAccessException \(0x80070005\)\.'
    Test-Launch 'Startup lease denial is quiet' $true 1 $denied
    Test-Launch 'Manual lease denial shows feedback' $false 1 $denied
    Remove-Item -LiteralPath $leasePath

    $lease = [IO.File]::Open($leasePath, 'OpenOrCreate', 'ReadWrite', 'None')
    try {
        Test-Launch 'Startup contender exits quietly' $true 0 ''
        Test-Launch 'Manual activation timeout shows feedback' $false 1 `
            'Screeny launch failed: TimeoutException \(0x80131505\)\.'
    } finally {
        $lease.Dispose()
    }
} finally {
    Remove-Item -LiteralPath $profileDir -Recurse -Force
}
