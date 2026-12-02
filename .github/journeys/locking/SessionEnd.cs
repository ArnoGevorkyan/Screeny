using System.Diagnostics;
using System.IO;
using Forms = System.Windows.Forms;

internal sealed partial class Probe
{
    private void RunSessionEnd()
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
            var targetX = area.Left + 910;
            var targetY = area.Top + 465;
            Expect("fixture window position", true,
                SetWindowPos(targetWindow, 0, targetX - 30, targetY - 30, 180, 140, 0x0014));
            for (var previous = 0; previous < 2; previous++)
            {
                var ending = previous != 0;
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
                        Stop(target);
                        Key(0x73, 0x12);
                        WaitFor("Screeny hidden, main HWND retained", "hidden", () =>
                            Owner(_window) == app.Id && !IsWindowVisible(_window) ? "hidden" : "not hidden");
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
                        return SessionMessage(0x0016, 1, 4500);
                    });
                    Expect("confirmed native message sender started", true, started.Wait(5000));
                    var earlyReturn = confirmed.Wait(250);
                    Snapshot atReturn;
                    if (earlyReturn)
                    {
                        atReturn = ReadLedger();
                        Release(hold);
                    }
                    else
                    {
                        Release(hold);
                        confirmed.GetAwaiter().GetResult();
                        atReturn = ReadLedger();
                    }
                    Expect("WM_ENDSESSION(TRUE) result", (nint)0, confirmed.GetAwaiter().GetResult());
                    WaitFor("released lock permits the completed visit to save", "2:2", () =>
                    {
                        var rows = ReadLedger();
                        return $"{rows.Visits}:{rows.Finished}";
                    }, 15000);
                    Console.WriteLine($"ENDSESSION(TRUE): returned before release={earlyReturn}; " +
                        $"finalized at return={atReturn.Finished}; ledger after unlock={ReadLedger().Finished}");
                    Expect("seed remains intact at callback return", 1, atReturn.Seeds);
                    Expect("database integrity at callback return", "ok", atReturn.Integrity);
                    Expect("completed visits persisted before confirmed callback returned", 2, atReturn.Finished);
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
