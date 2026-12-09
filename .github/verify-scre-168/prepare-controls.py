import sys
from pathlib import Path


def splice(file, anchor, replacement):
    path = Path(file)
    source = path.read_text(encoding="utf-8")
    assert source.count(anchor) == 1, (file, anchor)
    path.write_text(source.replace(anchor, replacement), encoding="utf-8")


stage = sys.argv[1]
probe = ".github/journeys/tracking/Rollover.cs"

if stage == "race":
    splice("MainWindow.UI.cs", """                    if (!IsCurrentUsageView(revision) || !CanRefreshHistory || _chartRefreshRequested ||
                        (reconcile && !CanRefreshAfterDrain) ||""", """                    var gate = refreshHistory ? Environment.GetEnvironmentVariable("SCRE168_GATE") : null;
                    if (gate != null && !System.IO.File.Exists(gate + ".waiting"))
                    {
                        System.IO.File.WriteAllText(gate + ".waiting", "snapshot-read");
                        var timeout = System.Diagnostics.Stopwatch.StartNew();
                        while (!System.IO.File.Exists(gate + ".release") && timeout.ElapsedMilliseconds < 30000)
                            await System.Threading.Tasks.Task.Delay(20);
                        bool current = IsCurrentUsageView(revision);
                        System.IO.File.WriteAllText(gate + ".observed", $"revisionCurrent={current}");
                    }
                    if (!IsCurrentUsageView(revision) || !CanRefreshHistory || _chartRefreshRequested ||
                        (reconcile && !CanRefreshAfterDrain) ||""")
    splice(probe, """        if (unrelated)
        {
            display = day;
            Need(ReadLedger""", """        var gate = Environment.GetEnvironmentVariable("SCRE168_GATE");
        if (unrelated) display = day;
        if (unrelated || gate != null)
        {
            Need(ReadLedger""")
    original = """        var unchanged = unrelated ? UnrelatedReportStaysUnchanged() : MatchesReport();"""
    splice(probe, original, """        if (gate != null)
        {
            Wait(() => System.IO.File.Exists(gate + ".waiting"), "historicalSnapshotWasNotTaken", 8000);
            SelectPreset("Last 7 days");
            Wait(NewSelectionMatches, "newRangeLoadedBeforeOldReadReleased", 8000);
            System.IO.File.WriteAllText(gate + ".release", "new-range-published");
            Wait(() => System.IO.File.Exists(gate + ".observed") &&
                System.IO.File.ReadAllText(gate + ".observed") == "revisionCurrent=False",
                "newSelectionDidNotSupersedeOldRead", 8000);
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < 3000)
            {
                Need(NewSelectionMatches(), "oldReadReplacedNewSelection");
                Thread.Sleep(100);
            }
            Console.WriteLine($"RACE priorSnapshotRead=true releasedAfterSelection=true selection={Text("DateDisplay")} most={Text("MostUsedApp")} seenOldRevision=false");
            return;
        }
        bool NewSelectionMatches() => Text("DateDisplay") == "Feb 24 – Mar 1, 2024" &&
            Text("MostUsedApp") == "Synthetic Marker" && Text("MostUsedAppTime") == "3m 0s";
""" + original)
elif stage == "pending":
    splice(".github/journeys/tracking/fixture.py", """    elif len(sys.argv) == 3 and sys.argv[1] == "observe":
""", """    elif len(sys.argv) == 3 and sys.argv[1] == "hold":
        with closing(sqlite3.connect(sys.argv[2], timeout=8, isolation_level=None)) as db:
            db.execute("BEGIN IMMEDIATE")
            print("HOLD", flush=True)
            sys.stdin.readline()
            db.execute("ROLLBACK")
    elif len(sys.argv) == 3 and sys.argv[1] == "observe":
""")
    splice(probe, """        _stage = "rolloverCommittedSlices";""", """        var hold = new ProcessStartInfo(args[3]) {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        foreach (var argument in new[] { "-I", "-B", args[4], "hold", args[5] })
            hold.ArgumentList.Add(argument);
        using var writerLock = Process.Start(hold)!;
        try
        {
            _stage = "rolloverPendingSlices";
            var acquired = writerLock.StandardOutput.ReadLineAsync();
            Need(acquired.Wait(5000) && acquired.Result == "HOLD", "syntheticWriteLockNotAcquired");
            WaitIdle(target, owner, input, 310000, 324000);
            Need(Ledger([]) == "OK []", "ownedRowsCommittedWhileWriterBlocked");
            Wait(() => Text("MostUsedApp") == "Screeny Tracking Fixture" &&
                Text("ChartTimeValue") == Text("TotalScreenTime") && Text("IdleTimeValue") != "absent" &&
                Text("TotalScreenTime") != "0s", "queuedPriorDayNotShown", 8000);
            Need(Ledger([]) == "OK []", "queuedReportIsNotCommitEvidence");
            Console.WriteLine($"PENDING ownerCommittedRows=0 usage={Text("TotalScreenTime")} idle={Text("IdleTimeValue")}");
        }
        finally
        {
            writerLock.StandardInput.Close();
            if (!writerLock.WaitForExit(3000)) writerLock.Kill();
        }

        _stage = "rolloverCommittedSlices";""")
    splice(probe, """        WaitIdle(target, owner, input, 310000, 324000);
        var visits""", """        Need(Foreground(target, owner) && input.Tick == ReadInput().Tick, "busyObservationDidNotReturnInput");
        var visits""")
else:
    raise ValueError(stage)
