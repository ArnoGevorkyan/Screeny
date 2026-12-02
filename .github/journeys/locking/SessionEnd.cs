using System.Diagnostics;
using System.IO;
using Forms = System.Windows.Forms;

internal sealed partial class Probe
{
    private void RunSessionEnd(bool expires)
    {
        _journey = "Desktop end-session notifications";
        _window = Window(app);
        var area = Forms.Screen.PrimaryScreen?.WorkingArea
            ?? throw new InvalidOperationException("Expected an interactive monitor");
        var neutralX = area.Left + 550;
        var neutralY = area.Top + 35;
        Expect("Screeny window position", true,
            SetWindowPos(_window, 0, area.Left + 8, area.Top + 8, 1000, area.Height - 16, 0x0004));
        Foreground(_window, neutralX, neutralY);
        WaitFor("initial tracking status", "Active", Status, 30000);
        Invoke(Id("TrackingStatusButton"), "Pause");
        WaitFor("pause before fixture", "Paused", Status);
        Invoke(Id("TrackingStatusButton"), "Resume");
        WaitFor("resume before fixture", "Active", Status);

        using var target = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Probe.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "--target" }
        })!;
        try
        {
            var targetWindow = Window(target);
            var targetX = Math.Min(area.Left + 910, area.Right - 80);
            var targetY = area.Top + 465;
            Expect("fixture window position", true,
                SetWindowPos(targetWindow, 0, targetX - 30, targetY - 30, 180, 140, 0x0014));
            for (var previous = 0; previous < (expires ? 1 : 2); previous++)
            {
                var ending = expires || previous != 0;
                using var hold = HoldLedger();
                try
                {
                    var output = hold.StandardOutput.ReadLineAsync();
                    Expect("foreign SQLite writer", "HOLD reserved",
                        output.Wait(10000) ? output.Result : "timed out");
                    Foreground(targetWindow, targetX, targetY);
                    Thread.Sleep(6200);
                    Expect("fixture remains foreground for a completed visit", targetWindow, GetForegroundWindow());
                    Foreground(_window, neutralX, neutralY);
                    WaitFor("queued visit while database is locked", "Active · Saving delayed", Status, 12000);
                    var locked = ReadLedger();
                    Expect("only prior fixture visits are committed under the lock", previous, locked.Visits);
                    Expect("committed seed", 1, locked.Seeds);

                    if (ending)
                    {
                        if (expires) Stop(target);
                        Key(0x73, 0x12);
                        WaitFor("Screeny hidden, main HWND retained", "hidden", () =>
                            Owner(_window) == app.Id && !IsWindowVisible(_window) ? "hidden" : "not hidden");
                        if (!expires)
                        {
                            Foreground(targetWindow, targetX, targetY);
                            Thread.Sleep(6200);
                            Expect("fixture has an open foreground visit at session end", targetWindow, GetForegroundWindow());
                            Expect("unfinished visit is not committed", locked, ReadLedger());
                        }
                    }

                    Expect("WM_QUERYENDSESSION vote", (nint)1, SessionMessage(0x0011, 0, 1000));
                    if (!ending)
                    {
                        Expect("WM_ENDSESSION(FALSE) result", (nint)0, SessionMessage(0x0016, 0, 1000));
                        Expect("cancel leaves locked ledger unchanged", locked, ReadLedger());
                        Expect("cancel leaves tracking running", "Active · Saving delayed", Status());
                        Release(hold);
                        WaitFor("canceled session flushes after unlock", "1:1", () =>
                        {
                            var rows = ReadLedger();
                            return $"{rows.Visits}:{rows.Finished}";
                        }, 15000);
                        WaitFor("canceled session keeps tracking active", "Active", Status, 15000);
                        Console.WriteLine("PASS ENDSESSION(FALSE): tracking stays active and one visit saves after unlock");
                        continue;
                    }

                    using var started = new ManualResetEventSlim();
                    var confirmed = Task.Run(() =>
                    {
                        started.Set();
                        var entered = Stopwatch.GetTimestamp();
                        var result = SessionMessage(0x0016, 1, 4500);
                        return (Result: result, Entered: entered, Returned: Stopwatch.GetTimestamp());
                    });
                    Expect("confirmed native message sender started", true, started.Wait(5000));
                    var readWhileLocked = expires || confirmed.Wait(250);
                    var readAfterReturn = readWhileLocked ? ReadReturnedState() : null;
                    var unlockRequested = Stopwatch.GetTimestamp();
                    Release(hold);
                    readAfterReturn ??= ReadReturnedState();
                    var (result, entered, returned) = confirmed.GetAwaiter().GetResult();
                    var elapsed = Stopwatch.GetElapsedTime(entered, returned);
                    var returnedBeforeUnlockRequest = returned < unlockRequested;
                    var totalVisits = expires ? 1 : 3;

                    Expect("WM_ENDSESSION(TRUE) result", (nint)0, result);
                    WaitFor("SQLite recovers all fixture visits", $"{totalVisits}:{totalVisits}", () =>
                    {
                        var rows = ReadLedger();
                        return $"{rows.Visits}:{rows.Finished}";
                    }, 15000);
                    Console.WriteLine($"ENDSESSION(TRUE): callback {elapsed.TotalMilliseconds:F0} ms; " +
                        $"returned before unlock request={returnedBeforeUnlockRequest}; " +
                        $"finalized at first read after return={readAfterReturn.Finished}; ledger after unlock={ReadLedger().Finished}");
                    Expect("seed remains intact at callback return", 1, readAfterReturn.Seeds);
                    Expect("database integrity at callback return", "ok", readAfterReturn.Integrity);
                    Expect("callback returns before unlock only when the wait expires", expires, returnedBeforeUnlockRequest);
                    Expect("completed and open visits saved within the available budget", expires ? 0 : totalVisits, readAfterReturn.Finished);

                    if (expires && elapsed < TimeSpan.FromSeconds(2.5))
                        throw new InvalidOperationException("The callback returned before the writer's three-second wait expired");

                    Snapshot ReadReturnedState()
                    {
                        confirmed.GetAwaiter().GetResult();
                        return ReadLedger();
                    }
                }
                finally { Stop(hold); }
            }
        }
        finally { Stop(target); }
    }

    private nint SessionMessage(uint message, nint decision, uint timeout)
    {
        Expect("session message targets only the disposable Screeny HWND", app.Id, Owner(_window));
        if (SendMessageTimeout(_window, message, decision, unchecked((nint)0x80000000u), 0x0022, timeout, out var result) == 0)
            throw new InvalidOperationException($"Message 0x{message:X} did not return within {timeout} ms");
        return result;
    }
}
