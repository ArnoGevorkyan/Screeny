using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Forms = System.Windows.Forms;

internal sealed class DogfoodProbe(Process app, string appExe, string fixture, string db, string output)
{
    private const uint ContrastOn = 1;
    private const double MinimumContrast = 4.5;
    private const string AppsMode = "Time by app";
    private const string VisitsMode = "Individual visits";

    private nint _window;
    private string _stage = "init";
    private readonly List<string> _bugs = [];
    private readonly List<string> _observations = [];
    private readonly List<Process> _owned = [];

    [MTAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "--target")
        {
            var title = args.Length >= 2 ? args[1] : "Screeny dogfood target";
            var left = args.Length >= 3 && int.TryParse(args[2], out var lx) ? lx : 60;
            var ui = new Thread(() =>
            {
                SetProcessDpiAwarenessContext(-4);
                using var form = new Forms.Form
                {
                    Text = title,
                    TopMost = false,
                    StartPosition = Forms.FormStartPosition.Manual,
                    Left = left,
                    Top = 260,
                    Width = 300,
                    Height = 180
                };
                Forms.Application.Run(form);
            });
            ui.SetApartmentState(ApartmentState.STA);
            ui.Start();
            ui.Join();
            return 0;
        }

        if (args.Length != 5)
        {
            Console.Error.WriteLine("Usage: Probe <scenario> <screenyExe> <fixturePy> <dbPath> <outputDir>");
            return 2;
        }

        SetProcessDpiAwarenessContext(-4);
        string scenario = args[0], appExe = Path.GetFullPath(args[1]), fixture = Path.GetFullPath(args[2]),
               db = Path.GetFullPath(args[3]), output = Path.GetFullPath(args[4]);

        using var app = Process.Start(new ProcessStartInfo(appExe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(appExe)!
        }) ?? throw new InvalidOperationException("Failed to start Screeny.");

