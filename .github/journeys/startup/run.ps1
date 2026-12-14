param([Parameter(Mandatory)][string] $App)

$ErrorActionPreference = 'Stop'
$profileDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ScreenTimeTracker'
if ((Test-Path -LiteralPath $profileDir) -or (Get-Process Screeny -ErrorAction SilentlyContinue)) {
    throw 'Launch feedback requires a disposable desktop with no Screeny profile or process.'
}

Add-Type @'
using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public static class LaunchDialog
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr window, StringBuilder name, int count);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}

public sealed class ExitingOwnerPipe : IDisposable
{
    private readonly CancellationTokenSource _stop = new CancellationTokenSource();
    private readonly NamedPipeServerStream _server;
    private readonly Task _loop;
    private FileStream _lease;
    private int _rejections;

    public ExitingOwnerPipe(string pipeName, FileStream lease, bool releaseAfterFirstReject)
    {
        _lease = lease;
        _server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _loop = Task.Run(() => RunAsync(releaseAfterFirstReject));
    }

    public int Rejections => Volatile.Read(ref _rejections);

    private async Task RunAsync(bool releaseAfterFirstReject)
    {
        var command = new byte[1];
        var reject = new byte[] { 2 };
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await _server.WaitForConnectionAsync(_stop.Token);
                try
                {
                    int read = await _server.ReadAsync(command, 0, 1, _stop.Token);
                    if (read == 1 && command[0] == 1)
                    {
                        Interlocked.Increment(ref _rejections);
                        await _server.WriteAsync(reject, 0, 1, _stop.Token);
                        using (var drain = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                        {
                            drain.CancelAfter(500);
                            try { await _server.ReadAsync(command, 0, 1, drain.Token); }
                            catch (OperationCanceledException) { }
                        }
                    }
                }
                catch (IOException) { }
                finally
                {
                    try { _server.Disconnect(); } catch { }
                }

                if (releaseAfterFirstReject && Volatile.Read(ref _rejections) > 0)
                {
                    _server.Dispose();
                    await Task.Delay(150, _stop.Token);
                    Interlocked.Exchange(ref _lease, null)?.Dispose();
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _server.Dispose(); } catch { }
        try { _loop.Wait(2000); } catch { }
        Interlocked.Exchange(ref _lease, null)?.Dispose();
        _stop.Dispose();
    }
}
'@

$appPath = (Resolve-Path -LiteralPath $App).Path
$dbPath = [IO.Path]::GetFullPath((Join-Path $profileDir 'screentime.db'))
$leasePath = "$dbPath.owner"
$log = Join-Path $profileDir 'app_log.txt'
$firstRunDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Screeny'
$hadFirstRunDir = Test-Path -LiteralPath $firstRunDir
$sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
$identity = "$sessionId||$($dbPath.ToUpperInvariant())"
$pipeHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($identity)))
$pipeName = "Screeny.Activate.$pipeHash"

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

    $stuckLease = [IO.File]::Open($leasePath, 'OpenOrCreate', 'ReadWrite', 'None')
    $stuckOwner = [ExitingOwnerPipe]::new($pipeName, $stuckLease, $false)
    try {
        Test-Launch 'Manual relaunch rejected by stuck exiting owner shows feedback' $false 1 `
            'Screeny launch failed: TimeoutException \(0x80131505\)\.'
        if ($stuckOwner.Rejections -lt 1) {
            throw 'Manual relaunch rejected by stuck exiting owner: expected at least one rejected handshake.'
        }
    } finally {
        $stuckOwner.Dispose()
    }

    if (Test-Path -LiteralPath $log) { Remove-Item -LiteralPath $log }
    $exitingLease = [IO.File]::Open($leasePath, 'OpenOrCreate', 'ReadWrite', 'None')
    $exitingOwner = [ExitingOwnerPipe]::new($pipeName, $exitingLease, $true)
    $takeover = $null
    $relaunch = $null
    try {
        $launch = [Diagnostics.ProcessStartInfo]::new($appPath)
        $launch.UseShellExecute = $false
        $launch.WorkingDirectory = Split-Path -Parent $appPath
        $takeover = [Diagnostics.Process]::Start($launch)

        $deadline = [Diagnostics.Stopwatch]::StartNew()
        $handle = [IntPtr]::Zero
        while ($deadline.Elapsed.TotalSeconds -lt 15 -and -not $takeover.HasExited) {
            $takeover.Refresh()
            $handle = $takeover.MainWindowHandle
            if ($handle -ne [IntPtr]::Zero) { break }
            Start-Sleep -Milliseconds 100
        }
        if ($takeover.HasExited) {
            throw "Manual relaunch during exiting owner: expected takeover window, found exit $($takeover.ExitCode)."
        }
        if ($handle -eq [IntPtr]::Zero) {
            throw 'Manual relaunch during exiting owner: expected a main window after takeover, found none.'
        }
        $class = [Text.StringBuilder]::new(64)
        [void][LaunchDialog]::GetClassName($handle, $class, $class.Capacity)
        if ($class.ToString() -eq '#32770' -or $takeover.MainWindowTitle -cne 'Screeny') {
            throw "Manual relaunch during exiting owner: expected Screeny main window, found class '$($class.ToString())' title '$($takeover.MainWindowTitle)'."
        }
        if ($exitingOwner.Rejections -lt 1) {
            throw 'Manual relaunch during exiting owner: expected rejected handshake before lease takeover.'
        }
        Write-Host 'PASS Manual relaunch during exiting owner takes over cleanly'

        $relaunch = [Diagnostics.Process]::Start($launch)
        if (-not $relaunch.WaitForExit(10000)) {
            throw 'Manual relaunch against live owner: expected contender to exit after activation ack.'
        }
        if ($relaunch.ExitCode -ne 0) {
            throw "Manual relaunch against live owner: expected exit 0, found $($relaunch.ExitCode)."
        }
        if ($takeover.HasExited) {
            throw 'Manual relaunch against live owner: expected existing owner to remain running.'
        }
        Write-Host 'PASS Manual relaunch against live owner receives activation ack'
    } finally {
        if ($relaunch) {
            if (-not $relaunch.HasExited) { $relaunch.Kill(); $relaunch.WaitForExit() }
            $relaunch.Dispose()
        }
        if ($takeover) {
            if (-not $takeover.HasExited) { $takeover.Kill(); $takeover.WaitForExit() }
            $takeover.Dispose()
        }
        $exitingOwner.Dispose()
    }
} finally {
    if (Test-Path -LiteralPath $profileDir) { Remove-Item -LiteralPath $profileDir -Recurse -Force }
    if (-not $hadFirstRunDir -and (Test-Path -LiteralPath $firstRunDir)) {
        Remove-Item -LiteralPath $firstRunDir -Recurse -Force
    }
}