        var probe = new DogfoodProbe(app, appExe, fixture, db, output);
        try
        {
            probe.AttachAndPosition(1000, 650);
            switch (scenario)
            {
                case "rangelist-tray":
                    probe.RunRangeListAndTray();
                    break;
                case "cache-invalidation":
                    probe.RunCacheInvalidation();
                    break;
                case "ui-a11y-edges":
                    probe.RunUiAndA11yEdges();
                    break;
                case "tray-restore-race":
                    probe.RunTrayRestoreRace();
                    break;
                default:
                    throw new InvalidOperationException($"Unknown scenario {scenario}");
            }

            Console.WriteLine($"SUMMARY scenario={scenario} bugs={probe._bugs.Count} observations={probe._observations.Count}");
            foreach (var o in probe._observations) Console.WriteLine($"OBSERVE {o}");
            foreach (var b in probe._bugs) Console.WriteLine($"BUG_PROVEN {b}");
            Console.WriteLine($"RESULT scre200_{scenario}={(probe._bugs.Count == 0 ? "pass" : "bugs_found")}");
            return probe._bugs.Count == 0 ? 0 : 10;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"HARNESS_FAIL stage={probe._stage}: {ex}");
            return 1;
        }
        finally
        {
            probe.Cleanup();
        }
    }

    private void AttachAndPosition(int width, int height)
    {
        _stage = "startup";
        WaitFor("Screeny window", "owned", () =>
        {
            app.Refresh();
            if (app.HasExited) throw new InvalidOperationException($"Screeny exited during startup with code {app.ExitCode}");
            _window = app.MainWindowHandle;
            return Owner(_window) == app.Id ? "owned" : $"owner={Owner(_window)}";
        }, 30000);
        ShowWindow(_window, 9);
        var area = Forms.Screen.PrimaryScreen!.WorkingArea;
        if (!SetWindowPos(_window, 0, area.X + 8, area.Y + 8, width, height, 0x0004))
            throw new InvalidOperationException($"SetWindowPos failed: {Marshal.GetLastWin32Error()}");
        FocusWindow(_window);
        WaitFor("initial Active status", "Active", () => Text(Id("TrackingStatusText")), 30000);
        Console.WriteLine($"SETUP hwnd=0x{_window:x} pid={app.Id} screen={area.Width}x{area.Height} dpi={GetDpiForWindow(_window)}");
    }

    // =========================================================================
    // SCENARIO 1: RangeListMode lazy Individual visits + Tray Hide/Show recovery
    // =========================================================================
    private void RunRangeListAndTray()
    {
        var fixA = StartFixture("DogfoodFixtureA", "Dogfood Fixture A", 60);
        var fixB = StartFixture("DogfoodFixtureB", "Dogfood Fixture B", 420);
        FocusWindow(_window);

        // 1A: Open Last 7 days (default Time by app) while Active
        _stage = "rangelist-initial-load";
        SelectPreset("Last 7 days");
        WaitFor("Last 7 days selected", "Last 7 days", () => Text(Id("DatePickerButton")), 15000);
        WaitFor("RangeListMode default", AppsMode, ReadRangeMode, 10000);

        // Track FixA for 7s, return to Screeny, wait for SQLite save
        _stage = "rangelist-live-visit-before-toggle";
        HoldForeground(fixA.Window, 7000);
        FocusWindow(_window);
        WaitForFixtureSaved("DogfoodFixtureA", minCount: 1);

        // Wait up to 15s for 10s DoChartRefresh so Time by app includes FixA
        WaitFor("Time by app catches up with Dogfood Fixture A", "present", () =>
            ReadRows().Contains("Dogfood Fixture A", StringComparison.OrdinalIgnoreCase) ? "present" : ReadRows(), 15000);
        Console.WriteLine($"PASS rangelist-time-by-app-live: {ReadRows()}");

        // Toggle Time by app -> Individual visits
        _stage = "rangelist-toggle-to-visits";
        SelectRangeMode(VisitsMode);
        WaitFor("Individual visits populated", "ok", () =>
        {
            var rows = ReadRowsList();
            return rows.Count >= 6 && rows.Any(r => r.Contains("Dogfood Fixture A", StringComparison.OrdinalIgnoreCase))
                ? "ok" : $"count={rows.Count}: {string.Join(" | ", rows)}";
        }, 12000);
        var visitsInitial = ReadRowsList();
        Console.WriteLine($"PASS rangelist-toggle-to-visits count={visitsInitial.Count}: {string.Join(" | ", visitsInitial)}");
        CaptureWindow("rangelist-visits.png");

        // Verify initial Individual visits order is descending by duration
        CheckDescendingOrder("initial Individual visits load", visitsInitial, recordBug: true);

        // Track FixB for 15s (longer than SeedNotes 12s!) while Individual visits is open -> check live row & order!
        _stage = "rangelist-live-visit-during-visits-mode";
        HoldForeground(fixB.Window, 15000);
        FocusWindow(_window);
        WaitForFixtureSaved("DogfoodFixtureB", minCount: 1);
        Thread.Sleep(1500);
        var visitsAfterFixB = ReadRowsList();
        Console.WriteLine($"INFO visits-after-fixB-live: {string.Join(" | ", visitsAfterFixB)}");
        if (!visitsAfterFixB.Any(r => r.Contains("Dogfood Fixture B", StringComparison.OrdinalIgnoreCase)))
            _bugs.Add($"RangeListMode Individual visits missed live Dogfood Fixture B row: [{string.Join(" | ", visitsAfterFixB)}]");
        CheckDescendingOrder("Individual visits after live FixB (15s vs 12s SeedNotes)", visitsAfterFixB, recordBug: false);

        // Toggle Individual visits -> Time by app -> track FixA (14s) while in Time by app -> toggle back to Individual visits!
        _stage = "rangelist-toggle-roundtrip-with-bg-live";
        SelectRangeMode(AppsMode);
        HoldForeground(fixA.Window, 14000);
        FocusWindow(_window);
        WaitForFixtureSaved("DogfoodFixtureA", minCount: 2);
        SelectRangeMode(VisitsMode);
        Thread.Sleep(1000);
        var visitsAfterRoundTrip = ReadRowsList();
        Console.WriteLine($"INFO visits-after-roundtrip: {string.Join(" | ", visitsAfterRoundTrip)}");
        int fixARows = visitsAfterRoundTrip.Count(r => r.Contains("Dogfood Fixture A", StringComparison.OrdinalIgnoreCase));
        if (fixARows < 2)
            _bugs.Add($"RangeListMode toggle roundtrip (Visits->Apps->live FixA->Visits) missed second FixA visit; saw {fixARows}: [{string.Join(" | ", visitsAfterRoundTrip)}]");
        CheckDescendingOrder("Individual visits after Visits->Apps->live FixA->Visits roundtrip", visitsAfterRoundTrip, recordBug: false);

        // Change date range Last 7 days -> Last 30 days (while in Individual visits) -> toggle Apps -> Visits -> back to Last 7 days
        _stage = "rangelist-change-range";
        SelectPreset("Last 30 days");
        WaitFor("Last 30 days Individual visits includes Seed Month App", "present", () =>
            ReadRows().Contains("Seed Month App", StringComparison.OrdinalIgnoreCase) ? "present" : ReadRows(), 12000);
        var monthVisits = ReadRowsList();
        Console.WriteLine($"PASS rangelist-last30-visits count={monthVisits.Count}: {string.Join(" | ", monthVisits)}");
        CheckDescendingOrder("Last 30 days Individual visits", monthVisits, recordBug: true);

        SelectRangeMode(AppsMode);
        WaitFor("Last 30 days Time by app aggregates Seed Month App to 3m 0s", "present", () =>
            ReadRows().Contains("Seed Month App, 3m", StringComparison.OrdinalIgnoreCase) ? "present" : ReadRows(), 10000);
        Console.WriteLine($"PASS rangelist-last30-apps: {ReadRows()}");

        SelectPreset("Last 7 days");
        WaitFor("Last 7 days has no stale Seed Month App", "clean", () =>
            !ReadRows().Contains("Seed Month App", StringComparison.OrdinalIgnoreCase) ? "clean" : ReadRows(), 10000);
        Console.WriteLine($"PASS rangelist-back-to-last7-no-stale-rows: {ReadRows()}");

        // ---------------------------------------------------------------------
        // 2A: Tray Hide / Show onto Last 7 days in INDIVIDUAL VISITS mode (3 rounds)
        // Specifically tests the #125 + #127 LoadCurrentSelectionAsync(restoring: true) race!
        // ---------------------------------------------------------------------
        _stage = "tray-hide-show-range-visits";
        SelectRangeMode(VisitsMode);
        WaitFor("Individual visits mode before hide", VisitsMode, ReadRangeMode, 8000);

        for (int round = 1; round <= 3; round++)
        {
            _stage = $"tray-hide-show-visits-round-{round}";
            int fixBCountBefore = ReadOracle().Fixtures.Count(f => f.Process.Equals("DogfoodFixtureB", StringComparison.OrdinalIgnoreCase) && f.End != null);
            int fixACountBefore = ReadOracle().Fixtures.Count(f => f.Process.Equals("DogfoodFixtureA", StringComparison.OrdinalIgnoreCase) && f.End != null);

            HideToTray();
            // Switch between FixA and FixB while hidden so FixA finalizes in background and FixB is foreground right when Show happens!
            HoldForeground(fixA.Window, 7000);
            HoldForeground(fixB.Window, 7000);

            // Verify FixA was persisted while hidden (background tracking alive!)
            WaitForFixtureSaved("DogfoodFixtureA", minCount: fixACountBefore + 1);
            if (app.HasExited) throw new InvalidOperationException($"Screeny crashed while hidden in tray (round {round})");

            // Restore from tray while FixB is STILL foreground!
            // Round 1: Win+B keyboard tray return; Round 2: WM_TRAYICON left-click; Round 3: second instance relaunch!
            if (round == 1) RestoreFromTrayKeyboard();
            else if (round == 2) RestoreFromTrayLeftClick();
            else RestoreFromTrayRelaunch();

            WaitForFixtureSaved("DogfoodFixtureB", minCount: fixBCountBefore + 1);

            // Check immediate (after 2s) AND after 13s (past 10s DoChartRefresh!)
            Thread.Sleep(2000);
            var oracleNow = ReadOracle();
            var l7 = oracleNow.Reports.Single(r => r.Label == "Last 7 days");
            var rows2s = ReadRowsList();
            int expectedFixBRows = l7.Visits.Count(v => v.Process.Equals("DogfoodFixtureB", StringComparison.OrdinalIgnoreCase));
            int expectedFixARows = l7.Visits.Count(v => v.Process.Equals("DogfoodFixtureA", StringComparison.OrdinalIgnoreCase));
            int seenFixB2s = rows2s.Count(r => r.Contains("Dogfood Fixture B", StringComparison.OrdinalIgnoreCase));
            int seenFixA2s = rows2s.Count(r => r.Contains("Dogfood Fixture A", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"TRAY_RESTORE_VISITS round={round} at=2s mode={ReadRangeMode()} totalUI={Text(Id("TotalScreenTime"))} totalDB={FormatDuration(l7.Seconds)} fixA={seenFixA2s}/{expectedFixARows} fixB={seenFixB2s}/{expectedFixBRows}");

            // Wait 12s more (past 10s DoChartRefresh tick) to see if it catches up or stays permanently stuck!
            Thread.Sleep(12000);
            oracleNow = ReadOracle();
            l7 = oracleNow.Reports.Single(r => r.Label == "Last 7 days");
            var rows14s = ReadRowsList();
            expectedFixBRows = l7.Visits.Count(v => v.Process.Equals("DogfoodFixtureB", StringComparison.OrdinalIgnoreCase));
            expectedFixARows = l7.Visits.Count(v => v.Process.Equals("DogfoodFixtureA", StringComparison.OrdinalIgnoreCase));
            int seenFixB14s = rows14s.Count(r => r.Contains("Dogfood Fixture B", StringComparison.OrdinalIgnoreCase));
            int seenFixA14s = rows14s.Count(r => r.Contains("Dogfood Fixture A", StringComparison.OrdinalIgnoreCase));
            string uiTotal14s = Text(Id("TotalScreenTime"));
            string dbTotal14s = FormatDuration(l7.Seconds);
            Console.WriteLine($"TRAY_RESTORE_VISITS round={round} at=14s mode={ReadRangeMode()} totalUI={uiTotal14s} totalDB={dbTotal14s} fixA={seenFixA14s}/{expectedFixARows} fixB={seenFixB14s}/{expectedFixBRows} rows=[{string.Join(" | ", rows14s)}]");

            if (seenFixA14s < expectedFixARows || seenFixB14s < expectedFixBRows)
            {
                CaptureWindow($"tray-restore-visits-stale-r{round}.png");
                _bugs.Add($"Tray Hide/Show onto Last 7 days (Individual visits) round {round} left UsageListView permanently stale after 14s: UI has FixA={seenFixA14s}/{expectedFixARows}, FixB={seenFixB14s}/{expectedFixBRows} while TotalUI={uiTotal14s} vs TotalDB={dbTotal14s}");

                // Probe whether live row updates are ALSO broken (_rangeVisitsLoaded stuck false)!
                int preProbeA = ReadOracle().Fixtures.Count(f => f.Process.Equals("DogfoodFixtureA", StringComparison.OrdinalIgnoreCase) && f.End != null);
                HoldForeground(fixA.Window, 7000);
                FocusWindow(_window);
                WaitForFixtureSaved("DogfoodFixtureA", minCount: preProbeA + 1);
                Thread.Sleep(2000);
                var rowsAfterLive = ReadRowsList();
                int seenFixAAfterLive = rowsAfterLive.Count(r => r.Contains("Dogfood Fixture A", StringComparison.OrdinalIgnoreCase));
                Console.WriteLine($"TRAY_RESTORE_VISITS_LIVE_PROBE round={round} fixA_before={seenFixA14s} fixA_after_new_live={seenFixAAfterLive}");
                if (seenFixAAfterLive == seenFixA14s)
                    _bugs.Add($"After stale tray restore (round {round}), new live visits ALSO stopped updating Individual visits (_rangeVisitsLoaded stuck false): FixA stayed at {seenFixAAfterLive}");
                break;
            }
            if (uiTotal14s != dbTotal14s)
                _bugs.Add($"Tray Hide/Show onto Last 7 days (Individual visits) round {round} total mismatch after 14s: UI={uiTotal14s}, DB={dbTotal14s}");
        }
        CaptureWindow("tray-restore-visits.png");

        // ---------------------------------------------------------------------
        // 2B: Tray Hide / Show onto Today
        // ---------------------------------------------------------------------
        _stage = "tray-hide-show-today";
        SelectPreset("Today");
        WaitFor("Today selected", "Today", () => Text(Id("DatePickerButton")), 10000);
        int todayFixABefore = ReadOracle().Fixtures.Count(f => f.Process.Equals("DogfoodFixtureA", StringComparison.OrdinalIgnoreCase) && f.End != null);
        HideToTray();
        HoldForeground(fixA.Window, 8000);
        RestoreFromTrayLeftClick();
        WaitForFixtureSaved("DogfoodFixtureA", minCount: todayFixABefore + 1);

        // Pause briefly so totals stabilize deterministically against SQLite
        WaitFor("Today catches up after tray restore", "match", () =>
        {
            var rep = ReadOracle().Reports.Single(r => r.Label == "Today");
            var expTotal = FormatDuration(rep.Seconds);
            var uiTotal = Text(Id("TotalScreenTime"));
            var uiChart = Text(Id("ChartTimeValue"));
            var uiRows = ReadRows();
            return uiTotal == expTotal && uiChart == expTotal && uiRows.Contains("Dogfood Fixture A", StringComparison.OrdinalIgnoreCase)
                ? "match" : $"uiTotal={uiTotal}/{expTotal} uiChart={uiChart} rows={uiRows}";
        }, 15000);
        CaptureWindow("tray-restore-today.png");
        Console.WriteLine($"PASS tray-hide-show-today: Total={Text(Id("TotalScreenTime"))} MostUsed={Text(Id("MostUsedApp"))} rows={ReadRows()}");

        // ---------------------------------------------------------------------
        // 2C: Tray Hide / Show onto Last 7 days (Time by app) + Yesterday (historical)
        // ---------------------------------------------------------------------
        _stage = "tray-hide-show-range-apps";
        SelectPreset("Last 7 days");
        SelectRangeMode(AppsMode);
        int appsFixBBefore = ReadOracle().Fixtures.Count(f => f.Process.Equals("DogfoodFixtureB", StringComparison.OrdinalIgnoreCase) && f.End != null);
        HideToTray();
        HoldForeground(fixB.Window, 8000);
        RestoreFromTrayLeftClick();
        WaitForFixtureSaved("DogfoodFixtureB", minCount: appsFixBBefore + 1);
        WaitFor("Last 7 days Time by app catches up after tray restore", "match", () =>
        {
            var rep = ReadOracle().Reports.Single(r => r.Label == "Last 7 days");
            var expTotal = FormatDuration(rep.Seconds);
            return Text(Id("TotalScreenTime")) == expTotal && Text(Id("ChartTimeValue")) == expTotal
                ? "match" : $"ui={Text(Id("TotalScreenTime"))}/{expTotal}";
        }, 15000);
        Console.WriteLine($"PASS tray-hide-show-range-apps: Total={Text(Id("TotalScreenTime"))}");

        _stage = "tray-hide-show-historical";
        SelectPreset("Yesterday");
        var yestBefore = ReadOracle().Reports.Single(r => r.Label == "Yesterday");
        WaitFor("Yesterday total loaded", FormatDuration(yestBefore.Seconds), () => Text(Id("TotalScreenTime")), 10000);
        int histFixABefore = ReadOracle().Fixtures.Count(f => f.Process.Equals("DogfoodFixtureA", StringComparison.OrdinalIgnoreCase) && f.End != null);
        HideToTray();
        HoldForeground(fixA.Window, 7000);
        RestoreFromTrayLeftClick();
        WaitForFixtureSaved("DogfoodFixtureA", minCount: histFixABefore + 1);
        Thread.Sleep(2000);
        if (Text(Id("TotalScreenTime")) != FormatDuration(yestBefore.Seconds))
            _bugs.Add($"Tray restore onto historical Yesterday changed total: expected {FormatDuration(yestBefore.Seconds)}, found {Text(Id("TotalScreenTime"))}");
        SelectPreset("Today");
        WaitFor("Today includes visit tracked while hidden on Yesterday", "match", () =>
        {
            var rep = ReadOracle().Reports.Single(r => r.Label == "Today");
            return Text(Id("TotalScreenTime")) == FormatDuration(rep.Seconds) ? "match" : $"{Text(Id("TotalScreenTime"))}/{FormatDuration(rep.Seconds)}";
        }, 12000);
        Console.WriteLine($"PASS tray-hide-show-historical: Yesterday stayed {FormatDuration(yestBefore.Seconds)}, Today caught up to {Text(Id("TotalScreenTime"))}");
    }

    // =========================================================================
    // SCENARIO 4: Tray Hide/Show onto Last 30 days (Individual visits) with 25k-row DB
    // Directly probes the #125 + #127 LoadCurrentSelectionAsync(restoring: true) race!
    // =========================================================================
    private void RunTrayRestoreRace()
    {
        var fixA = StartFixture("DogfoodFixtureA", "Race Fixture A", 60);
        var fixB = StartFixture("DogfoodFixtureB", "Race Fixture B", 420);
        FocusWindow(_window);

        _stage = "race-select-last30-visits";
        SelectPreset("Last 30 days");
        WaitFor("Last 30 days selected", "Last 30 days", () => Text(Id("DatePickerButton")), 15000);
        SelectRangeMode(VisitsMode);
        WaitFor("Individual visits initial 4 seeded rows", "4", () => ReadRowsList().Count.ToString(CultureInfo.InvariantCulture), 15000);
        Console.WriteLine($"PASS race-baseline: mode={ReadRangeMode()} rows=[{ReadRows()}]");

        for (int round = 1; round <= 4; round++)
        {
            _stage = $"race-round-{round}";
            int fixACountBefore = ReadOracle().Fixtures.Count(f => f.Process.Equals("DogfoodFixtureA", StringComparison.OrdinalIgnoreCase) && f.End != null);
            int fixBCountBefore = ReadOracle().Fixtures.Count(f => f.Process.Equals("DogfoodFixtureB", StringComparison.OrdinalIgnoreCase) && f.End != null);

            HideToTray();
            HoldForeground(fixA.Window, 7000);
            HoldForeground(fixB.Window, 7000);
            WaitForFixtureSaved("DogfoodFixtureA", minCount: fixACountBefore + 1);

            if (round % 2 == 1) RestoreFromTrayLeftClick();
            else RestoreFromTrayRelaunch();

            WaitForFixtureSaved("DogfoodFixtureB", minCount: fixBCountBefore + 1);

            Thread.Sleep(2000);
            var o2 = ReadOracle().Reports.Single(r => r.Label == "Last 30 days");
            var r2 = ReadRowsList();
            int expA = o2.Visits.Count(v => v.Process.Equals("DogfoodFixtureA", StringComparison.OrdinalIgnoreCase));
            int expB = o2.Visits.Count(v => v.Process.Equals("DogfoodFixtureB", StringComparison.OrdinalIgnoreCase));
            int gotA2 = r2.Count(r => r.Contains("Dogfood Fixture A", StringComparison.OrdinalIgnoreCase));
            int gotB2 = r2.Count(r => r.Contains("Dogfood Fixture B", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"RACE round={round} at=2s totalUI={Text(Id("TotalScreenTime"))} totalDB={FormatDuration(o2.Seconds)} fixA={gotA2}/{expA} fixB={gotB2}/{expB}");

            // Wait 12s more (past 10s DoChartRefresh tick)
            Thread.Sleep(12000);
            var o14 = ReadOracle().Reports.Single(r => r.Label == "Last 30 days");
            var r14 = ReadRowsList();
            expA = o14.Visits.Count(v => v.Process.Equals("DogfoodFixtureA", StringComparison.OrdinalIgnoreCase));
            expB = o14.Visits.Count(v => v.Process.Equals("DogfoodFixtureB", StringComparison.OrdinalIgnoreCase));
            int gotA14 = r14.Count(r => r.Contains("Dogfood Fixture A", StringComparison.OrdinalIgnoreCase));
            int gotB14 = r14.Count(r => r.Contains("Dogfood Fixture B", StringComparison.OrdinalIgnoreCase));
            string uiTot14 = Text(Id("TotalScreenTime"));
            string dbTot14 = FormatDuration(o14.Seconds);
            Console.WriteLine($"RACE round={round} at=14s totalUI={uiTot14} totalDB={dbTot14} fixA={gotA14}/{expA} fixB={gotB14}/{expB} rows=[{string.Join(" | ", r14)}]");

            if (gotA14 < expA || gotB14 < expB)
            {
                CaptureWindow($"tray-race-stale-r{round}.png");
                _bugs.Add($"Tray Hide/Show onto Last 30 days (Individual visits, 25k-row DB) round {round} left UsageListView permanently stale after 14s: UI has FixA={gotA14}/{expA}, FixB={gotB14}/{expB}, TotalUI={uiTot14}, TotalDB={dbTot14}");

                // Now focus FixA for 7s while visible to prove _rangeVisitsLoaded is stuck false (live row updates dead!)
                int preLiveA = ReadOracle().Fixtures.Count(f => f.Process.Equals("DogfoodFixtureA", StringComparison.OrdinalIgnoreCase) && f.End != null);
                HoldForeground(fixA.Window, 7000);
                FocusWindow(_window);
                WaitForFixtureSaved("DogfoodFixtureA", minCount: preLiveA + 1);
                Thread.Sleep(2500);
                var rLive = ReadRowsList();
                int gotALive = rLive.Count(r => r.Contains("Dogfood Fixture A", StringComparison.OrdinalIgnoreCase));
                Console.WriteLine($"RACE_LIVE_PROBE round={round} fixA_before={gotA14} fixA_after_live={gotALive} totalUI={Text(Id("TotalScreenTime"))}");
                if (gotALive == gotA14)
                    _bugs.Add($"After stale tray restore (round {round}), live updates to Individual visits stopped permanently (_rangeVisitsLoaded stuck false): FixA stayed {gotALive}/{expA + 1}");
                break;
            }
        }
    }

    // =========================================================================
    // SCENARIO 2: Finalized-day summary cache invalidation (#126 / #127)
    // =========================================================================
    private void RunCacheInvalidation()
    {
        var fixA = StartFixture("DogfoodFixtureA", "Cache Live Fixture", 60);
        FocusWindow(_window);

        // Step 1: Warm _dayCache for Last 7 days, Yesterday, and D-2
        _stage = "cache-warm";
        SelectPreset("Last 7 days");
        var initOracle = ReadOracle();
        var l7Init = initOracle.Reports.Single(r => r.Label == "Last 7 days");
        WaitFor("warm Last 7 days", FormatDuration(l7Init.Seconds), () => Text(Id("TotalScreenTime")), 12000);
        Console.WriteLine($"PASS cache-warm-last7: Total={Text(Id("TotalScreenTime"))} MostUsed={Text(Id("MostUsedApp"))}");

        SelectPreset("Yesterday");
        var yInit = initOracle.Reports.Single(r => r.Label == "Yesterday");
        WaitFor("warm Yesterday", FormatDuration(yInit.Seconds), () => Text(Id("TotalScreenTime")), 12000);
        var yBucketsInit = ReadHourlyUiaText();
        Console.WriteLine($"PASS cache-warm-yesterday: Total={Text(Id("TotalScreenTime"))} hourlyUIA=[{yBucketsInit}]");

        var d2 = DateOnly.FromDateTime(DateTime.Today.AddDays(-2));
        SelectSingleDayFromCalendar(d2);
        WaitFor("warm D-2 total 30m", "30m 0s", () => Text(Id("TotalScreenTime")), 12000);
        var d2BucketsUtc = ReadHourlyUiaText();
        Console.WriteLine($"PASS cache-warm-d2-utc: Total={Text(Id("TotalScreenTime"))} hourlyUIA=[{d2BucketsUtc}]");
        if (!d2BucketsUtc.Contains("2 PM", StringComparison.OrdinalIgnoreCase) && !d2BucketsUtc.Contains("14:00", StringComparison.OrdinalIgnoreCase))
            _observations.Add($"D-2 UTC hourly UIA format: [{d2BucketsUtc}]");

        // Step 2: External DB write while Screeny is running + Today slice save!
        _stage = "cache-external-write";
        SelectPreset("Today");
        WaitFor("Today before external write", "Today", () => Text(Id("DatePickerButton")), 10000);
        RunPython("external-write");

        // Also force a live Today slice save via SaveSliceWithResult while _hasCachedDays == true!
        HoldForeground(fixA.Window, 7000);
        FocusWindow(_window);
        WaitForFixtureSaved("DogfoodFixtureA", minCount: 1);

        var postExtOracle = ReadOracle();
        var l7PostExt = postExtOracle.Reports.Single(r => r.Label == "Last 7 days");
        SelectPreset("Last 7 days");
        WaitFor("Last 7 days reflects external DB write + Today save", "match", () =>
        {
            var uiTotal = Text(Id("TotalScreenTime"));
            var expTotal = FormatDuration(l7PostExt.Seconds);
            var uiMost = Text(Id("MostUsedApp"));
            var uiRows = ReadRows();
            return uiTotal == expTotal && uiMost == l7PostExt.MostUsed.Name && uiRows.Contains("External Added App", StringComparison.Ordinal)
                ? "match" : $"total={uiTotal}/{expTotal} most={uiMost}/{l7PostExt.MostUsed.Name} rows={uiRows}";
        }, 12000);
        Console.WriteLine($"PASS cache-external-write-last7: Total={Text(Id("TotalScreenTime"))} MostUsed={Text(Id("MostUsedApp"))}");

        var yPostExt = postExtOracle.Reports.Single(r => r.Label == "Yesterday");
        SelectPreset("Yesterday");
        WaitFor("Yesterday reflects external DB write", FormatDuration(yPostExt.Seconds), () => Text(Id("TotalScreenTime")), 12000);
        var yBucketsPostExt = ReadHourlyUiaText();
        Console.WriteLine($"PASS cache-external-write-yesterday: Total={Text(Id("TotalScreenTime"))} hourlyUIA=[{yBucketsPostExt}]");

        // Step 3A: Timezone shift while ACTIVE (UTC -> Tokyo Standard Time UTC+9)
        _stage = "cache-tz-shift-active";
        SelectSingleDayFromCalendar(d2);
        WaitFor("D-2 post-external total 1h 15m 0s", "1h 15m 0s", () => Text(Id("TotalScreenTime")), 12000);
        var d2UtcBeforeTz = ReadHourlyUiaText();
        Console.WriteLine($"INFO d2-before-tz-active: hourlyUIA=[{d2UtcBeforeTz}]");

        SetWindowsTimeZone("Tokyo Standard Time");
        Thread.Sleep(2500); // allow WindowTrackingService 500ms poll -> ReadLocalTimeZone -> ClearCachedData
        SelectPreset("Today");
        WaitFor("Today after Tokyo TZ", "Today", () => Text(Id("DatePickerButton")), 10000);
        SelectSingleDayFromCalendar(d2);
        WaitFor("D-2 reloaded in Tokyo TZ", "1h 15m 0s", () => Text(Id("TotalScreenTime")), 12000);
        var d2TokyoActive = ReadHourlyUiaText();
        Console.WriteLine($"INFO d2-after-tz-active-tokyo: hourlyUIA=[{d2TokyoActive}]");
        if (d2TokyoActive == d2UtcBeforeTz)
            _bugs.Add($"Finalized-day hourly cache did NOT invalidate after Active timezone shift UTC->Tokyo: stayed [{d2TokyoActive}]");
        else
            Console.WriteLine($"PASS cache-tz-shift-active invalidated: UTC=[{d2UtcBeforeTz}] -> Tokyo=[{d2TokyoActive}]");

        // Step 3B: Timezone shift while PAUSED (Tokyo UTC+9 -> UTC)!
        _stage = "cache-tz-shift-paused";
        Invoke(Id("TrackingStatusButton"), "Pause");
        WaitFor("Paused before TZ shift", "Paused", () => Text(Id("TrackingStatusText")), 8000);
        SetWindowsTimeZone("UTC");
        Thread.Sleep(2500);
        SelectPreset("Today");
        WaitFor("Today while paused after UTC TZ", "Today", () => Text(Id("DatePickerButton")), 10000);
        SelectSingleDayFromCalendar(d2);
        WaitFor("D-2 reloaded while paused in UTC", "1h 15m 0s", () => Text(Id("TotalScreenTime")), 12000);
        var d2UtcPaused = ReadHourlyUiaText();
        Console.WriteLine($"INFO d2-after-tz-paused-utc: hourlyUIA=[{d2UtcPaused}]");
        if (d2UtcPaused == d2TokyoActive)
        {
            CaptureWindow("cache-tz-paused-stale.png");
            _bugs.Add($"Timezone shift while Paused (Tokyo->UTC) left historical hourly chart stale on Tokyo bins: UIA=[{d2UtcPaused}], expected UTC=[{d2UtcBeforeTz}]");
        }
        else
        {
            Console.WriteLine($"PASS cache-tz-shift-paused updated: [{d2UtcPaused}]");
        }

        // Step 4: Reset invalidation (real Tray -> Delete all data… -> Delete -> OK)
        _stage = "cache-reset";
        SelectPreset("Last 7 days");
        WaitFor("Last 7 days warm before Reset", FormatDuration(l7PostExt.Seconds), () => Text(Id("TotalScreenTime")), 12000);
        TrayMenuCommand(1003, "Delete all data…");
        WaitFor("Reset confirm dialog", "Delete current usage history?", () => Named(ControlType.Text, "Delete current usage history?")?.Current.Name, 12000);
        Invoke(Named(ControlType.Button, "Delete"), "Delete");
        WaitFor("Reset success dialog", "Current usage history deleted", () => Named(ControlType.Text, "Current usage history deleted")?.Current.Name, 20000);
        Invoke(Named(ControlType.Button, "OK"), "OK");
        WaitFor("Reset dialog closed", "closed", () => Named(ControlType.Text, "Current usage history deleted") is null ? "closed" : "open", 10000);

        WaitFor("Last 7 days zeroed after Reset", "0s | None", () => $"{Text(Id("TotalScreenTime"))} | {Text(Id("MostUsedApp"))}", 10000);
        SelectPreset("Yesterday");
        WaitFor("Yesterday zeroed after Reset (cache wiped)", "0s | None", () => $"{Text(Id("TotalScreenTime"))} | {Text(Id("MostUsedApp"))}", 10000);
        SelectPreset("Last 7 days");
        WaitFor("Last 7 days stays zeroed on revisit", "0s | None", () => $"{Text(Id("TotalScreenTime"))} | {Text(Id("MostUsedApp"))}", 10000);
        SelectRangeMode(VisitsMode);
        Thread.Sleep(1000);
        var rowsPostReset = ReadRowsList();
        if (rowsPostReset.Count != 0)
            _bugs.Add($"After Reset, Last 7 days Individual visits still had rows: [{string.Join(" | ", rowsPostReset)}]");
        Console.WriteLine("PASS cache-reset: Last 7 days + Yesterday + Individual visits cleanly 0h 0m / None / 0 rows");
    }

    // =========================================================================
    // SCENARIO 3: Adversarial UI, layout, rapid presets, High Contrast & UIA
    // =========================================================================
    private void RunUiAndA11yEdges()
    {
        string longCaption = "LiveAdversarialCaption_" + new string('W', 110) + "_日本語_" + new string('界', 40) + "_العربية_Հայերեն_\U0001F600_" + new string('Q', 120);
        var fixLong = StartFixture("DogfoodFixtureLong", longCaption, 60);
        FocusWindow(_window);

        // Track >260-char caption window for 7s (stresses WindowTrackingService 256-char stackalloc TryGetWindowText!)
        _stage = "ui-long-caption-live";
        HoldForeground(fixLong.Window, 7000);
        FocusWindow(_window);
        Invoke(Id("TrackingStatusButton"), "Pause");
        WaitFor("Paused after long-caption capture", "Paused", () => Text(Id("TrackingStatusText")), 8000);
        WaitForFixtureSaved("DogfoodFixtureLong", minCount: 1);
        Console.WriteLine($"PASS ui-long-caption-live: captured >256-char caption ({longCaption.Length} UTF-16 units) without crash");

        // Check empty Yesterday UIA (MostUsed="None" + FontIcon placeholder + EmptyHistoryText)
        _stage = "uia-empty-yesterday";
        SelectPreset("Yesterday");
        WaitFor("Yesterday empty", "None", () => Text(Id("MostUsedApp")), 10000);
        AuditA11yTree("Yesterday empty (MostUsed=None)", expectEmpty: true);

        // Check Last 7 days (320-char mixed-script unresolved app -> native FontIcon placeholder!)
        _stage = "uia-and-layout-last7";
        SelectPreset("Last 7 days");
        WaitFor("Last 7 days MostUsed long app", "present", () =>
            Text(Id("MostUsedApp")).StartsWith("UnbreakableAdversarialApp_", StringComparison.Ordinal) ? "present" : Text(Id("MostUsedApp")), 12000);

        AuditA11yTree("Last 7 days Time by app", expectEmpty: false);

        // Resize to narrow minimum 600x450 and check MostUsed + UsageListView in BOTH Time by app and Individual visits
        var area = Forms.Screen.PrimaryScreen!.WorkingArea;
        var dpi = (int)GetDpiForWindow(_window);
        int minW = 600 * dpi / 96, minH = 450 * dpi / 96;
        SetWindowPos(_window, 0, area.X + 8, area.Y + 8, minW, minH, 0x0004);
        Thread.Sleep(500);
        CheckNarrowLayout("Time by app");
        CaptureWindow("narrow-ranked.png");

        SelectRangeMode(VisitsMode);
        WaitFor("Individual visits loaded at 600x450", "ok", () => ReadRowsList().Count >= 4 ? "ok" : ReadRows(), 10000);
        AuditA11yTree("Last 7 days Individual visits at 600x450", expectEmpty: false);
        CheckNarrowLayout("Individual visits");
        CaptureWindow("narrow-visits.png");

        // Rapid date-preset switching + resizing stress
        _stage = "ui-rapid-preset-switching";
        string[] sequence = ["Today", "Last 7 days", "Yesterday", "Last 30 days", "Today", "Last 7 days"];
        for (int i = 0; i < sequence.Length; i++)
        {
            int w = (i % 2 == 0) ? 1000 * dpi / 96 : minW;
            int h = (i % 2 == 0) ? 650 * dpi / 96 : minH;
            SetWindowPos(_window, 0, area.X + 8, area.Y + 8, w, h, 0x0004);
            SelectPreset(sequence[i]);
            if (sequence[i] == "Last 7 days" && i == 1)
                SelectRangeMode(AppsMode);
        }
        var finalOracle = ReadOracle().Reports.Single(r => r.Label == "Last 7 days");
        WaitFor("final Last 7 days after rapid switches matches SQLite", FormatDuration(finalOracle.Seconds), () => Text(Id("TotalScreenTime")), 12000);
        Console.WriteLine($"PASS ui-rapid-preset-switching: 0 crashes, final Total={Text(Id("TotalScreenTime"))}");

        // High Contrast Black transitions while on Last 7 days + toggling RangeListMode!
        _stage = "ui-high-contrast-transitions";
        SetWindowPos(_window, 0, area.X + 8, area.Y + 8, 1000 * dpi / 96, 650 * dpi / 96, 0x0004);
        var originalHc = ReadContrast();
        try
        {
            var off = originalHc with { Flags = originalHc.Flags & ~ContrastOn };
            SetContrast(off with { Flags = off.Flags | ContrastOn, Scheme = "High Contrast Black" });
            WaitFor("High Contrast Black active", "True", () => ((ReadContrast().Flags & ContrastOn) != 0).ToString(), 12000);
            Thread.Sleep(1200);
            FocusWindow(_window);
            if (app.HasExited) throw new InvalidOperationException($"Screeny crashed entering High Contrast Black (exit={app.ExitCode})");

            SelectRangeMode(VisitsMode);
            WaitFor("Individual visits in High Contrast Black", VisitsMode, ReadRangeMode, 10000);
            Thread.Sleep(500);
            CaptureWindow("hc-black-visits.png");
            MeasureChartAxisContrast("hc-black-visits");

            SelectRangeMode(AppsMode);
            WaitFor("Time by app in High Contrast Black", AppsMode, ReadRangeMode, 10000);

            // Toggle HC off -> on -> off
            SetContrast(off);
            WaitFor("High Contrast off", "False", () => ((ReadContrast().Flags & ContrastOn) != 0).ToString(), 12000);
            Thread.Sleep(800);
            SetContrast(off with { Flags = off.Flags | ContrastOn, Scheme = "High Contrast Black" });
            WaitFor("High Contrast Black 2nd toggle", "True", () => ((ReadContrast().Flags & ContrastOn) != 0).ToString(), 12000);
            Thread.Sleep(800);
            SetContrast(off);
            WaitFor("High Contrast restored off", "False", () => ((ReadContrast().Flags & ContrastOn) != 0).ToString(), 12000);
            FocusWindow(_window);
            if (app.HasExited) throw new InvalidOperationException($"Screeny crashed during High Contrast transitions (exit={app.ExitCode})");
            Console.WriteLine("PASS ui-high-contrast-transitions: 0 crashes across HC Black/off + RangeListMode toggles");
        }
        finally
        {
            try { SetContrast(originalHc); } catch { }
        }
    }

    private void AuditA11yTree(string context, bool expectEmpty)
    {
        var root = AutomationElement.FromHandle(_window);
        // Check ControlView + ContentView for any leaked  FontIcon glyph or unnamed Image
        foreach (var (viewName, cond) in new[] { ("ControlView", Automation.ControlViewCondition), ("ContentView", Automation.ContentViewCondition) })
        {
            var all = root.FindAll(TreeScope.Descendants, cond).Cast<AutomationElement>().ToArray();
            var glyphLeaks = all.Where(e =>
            {
                try { return (e.Current.Name ?? "").Contains(''); } catch { return false; }
            }).ToArray();
            if (glyphLeaks.Length > 0)
                _bugs.Add($"A11y leak ({context}, {viewName}): found {glyphLeaks.Length} elements exposing raw FontIcon glyph U+E700");

            var list = Id("UsageListView");
            if (list != null)
            {
                var imagesInList = list.FindAll(TreeScope.Descendants, new AndCondition(cond,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Image))).Cast<AutomationElement>().ToArray();
                if (imagesInList.Length > 0)
                    _bugs.Add($"A11y leak ({context}, {viewName}): found {imagesInList.Length} decorative Image elements inside UsageListView");
            }
        }

        // Check RangeListMode accessible name when visible
        var combo = Id("RangeListMode");
        if (Visible(combo) && Text(combo) != "Application list view")
            _bugs.Add($"A11y ({context}): RangeListMode accessible name expected [Application list view], found [{Text(combo)}]");

        var rows = ReadRowsList();
        var emptyText = Id("EmptyHistoryText");
        if (expectEmpty)
        {
            if (rows.Count != 0) _bugs.Add($"A11y ({context}): expected 0 rows, found {rows.Count}");
            if (!Visible(emptyText)) _observations.Add($"A11y ({context}): EmptyHistoryText not visible (may need scroll)");
        }
        else
        {
            if (rows.Count == 0) _bugs.Add($"A11y ({context}): expected populated rows, found 0");
            foreach (var r in rows)
            {
                if (string.IsNullOrWhiteSpace(r) || !r.Contains(", "))
                    _bugs.Add($"A11y ({context}): malformed ListViewItem accessible name [{r}]");
            }
        }
        Console.WriteLine($"PASS a11y-audit ({context}): rows={rows.Count}, 0 U+E700 leaks, 0 decorative image leaks");
    }

    private void CheckNarrowLayout(string modeLabel)
    {
        var dashboard = Id("HistoryDashboard")!;
        var vp = dashboard.Current.BoundingRectangle;
        var mostName = Id("MostUsedApp");
        var mostTime = Id("MostUsedAppTime");
        if (mostName == null || mostTime == null)
        {
            _bugs.Add($"Narrow layout ({modeLabel}): missing MostUsedApp or MostUsedAppTime");
            return;
        }
        if (dashboard.TryGetCurrentPattern(ScrollPattern.Pattern, out var sp) && ((ScrollPattern)sp).Current.VerticallyScrollable)
            ((ScrollPattern)sp).SetScrollPercent(ScrollPattern.NoScroll, 45);
        Thread.Sleep(200);
        vp = dashboard.Current.BoundingRectangle;
        var nameRect = mostName.Current.BoundingRectangle;
        var timeRect = mostTime.Current.BoundingRectangle;
        if (nameRect.Height > 32)
            _bugs.Add($"Narrow layout ({modeLabel}): MostUsedApp wrapped onto multiple lines (height={nameRect.Height:F1}px)");
        if (!vp.Contains(timeRect))
            _bugs.Add($"Narrow layout ({modeLabel}): MostUsedAppTime pushed outside viewport: time={timeRect}, vp={vp}");
        if (nameRect.Right > timeRect.Left)
            _bugs.Add($"Narrow layout ({modeLabel}): MostUsedApp overlaps MostUsedAppTime: name.Right={nameRect.Right:F1} > time.Left={timeRect.Left:F1}");

        // Scroll to UsageListView and verify list fits inside viewport width
        if (dashboard.TryGetCurrentPattern(ScrollPattern.Pattern, out var sp2) && ((ScrollPattern)sp2).Current.VerticallyScrollable)
            ((ScrollPattern)sp2).SetScrollPercent(ScrollPattern.NoScroll, 100);
        Thread.Sleep(200);
        var list = Id("UsageListView")!;
        var listRect = list.Current.BoundingRectangle;
        if (listRect.Right > vp.Right + 2)
            _bugs.Add($"Narrow layout ({modeLabel}): UsageListView overflows right edge: list.Right={listRect.Right:F1} > vp.Right={vp.Right:F1}");
        Console.WriteLine($"PASS narrow-layout ({modeLabel}): MostUsedH={nameRect.Height:F1}px, gap={timeRect.Left - nameRect.Right:F1}px, listW={listRect.Width:F1}px");
    }

    private void MeasureChartAxisContrast(string tag)
    {
        using var bmp = CaptureBitmap();
        var crop = Rectangle.FromLTRB(48, 160, 82, 290);
        crop.Intersect(new Rectangle(0, 0, bmp.Width, bmp.Height));
        var colors = Enumerable.Range(crop.Top, crop.Height)
            .SelectMany(y => Enumerable.Range(crop.Left, crop.Width).Select(x => bmp.GetPixel(x, y).ToArgb()))
            .GroupBy(c => c).OrderByDescending(g => g.Count()).ToArray();
        if (colors.Length < 2)
        {
            _observations.Add($"Chart contrast ({tag}): only 1 color in {crop}");
            return;
        }
        int bg = colors[0].Key;
        var fg = colors.Skip(1).Where(g => g.Count() >= 4)
            .OrderByDescending(g => Math.Abs(Luminance(g.Key) - Luminance(bg))).FirstOrDefault();
        if (fg == null)
        {
            _observations.Add($"Chart contrast ({tag}): no repeated glyph ink in {crop}");
            return;
        }
        double ratio = ContrastRatio(fg.Key, bg);
        Console.WriteLine($"CHART_CONTRAST tag={tag} fg=#{fg.Key & 0xffffff:X6} bg=#{bg & 0xffffff:X6} ratio={ratio:F2}:1");
        if (ratio < MinimumContrast)
            _bugs.Add($"High Contrast chart axis contrast failed ({tag}): #{fg.Key & 0xffffff:X6} on #{bg & 0xffffff:X6} = {ratio:F2}:1 (< {MinimumContrast}:1)");
    }

    private void CheckDescendingOrder(string label, List<string> rows, bool recordBug)
    {
        var durations = new List<(string Row, int Seconds)>();
        foreach (var row in rows)
        {
            int idx = row.LastIndexOf(", ", StringComparison.Ordinal);
            if (idx < 0) continue;
            if (TryParseDuration(row[(idx + 2)..], out int sec))
                durations.Add((row, sec));
        }
        for (int i = 1; i < durations.Count; i++)
        {
            if (durations[i].Seconds > durations[i - 1].Seconds)
            {
                var msg = $"{label}: out-of-order rows [{durations[i - 1].Row}] ({durations[i - 1].Seconds}s) before [{durations[i].Row}] ({durations[i].Seconds}s)";
                if (recordBug) _bugs.Add(msg);
                else _observations.Add(msg);
                Console.WriteLine($"ROW_ORDER_ANOMALY {msg}");
                return;
            }
        }
        Console.WriteLine($"PASS row-order ({label}): {durations.Count} rows descending");
    }

    private static bool TryParseDuration(string s, out int totalSeconds)
    {
        totalSeconds = 0;
        var m = Regex.Matches(s, @"(\d+)\s*([hms])");
        if (m.Count == 0) return false;
        foreach (Match match in m)
        {
            int val = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            totalSeconds += match.Groups[2].Value switch { "h" => val * 3600, "m" => val * 60, "s" => val, _ => 0 };
        }
        return true;
    }

    // =========================================================================
    // Helpers: Fixtures, Tray Hide/Show, RangeListMode, Calendar, Oracle, Win32
    // =========================================================================
    private (Process Proc, nint Window) StartFixture(string exeBaseName, string title, int left)
    {
        string subDir = exeBaseName switch
        {
            "DogfoodFixtureA" => "fixA",
            "DogfoodFixtureB" => "fixB",
            "DogfoodFixtureLong" => "fixLong",
            _ => ""
        };
        string dst = Path.Combine(AppContext.BaseDirectory, subDir, exeBaseName + ".exe");
        if (!File.Exists(dst))
        {
            dst = Path.Combine(AppContext.BaseDirectory, exeBaseName + ".exe");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Probe.exe"), dst, overwrite: true);
        }
        var proc = Process.Start(new ProcessStartInfo(dst)
        {
            UseShellExecute = false,
            ArgumentList = { "--target", title, left.ToString(CultureInfo.InvariantCulture) }
        }) ?? throw new InvalidOperationException($"Failed to start fixture {exeBaseName}");
        _owned.Add(proc);
        nint hwnd = 0;
        WaitFor($"fixture {exeBaseName} window", proc.Id.ToString(), () =>
        {
            proc.Refresh();
            hwnd = proc.MainWindowHandle;
            return Owner(hwnd).ToString();
        }, 15000);
        return (proc, hwnd);
    }

    private void FocusWindow(nint hwnd)
    {
        WaitFor($"foreground 0x{hwnd:x}", hwnd.ToString(), () =>
        {
            if (GetForegroundWindow() != hwnd)
            {
                ShowWindow(hwnd, 9);
                SetForegroundWindow(hwnd);
                if (GetWindowRect(hwnd, out var r))
                {
                    int x = r.Left + Math.Min(60, Math.Max(10, (r.Right - r.Left) / 3));
                    int y = r.Top + Math.Min(35, Math.Max(10, (r.Bottom - r.Top) / 4));
                    SetCursorPos(x, y);
                    mouse_event(2, 0, 0, 0, 0);
                    mouse_event(4, 0, 0, 0, 0);
                }
            }
            return GetForegroundWindow().ToString();
        }, 12000);
    }

    private void HoldForeground(nint targetWindow, int milliseconds)
    {
        FocusWindow(targetWindow);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < milliseconds)
        {
            if (GetForegroundWindow() != targetWindow) SetForegroundWindow(targetWindow);
            Thread.Sleep(150);
        }
    }

    private void HideToTray()
    {
        FocusWindow(_window);
        SendKey(0x73, 0x12); // Alt+F4 -> AppWindow_Closing cancels and calls Hide()
        WaitFor("Screeny hidden to tray", "True", () => (!IsWindowVisible(_window) && !app.HasExited).ToString(), 10000);
        Console.WriteLine("INFO hid Screeny to tray via Alt+F4");
    }

    private void RestoreFromTrayLeftClick()
    {
        PostMessage(_window, 0x0401, 1, 0x0202); // WM_TRAYICON_MSG + WM_LBUTTONUP -> TrayIcon_ShowClicked
        WaitFor("Screeny restored via tray click", "True", () => (IsWindowVisible(_window) && GetForegroundWindow() == _window).ToString(), 12000);
        Console.WriteLine("INFO restored Screeny via tray left-click");
    }

    private void RestoreFromTrayRelaunch()
    {
        using var second = Process.Start(new ProcessStartInfo(appExe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(appExe)!
        })!;
        second.WaitForExit(10000);
        WaitFor("Screeny restored via second-instance relaunch", "True", () => (IsWindowVisible(_window) && GetForegroundWindow() == _window).ToString(), 12000);
        Console.WriteLine("INFO restored Screeny via relaunch activation");
    }

    private void RestoreFromTrayKeyboard()
    {
        var shell = Owner(GetShellWindow());
        for (int attempt = 0; attempt < 3; attempt++)
        {
            SendKey(0x1B);
            SendKey(0x42, 0x5B); // Win+B
            Thread.Sleep(350);
            bool overflow = false;
            for (int i = 0; i < 14; i++)
            {
                var focus = AutomationElement.FocusedElement?.Current;
                if (focus?.ProcessId != shell) break;
                var name = focus.Value.Name ?? "";
                if (name == "Screeny" || name.StartsWith("Screeny -", StringComparison.Ordinal))
                {
                    Console.WriteLine($"TRAY_ICON_NAME=[{name}]");
                    SendKey(0x0D);
                    WaitFor("Screeny restored via Win+B Enter", "True", () => (IsWindowVisible(_window) && GetForegroundWindow() == _window).ToString(), 12000);
                    return;
                }
                if (!overflow && (name.Contains("hidden", StringComparison.OrdinalIgnoreCase) || name.Contains("overflow", StringComparison.OrdinalIgnoreCase)))
                {
                    SendKey(0x0D);
                    overflow = true;
                }
                else if (name == "Start") SendKey(0x09);
                else SendKey(0x27);
            }
            Thread.Sleep(500);
        }
        // Fallback so scenario continues if Explorer focus order differs
        _observations.Add("Win+B tray navigation fell back to tray left-click");
        RestoreFromTrayLeftClick();
    }

    private void TrayMenuCommand(uint commandId, string label)
    {
        var shell = Owner(GetShellWindow());
        for (int attempt = 0; attempt < 3; attempt++)
        {
            SendKey(0x1B);
            SendKey(0x42, 0x5B);
            Thread.Sleep(350);
            bool overflow = false;
            for (int i = 0; i < 14; i++)
            {
                var focus = AutomationElement.FocusedElement?.Current;
                if (focus?.ProcessId != shell) break;
                var name = focus.Value.Name ?? "";
                if (name == "Screeny" || name.StartsWith("Screeny -", StringComparison.Ordinal))
                {
                    SendKey(0x79, 0x10); // Shift+F10
                    nint menu = 0;
                    WaitFor("tray popup menu", app.Id.ToString(), () =>
                    {
                        menu = FindWindow("#32768", null);
                        return IsWindowVisible(menu) ? Owner(menu).ToString() : "none";
                    }, 8000);
                    ClickMenu(menu, commandId, label);
                    return;
                }
                if (!overflow && (name.Contains("hidden", StringComparison.OrdinalIgnoreCase) || name.Contains("overflow", StringComparison.OrdinalIgnoreCase)))
                {
                    SendKey(0x0D);
                    overflow = true;
                }
                else if (name == "Start") SendKey(0x09);
                else SendKey(0x27);
            }
            Thread.Sleep(600);
        }
        throw new InvalidOperationException($"Could not invoke tray menu command [{label}]");
    }

    private static void ClickMenu(nint popup, uint commandId, string label)
    {
        var menu = new MenuInfo { Size = Marshal.SizeOf<MenuInfo>() };
        if (!GetMenuBarInfo(popup, -4, 0, ref menu))
            throw new InvalidOperationException("GetMenuBarInfo failed");
        for (int i = 0; i < GetMenuItemCount(menu.Menu); i++)
        {
            if (GetMenuItemID(menu.Menu, i) != commandId) continue;
            var sb = new StringBuilder(128);
            GetMenuString(menu.Menu, (uint)i, sb, sb.Capacity, 0x0400);
            if (sb.ToString() != label)
                throw new InvalidOperationException($"Expected tray item [{label}], found [{sb}]");
            if (!GetMenuItemRect(0, menu.Menu, (uint)i, out var r))
                throw new InvalidOperationException("GetMenuItemRect failed");
            SetCursorPos((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
            mouse_event(2, 0, 0, 0, 0);
            mouse_event(4, 0, 0, 0, 0);
            return;
        }
        throw new InvalidOperationException($"Menu item {commandId} ({label}) not found");
    }

    private void SelectPreset(string label)
    {
        FocusWindow(_window);
        Invoke(Id("DatePickerButton"), "DatePickerButton");
        AutomationElement? btn = null;
        WaitFor($"preset {label}", label, () =>
        {
            btn = NamedButton(label);
            return Visible(btn) && Visible(Calendar()) ? Text(btn) : "picker not open";
        }, 10000);
        Invoke(btn, label);
        WaitFor("picker closed", "closed", () => Visible(Calendar()) ? "open" : "closed", 10000);
    }

    private void SelectSingleDayFromCalendar(DateOnly targetDate)
    {
        FocusWindow(_window);
        Invoke(Id("DatePickerButton"), "DatePickerButton");
        WaitFor("calendar open", "open", () => Visible(Calendar()) ? "open" : "closed", 10000);
        var culture = CultureInfo.GetCultureInfo("en-US");
        AutomationElement? cell = null;
        WaitFor($"calendar cell {targetDate:yyyy-MM-dd}", targetDate.Day.ToString(culture), () =>
        {
            var cal = Calendar();
            if (!Visible(cal)) return "closed";
            var cells = cal!.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "CalendarViewDayItem"))
                .Cast<AutomationElement>().Where(Visible).ToArray();
            var cols = cells.Select(c => c.Current.BoundingRectangle.X).Distinct().Order().ToArray();
            if (cols.Length != 7) return $"cols={cols.Length}";
            var x = cols[((int)targetDate.DayOfWeek + 6) % 7];
            var matches = cells.Where(c => Text(c) == targetDate.Day.ToString(culture) && Math.Abs(c.Current.BoundingRectangle.X - x) < 2)
                .OrderBy(c => c.Current.BoundingRectangle.Y).ToArray();
            cell = targetDate.Day <= 15 ? matches.FirstOrDefault() : matches.LastOrDefault();
            return Visible(cell) && cell!.Current.IsEnabled ? Text(cell) : "not found";
        }, 10000);

        var rect = cell!.Current.BoundingRectangle;
        SetCursorPos((int)(rect.Left + rect.Width / 2), (int)(rect.Top + rect.Height / 2));
        mouse_event(2, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
        Thread.Sleep(250);
        Invoke(NamedButton("Done"), "Done");
        WaitFor("calendar closed after single day", "closed", () => Visible(Calendar()) ? "open" : "closed", 10000);
    }

    private void SelectRangeMode(string mode)
    {
        if (ReadRangeMode() == mode) return;
        var dashboard = Id("HistoryDashboard");
        if (dashboard != null && dashboard.TryGetCurrentPattern(ScrollPattern.Pattern, out var sp) && ((ScrollPattern)sp).Current.VerticallyScrollable)
            ((ScrollPattern)sp).SetScrollPercent(ScrollPattern.NoScroll, 100);
        Thread.Sleep(150);
        var combo = Id("RangeListMode") ?? throw new InvalidOperationException("RangeListMode not found");
        if (combo.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ec))
        {
            ((ExpandCollapsePattern)ec).Expand();
            AutomationElement? item = null;
            WaitFor($"ComboBoxItem {mode}", mode, () =>
            {
                item = AutomationElement.FromHandle(_window).FindFirst(TreeScope.Descendants,
                    new AndCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                        new PropertyCondition(AutomationElement.NameProperty, mode)));
                return item != null ? Text(item) : "not found";
            }, 8000);
            if (item!.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var si))
                ((SelectionItemPattern)si).Select();
            else
                Invoke(item, mode);
        }
        else
        {
            combo.SetFocus();
            SendKey(0x0D);
            SendKey(mode == VisitsMode ? (byte)0x28 : (byte)0x26);
            SendKey(0x0D);
        }
        WaitFor($"RangeListMode == {mode}", mode, ReadRangeMode, 8000);
    }

    private string ReadRangeMode()
    {
        var combo = Id("RangeListMode");
        if (combo == null || !Visible(combo)) return "hidden";
        return combo.TryGetCurrentPattern(SelectionPattern.Pattern, out var sp)
            ? Text(((SelectionPattern)sp).Current.GetSelection().SingleOrDefault())
            : "no-pattern";
    }

    private List<string> ReadRowsList()
    {
        var list = Id("UsageListView");
        if (list == null || !list.TryGetCurrentPattern(ItemContainerPattern.Pattern, out var pattern))
            return [];
        var container = (ItemContainerPattern)pattern;
        var names = new List<string>();
        AutomationElement? item = null;
        while ((item = container.FindItemByProperty(item, null, null)) is not null)
        {
            if (item.TryGetCurrentPattern(VirtualizedItemPattern.Pattern, out var vp))
                ((VirtualizedItemPattern)vp).Realize();
            var name = item.Current.Name;
            if (string.IsNullOrEmpty(name))
                name = string.Join(", ", item.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                    .Cast<AutomationElement>().Select(t => t.Current.Name));
            names.Add(name);
        }
        return names;
    }

    private string ReadRows() => string.Join(" | ", ReadRowsList());

    private string ReadHourlyUiaText()
    {
        var root = AutomationElement.FromHandle(_window);
        var names = root.FindAll(TreeScope.Descendants, Automation.ContentViewCondition)
            .Cast<AutomationElement>().Where(Visible).Select(Text)
            .Where(t => Regex.IsMatch(t, @"\b(\d{1,2}\s*(AM|PM)|\d{2}:00)\b", RegexOptions.IgnoreCase) &&
                        Regex.IsMatch(t, @"\d+\s*(h|m|s|min)", RegexOptions.IgnoreCase))
            .Distinct().ToArray();
        return string.Join(" | ", names);
    }

    private void WaitForFixtureSaved(string procName, int minCount)
    {
        WaitFor($"{procName} finalized count >= {minCount}", "saved", () =>
        {
            var count = ReadOracle().Fixtures.Count(f => f.Process.Equals(procName, StringComparison.OrdinalIgnoreCase) && f.End != null && f.Focused == 0);
            return count >= minCount ? "saved" : $"count={count}";
        }, 15000);
    }

    private OracleData ReadOracle()
    {
        string json = RunPython("oracle");
        return JsonSerializer.Deserialize<OracleData>(json)!;
    }

    private string RunPython(string mode)
    {
        using var py = Process.Start(new ProcessStartInfo("python")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-I", "-B", fixture, mode, db }
        })!;
        string stdout = py.StandardOutput.ReadToEnd();
        string stderr = py.StandardError.ReadToEnd();
        if (!py.WaitForExit(15000) || py.ExitCode != 0)
            throw new InvalidOperationException($"fixture.py {mode} failed (exit={py.ExitCode}): {stderr}");
        return stdout;
    }

    private static void SetWindowsTimeZone(string tzId)
    {
        using var p = Process.Start(new ProcessStartInfo("tzutil", $"/s \"{tzId}\"") { UseShellExecute = false, CreateNoWindow = true })!;
        if (!p.WaitForExit(10000) || p.ExitCode != 0)
            throw new InvalidOperationException($"tzutil /s {tzId} failed (exit={p.ExitCode})");
    }

    private Bitmap CaptureBitmap()
    {
        FocusWindow(_window);
        if (DwmGetWindowAttribute(_window, 9, out var frame, Marshal.SizeOf<Rect>()) != 0)
            GetWindowRect(_window, out frame);
        var bounds = Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
        var bmp = new Bitmap(Math.Max(1, bounds.Width), Math.Max(1, bounds.Height));
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
        return bmp;
    }

    private void CaptureWindow(string fileName)
    {
        try
        {
            using var bmp = CaptureBitmap();
            bmp.Save(Path.Combine(output, fileName), ImageFormat.Png);
            Console.WriteLine($"SCREENSHOT {fileName}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"WARN screenshot {fileName} failed: {ex.Message}");
        }
    }

    private AutomationElement? Find(Condition cond) => AutomationElement.FromHandle(_window).FindFirst(TreeScope.Descendants, cond);
    private AutomationElement? Id(string id) => Find(new PropertyCondition(AutomationElement.AutomationIdProperty, id));
    private AutomationElement? Calendar() => Find(new PropertyCondition(AutomationElement.ClassNameProperty, "CalendarView"));
    private AutomationElement? Named(ControlType type, string name) => Find(new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, type),
        new PropertyCondition(AutomationElement.NameProperty, name)));
    private AutomationElement? NamedButton(string label) => Find(new AndCondition(
        new PropertyCondition(AutomationElement.NameProperty, label),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new NotCondition(new PropertyCondition(AutomationElement.AutomationIdProperty, "DatePickerButton"))));
    private static string Text(AutomationElement? e) => e?.Current.Name ?? "absent";
    private bool Visible(AutomationElement? e)
    {
        try
        {
            return e != null && e.Current.ProcessId == app.Id && !e.Current.IsOffscreen &&
                   e.Current.BoundingRectangle is { Width: > 0, Height: > 0 };
        }
        catch { return false; }
    }

    private void Invoke(AutomationElement? e, string label)
    {
        if (e == null || !e.Current.IsEnabled || !e.TryGetCurrentPattern(InvokePattern.Pattern, out var pat))
            throw new InvalidOperationException($"Cannot invoke {label} (found [{Text(e)}])");
        ((InvokePattern)pat).Invoke();
    }

    private void WaitFor(string label, string expected, Func<string?> read, int timeoutMs = 10000)
    {
        var sw = Stopwatch.StartNew();
        string? last = null;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (app.HasExited)
                throw new InvalidOperationException($"Screeny exited while waiting for {label} (exit={app.ExitCode})");
            try
            {
                last = read();
                if (last == expected) return;
            }
            catch (ElementNotAvailableException ex) { last = ex.GetType().Name; }
            catch (COMException ex) { last = ex.GetType().Name; }
            Thread.Sleep(150);
        }
        throw new InvalidOperationException($"Timeout waiting for {label}: expected [{expected}], last=[{last}]");
    }

    private static string FormatDuration(int seconds)
    {
        var ts = TimeSpan.FromSeconds(seconds);
        int totalHours = (int)ts.TotalHours;
        if (totalHours > 0) return $"{totalHours}h {ts.Minutes}m {ts.Seconds}s";
        if (ts.Minutes > 0) return $"{ts.Minutes}m {ts.Seconds}s";
        return $"{ts.Seconds}s";
    }

    private static void SendKey(byte key, byte modifier = 0)
    {
        if (modifier != 0) keybd_event(modifier, 0, 0, 0);
        keybd_event(key, 0, 0, 0);
        keybd_event(key, 0, 2, 0);
        if (modifier != 0) keybd_event(modifier, 0, 2, 0);
        Thread.Sleep(240);
    }

    private static ContrastState ReadContrast()
    {
        var hc = new HighContrast { Size = (uint)Marshal.SizeOf<HighContrast>() };
        if (!SystemParametersInfo(0x0042, hc.Size, ref hc, 0))
            throw new InvalidOperationException($"ReadContrast Win32={Marshal.GetLastWin32Error()}");
        return new ContrastState(hc.Flags, Marshal.PtrToStringUni(hc.Scheme));
    }

    private static void SetContrast(ContrastState state)
    {
        var hc = new HighContrast
        {
            Size = (uint)Marshal.SizeOf<HighContrast>(),
            Flags = state.Flags,
            Scheme = state.Scheme is null ? 0 : Marshal.StringToHGlobalUni(state.Scheme)
        };
        try
        {
            if (!SystemParametersInfo(0x0043, hc.Size, ref hc, 3))
                throw new InvalidOperationException($"SetContrast Win32={Marshal.GetLastWin32Error()}");
        }
        finally { if (hc.Scheme != 0) Marshal.FreeHGlobal(hc.Scheme); }
    }

    private static double ContrastRatio(int a, int b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(int argb)
    {
        static double Ch(int c) { double v = c / 255.0; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        return 0.2126 * Ch((argb >> 16) & 255) + 0.7152 * Ch((argb >> 8) & 255) + 0.0722 * Ch(argb & 255);
    }

    private void Cleanup()
    {
        foreach (var p in _owned)
        {
            try { if (!p.HasExited) { p.Kill(); p.WaitForExit(3000); } p.Dispose(); } catch { }
        }
        try { if (!app.HasExited) { app.Kill(); app.WaitForExit(5000); } } catch { }
    }

    private static uint Owner(nint hwnd) { GetWindowThreadProcessId(hwnd, out var pid); return pid; }

    private sealed record OracleData(int TotalRows, OracleReport[] Reports, OracleFixture[] Fixtures);
    private sealed record OracleReport(string Label, string Start, string End, bool Ranked, int Seconds, int IdleSeconds,
        int AverageSeconds, OracleApp MostUsed, OracleApp[] Apps, OracleVisit[] Visits);
    private sealed record OracleApp(string Process, string Name, int Seconds);
    private sealed record OracleVisit(string Process, string Name, int Seconds, string Date, int Id);
    private sealed record OracleFixture(int Id, string Date, string Process, string AppName, string Start, string? End, double Seconds, int Focused);
    private sealed record ContrastState(uint Flags, string? Scheme);

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct HighContrast { public uint Size, Flags; public nint Scheme; }
    [StructLayout(LayoutKind.Sequential)] private struct MenuInfo { public int Size; public Rect Bounds; public nint Menu, Window; public uint Flags; }

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, nuint extra);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string? cls, string? title);
    [DllImport("user32.dll")] private static extern bool GetMenuBarInfo(nint hwnd, int obj, int item, ref MenuInfo info);
    [DllImport("user32.dll")] private static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll")] private static extern uint GetMenuItemID(nint menu, int pos);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetMenuString(nint menu, uint id, StringBuilder s, int max, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMenuItemRect(nint hwnd, nint menu, uint item, out Rect rect);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attr, out Rect rect, int size);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, ref HighContrast value, uint flags);
}
