using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Ledger.Tests;

[TestClass]
public sealed class ReportEngineParityTests : LedgerFixture
{
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeZoneInfo Tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

    [TestMethod]
    public void RangeAndDailyReport_ColdAndWarm_MatchLegacyMaterializedPipelineBitForBit()
    {
        var day1 = new DateTime(2026, 5, 18);
        var day2 = new DateTime(2026, 5, 19); // Empty gap day
        var day3 = new DateTime(2026, 5, 20);
        var day4 = new DateTime(2026, 5, 21);
        var now = day4.AddDays(1);
        var offset = TimeSpan.FromHours(-4);

        using var db = OpenDatabase();

        // Day 1: out-of-order rows with mixed casing/suffixes, generic app name, idle, ignored, and overlaps.
        var d1Late = MakeSlice("Code (x64)", "VS Code 64", day1.AddHours(11), 40, offset);
        var d1Early = MakeSlice("code", "Visual Studio Code", day1.AddHours(9), 30, offset);
        var d1Overlap = MakeSlice("Code", "Visual Studio Code", day1.AddHours(9).AddSeconds(15), 30, offset);
        var d1Idle = MakeSlice("Idle / Away", "Idle / Away", day1.AddHours(12), 120, offset);
        var d1Ignored = MakeSlice("dwm", "Desktop Window Manager", day1.AddHours(13), 60, offset);
        var d1Generic = MakeSlice("cmd", "Microsoft® Windows® Operating System", day1.AddHours(14), 25, offset);
        foreach (var s in new[] { d1Late, d1Early, d1Overlap, d1Idle, d1Ignored, d1Generic })
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(s));

        // Day 3: legacy space-separated timestamps, NULL app_name, unfinished open row, legacy focused-finished row.
        using (var conn = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused) VALUES
                ('2026-05-20', 'notepad', NULL, '2026-05-20 10:00:00', '2026-05-20 10:01:00', 60000, 0),
                ('2026-05-20', 'legacy-focused', 'Legacy Focused', '2026-05-20T11:00:00', '2026-05-20T11:00:45', 45000, 1),
                ('2026-05-20', 'legacy-open', 'Legacy Open', '2026-05-20T12:00:00', NULL, 90000, 1),
                ('2026-05-20', 'short-app', 'Short', '2026-05-20T13:00:00-04:00', '2026-05-20T13:00:03-04:00', 3000, 0);
                """;
            cmd.ExecuteNonQuery();
        }

        // Day 4: saved + pending (duplicate & already-saved & fresh) + unrepresented live visit with WindowHandle.
        var d4Saved = MakeSlice("msedge", "Microsoft Edge", day4.AddHours(8), 50, offset);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(d4Saved));
        var d4PendingNew = MakeSlice("msedge", "Microsoft Edge", day4.AddHours(9), 35, offset);
        var d3PendingNew = MakeSlice("slack", "Slack", day3.AddHours(15), 20, offset);
        var pending = new[] { d4Saved, d4PendingNew, d4PendingNew, d3PendingNew };

        UsageReportSnapshot MakeSnap(UsageReportEvidence? ev) => new(
            pending,
            new UsageReportSnapshot.LiveVisit(
                new AppUsageRecord
                {
                    ProcessName = "msedge",
                    ApplicationName = "Microsoft Edge",
                    WindowTitle = "Live Tab",
                    WindowHandle = (IntPtr)99,
                    ProcessId = 4321,
                    Date = day4,
                    StartTime = day4.AddHours(10),
                    IsFocused = true,
                    _accumulatedDuration = TimeSpan.FromSeconds(18)
                },
                new TaskCompletionSource<UsageSlice?>().Task),
            ev);

        // Compare Range: Legacy vs Cold vs Warm (with evidence observation).
        var evLegacy = new UsageReportEvidence([d4Saved.StorageKey], [d4Saved.StorageKey, d4PendingNew.StorageKey]);
        var legacyRows = db.GetDashboardRecordsWithLive(day1, day4, MakeSnap(evLegacy))!;
        var legacyUsage = DashboardUsage.Calculate(legacyRows, day1, day4, now);
        var legacyListed = DashboardUsage.ListedApps(legacyUsage.Visits).ToArray();
        var legacyMost = DashboardUsage.RankApps(legacyUsage.ActiveVisits).FirstOrDefault();
        var legacyDaily = ChartHelper.CalculateDailyHours(legacyUsage.ActiveVisits, day1, 4, now);

        for (int pass = 0; pass < 2; pass++)
        {
            var evNew = new UsageReportEvidence([d4Saved.StorageKey], [d4Saved.StorageKey, d4PendingNew.StorageKey]);
            var report = db.GetRangeReportWithLive(day1, day4, MakeSnap(evNew), now)!;
            AssertRangeParity(legacyUsage, legacyListed, legacyMost, legacyDaily, report);
            Assert.IsTrue(evNew.Committed.SetEquals(evLegacy.Committed));
            Assert.AreEqual(evLegacy.HasMissing, evNew.HasMissing);
            Assert.AreEqual((IntPtr)99, report.MostUsed.Record.WindowHandle);
            Assert.AreEqual(4321, report.MostUsed.Record.ProcessId);
        }

        // Compare Daily (Cold & Warm) on both finalized Day 1 and live+pending Day 4.
        foreach (var targetDay in new[] { day1, day2, day3, day4 })
        {
            var legacyHourly = new List<AppUsageRecord>();
            var evLegD = new UsageReportEvidence([d4Saved.StorageKey]);
            var legDetail = db.GetDetailRecordsWithLive(targetDay, MakeSnap(evLegD), legacyHourly, requireHistory: true)!;
            var legUsageD = DashboardUsage.Calculate(legacyHourly, targetDay, targetDay, now);
            var legListedD = DashboardUsage.ListedApps(legUsageD.Visits).ToArray();
            var legMostD = DashboardUsage.RankApps(legUsageD.ActiveVisits).FirstOrDefault();
            var legHoursD = ChartHelper.CalculateHourlyHours(legUsageD.ActiveVisits, Eastern, now, out var legHasD);

            for (int pass = 0; pass < 2; pass++)
            {
                var evNewD = new UsageReportEvidence([d4Saved.StorageKey]);
                var rep = db.GetDailyReportWithLive(targetDay, MakeSnap(evNewD), now, Eastern, requireHistory: true)!;
                AssertDailyParity(legUsageD, legListedD, legMostD, legHoursD, legHasD, legDetail, rep);
                Assert.AreEqual(evLegD.ListedOpenVisit, evNewD.ListedOpenVisit);
                Assert.IsTrue(evNewD.Committed.SetEquals(evLegD.Committed));
            }
        }
    }

    [TestMethod]
    public async Task FinalizedDayCache_SaveSliceAndWriterDrain_InvalidatesOnlyAffectedDay()
    {
        var day1 = new DateTime(2026, 6, 1);
        var day2 = new DateTime(2026, 6, 2);
        var day3 = new DateTime(2026, 6, 3);
        var now = day3.AddDays(1);
        var snap = new UsageReportSnapshot([], null, null);

        using var db = OpenDatabase();
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(MakeSlice("appA", "App A", day1.AddHours(9), 60, TimeSpan.Zero)));
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(MakeSlice("appB", "App B", day2.AddHours(9), 120, TimeSpan.Zero)));
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(MakeSlice("appC", "App C", day3.AddHours(9), 180, TimeSpan.Zero)));

        // Prime warm cache.
        var initial = db.GetRangeReportWithLive(day1, day3, snap, now)!;
        Assert.AreEqual(TimeSpan.FromSeconds(360), initial.Summary.Total);
        Assert.AreEqual(TimeSpan.FromSeconds(120), db.GetDailyReportWithLive(day2, snap, now, TimeZoneInfo.Utc, requireHistory: true)!.Summary.Total);

        // Save new slice on day2 (plus duplicate replay).
        var added = MakeSlice("appB", "App B", day2.AddHours(11), 90, TimeSpan.Zero);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(added));
        Assert.AreEqual(PersistenceResult.DuplicateIgnored, db.SaveSliceWithResult(added));

        var afterDirect = db.GetRangeReportWithLive(day1, day3, snap, now)!;
        Assert.AreEqual(TimeSpan.FromSeconds(450), afterDirect.Summary.Total);
        Assert.AreEqual(210.0 / 3600.0, afterDirect.DailyHours![1], 1e-9);
        Assert.AreEqual(TimeSpan.FromSeconds(210), db.GetDailyReportWithLive(day2, snap, now, TimeZoneInfo.Utc, requireHistory: true)!.Summary.Total);

        // Save via UsageSliceWriter on day3 and verify invalidation after drain.
        var writer = new UsageSliceWriter(db, (_, _, _) => { });
        try
        {
            writer.Enqueue(MakeSlice("appC", "App C", day3.AddHours(14), 30, TimeSpan.Zero));
            Assert.IsTrue(await writer.WaitForDrainAsync());
        }
        finally
        {
            writer.Stop();
        }

        var afterDrain = db.GetRangeReportWithLive(day1, day3, snap, now)!;
        Assert.AreEqual(TimeSpan.FromSeconds(480), afterDrain.Summary.Total);
        Assert.AreEqual(210.0 / 3600.0, afterDrain.DailyHours![2], 1e-9);
    }

    [TestMethod]
    public void FinalizedDayCache_ExternalDatabaseMutation_InvalidatesViaDataVersion()
    {
        var day = new DateTime(2026, 6, 10);
        var now = day.AddDays(2);
        var snap = new UsageReportSnapshot([], null, null);

        using var db = OpenDatabase();
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(MakeSlice("editor", "Editor", day.AddHours(9), 60, TimeSpan.Zero)));

        // Prime both range and daily warm caches.
        Assert.AreEqual(TimeSpan.FromSeconds(60), db.GetRangeReportWithLive(day, day, snap, now)!.Summary.Total);
        Assert.AreEqual(TimeSpan.FromSeconds(60), db.GetDailyReportWithLive(day, snap, now, TimeZoneInfo.Utc, requireHistory: true)!.Summary.Total);

        using var external = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadWrite;Pooling=False");
        external.Open();

        // 1. External INSERT
        using (var cmd = external.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused)
                VALUES ('2026-06-10', 'browser', 'Browser', '2026-06-10T10:00:00Z', '2026-06-10T10:02:00Z', 120000, 0);
                """;
            cmd.ExecuteNonQuery();
        }
        Assert.AreEqual(TimeSpan.FromSeconds(180), db.GetRangeReportWithLive(day, day, snap, now)!.Summary.Total);
        Assert.AreEqual(TimeSpan.FromSeconds(180), db.GetDailyReportWithLive(day, snap, now, TimeZoneInfo.Utc, requireHistory: true)!.Summary.Total);

        // 2. External UPDATE
        using (var cmd = external.CreateCommand())
        {
            cmd.CommandText = "UPDATE app_usage SET duration = 30000 WHERE process_name = 'editor';";
            cmd.ExecuteNonQuery();
        }
        Assert.AreEqual(TimeSpan.FromSeconds(150), db.GetRangeReportWithLive(day, day, snap, now)!.Summary.Total);

        // 3. External DELETE
        using (var cmd = external.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM app_usage WHERE process_name = 'browser';";
            cmd.ExecuteNonQuery();
        }
        var finalRange = db.GetRangeReportWithLive(day, day, snap, now)!;
        Assert.AreEqual(TimeSpan.FromSeconds(30), finalRange.Summary.Total);
        Assert.HasCount(1, finalRange.ListedApps);
        Assert.AreEqual("editor", finalRange.MostUsed.ProcessName);
    }

    [TestMethod]
    public void FinalizedDayCache_ResetAndRebuild_ClearsStaleSummariesAndRecoversCleanly()
    {
        var day = new DateTime(2026, 6, 15);
        var now = day.AddDays(1);
        var snap = new UsageReportSnapshot([], null, null);

        using var db = OpenDatabase();
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(MakeSlice("editor", "Editor", day.AddHours(9), 100, TimeSpan.Zero)));
        Assert.AreEqual(TimeSpan.FromSeconds(100), db.GetRangeReportWithLive(day, day, snap, now)!.Summary.Total);
        Assert.AreEqual(TimeSpan.FromSeconds(100), db.GetDailyReportWithLive(day, snap, now, TimeZoneInfo.Utc, requireHistory: true)!.Summary.Total);

        var writer = new UsageSliceWriter(db, (_, _, _) => { });
        try
        {
            Assert.IsTrue(writer.Reset());
        }
        finally
        {
            writer.Stop();
        }

        var emptyRange = db.GetRangeReportWithLive(day, day, snap, now)!;
        Assert.AreEqual(TimeSpan.Zero, emptyRange.Summary.Total);
        Assert.IsEmpty(emptyRange.ListedApps);
        Assert.AreEqual(0.0, emptyRange.DailyHours![0], 1e-12);

        var emptyDaily = db.GetDailyReportWithLive(day, snap, now, TimeZoneInfo.Utc, requireHistory: true)!;
        Assert.AreEqual(TimeSpan.Zero, emptyDaily.Summary.Total);
        Assert.IsEmpty(emptyDaily.DetailRows!);
        Assert.AreEqual(0.0, emptyDaily.HourlyHours!.Sum(), 1e-12);

        // Write fresh data after Reset and verify reports reflect it.
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(MakeSlice("terminal", "Terminal", day.AddHours(14), 45, TimeSpan.Zero)));
        var rebuilt = db.GetRangeReportWithLive(day, day, snap, now)!;
        Assert.AreEqual(TimeSpan.FromSeconds(45), rebuilt.Summary.Total);
        Assert.AreEqual("terminal", rebuilt.MostUsed.ProcessName);
    }

    [TestMethod]
    public void FinalizedDayCache_TimezoneSwitchAndClearCachedData_PreservesExactHourlyBins()
    {
        var day = new DateTime(2026, 12, 10);
        var now = day.AddDays(2);
        var snap = new UsageReportSnapshot([], null, null);
        // 20:30..21:30 -05:00 = 01:30..02:30 UTC = 10:30..11:30 Asia/Tokyo
        var start = new DateTimeOffset(2026, 12, 10, 20, 30, 0, TimeSpan.FromHours(-5));
        var end = start.AddHours(1);
        Assert.IsTrue(UsageSlice.TryCreate("editor", "Editor", "", start, end, TimeSpan.FromHours(1), out var slice));

        using var db = OpenDatabase();
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice!));

        foreach (var zone in new[] { Eastern, TimeZoneInfo.Utc, Tokyo, Eastern })
        {
            var raw = db.GetRawRecordsForDateRange(day, day);
            var expectedHours = ChartHelper.CalculateHourlyHours(raw, zone, now, out var expectedHas);
            var rep = db.GetDailyReportWithLive(day, snap, now, zone, requireHistory: true)!;
            AssertHourlyParity(expectedHours, expectedHas, rep.HourlyHours!, rep.HasHourlySlot!);
        }

        // Clearing TimeZoneInfo cache replaces TimeZoneInfo.Local instance and must cleanly invalidate.
        TimeZoneInfo.ClearCachedData();
        var afterClear = db.GetDailyReportWithLive(day, snap, now, TimeZoneInfo.Local, requireHistory: true)!;
        var expectedLocal = ChartHelper.CalculateHourlyHours(db.GetRawRecordsForDateRange(day, day), TimeZoneInfo.Local, now, out var expectedLocalHas);
        AssertHourlyParity(expectedLocal, expectedLocalHas, afterClear.HourlyHours!, afterClear.HasHourlySlot!);
    }

    [TestMethod]
    public void ReportEngine_DstFallBackSpringForwardAndSkewedLive_MatchesLegacyExact()
    {
        var springDay = new DateTime(2026, 3, 8);
        var fallDay = new DateTime(2026, 11, 1);
        var now = fallDay.AddDays(2);

        using var db = OpenDatabase();
        // Spring-forward: 01:50 EST -> 03:10 EDT (20 min)
        var springSlice = MakeExactSlice("editor", "Editor",
            new DateTimeOffset(2026, 3, 8, 1, 50, 0, TimeSpan.FromHours(-5)),
            new DateTimeOffset(2026, 3, 8, 3, 10, 0, TimeSpan.FromHours(-4)));
        // Fall-back: 01:50 EDT -> 01:10 EST (20 min), plus disjoint 1st/2nd occurrences and overlap
        var fallCross = MakeExactSlice("editor", "Editor",
            new DateTimeOffset(2026, 11, 1, 1, 50, 0, TimeSpan.FromHours(-4)),
            new DateTimeOffset(2026, 11, 1, 1, 10, 0, TimeSpan.FromHours(-5)));
        var fallFirstA = MakeExactSlice("browser", "Browser",
            new DateTimeOffset(2026, 11, 1, 1, 10, 0, TimeSpan.FromHours(-4)),
            new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-4)));
        var fallFirstB = MakeExactSlice("browser", "Browser",
            new DateTimeOffset(2026, 11, 1, 1, 15, 0, TimeSpan.FromHours(-4)),
            new DateTimeOffset(2026, 11, 1, 1, 35, 0, TimeSpan.FromHours(-4)));
        var fallSecond = MakeExactSlice("browser", "Browser",
            new DateTimeOffset(2026, 11, 1, 1, 20, 0, TimeSpan.FromHours(-5)),
            new DateTimeOffset(2026, 11, 1, 1, 40, 0, TimeSpan.FromHours(-5)));

        foreach (var s in new[] { springSlice, fallCross, fallFirstA, fallFirstB, fallSecond })
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(s));

        // Legacy offset-less fall-back row
        using (var conn = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused)
                VALUES ('2026-11-01', 'legacy-dst', 'Legacy DST', '2026-11-01T04:00:00', '2026-11-01T05:00:00', 3600000, 0);
                """;
            cmd.ExecuteNonQuery();
        }

        // Verify range parity Cold & Warm across spring -> fall
        var emptySnap = new UsageReportSnapshot([], null, null);
        var legRows = db.GetDashboardRecordsWithLive(springDay, fallDay, emptySnap)!;
        var legUsage = DashboardUsage.Calculate(legRows, springDay, fallDay, now);
        var legListed = DashboardUsage.ListedApps(legUsage.Visits).ToArray();
        var legMost = DashboardUsage.RankApps(legUsage.ActiveVisits).FirstOrDefault();
        var legDaily = ChartHelper.CalculateDailyHours(legUsage.ActiveVisits, springDay, (fallDay - springDay).Days + 1, now);

        for (int pass = 0; pass < 2; pass++)
        {
            var rep = db.GetRangeReportWithLive(springDay, fallDay, emptySnap, now)!;
            AssertRangeParity(legUsage, legListed, legMost, legDaily, rep);
        }

        // Verify fall-back day hourly parity in Eastern (repeated 1 AM hour!) Cold & Warm
        var legFallHourly = new List<AppUsageRecord>();
        var legFallDetail = db.GetDetailRecordsWithLive(fallDay, emptySnap, legFallHourly, requireHistory: true)!;
        var legFallUsage = DashboardUsage.Calculate(legFallHourly, fallDay, fallDay, now);
        var legFallHours = ChartHelper.CalculateHourlyHours(legFallUsage.ActiveVisits, Eastern, now, out var legFallHas);
        Assert.IsTrue(legFallHas[(1 << 1) | 1], "Expected repeated 1 AM slot on fall-back day.");

        for (int pass = 0; pass < 2; pass++)
        {
            var rep = db.GetDailyReportWithLive(fallDay, emptySnap, now, Eastern, requireHistory: true)!;
            AssertDailyParity(
                legFallUsage,
                DashboardUsage.ListedApps(legFallUsage.Visits).ToArray(),
                DashboardUsage.RankApps(legFallUsage.ActiveVisits).FirstOrDefault(),
                legFallHours, legFallHas, legFallDetail, rep);
        }

        // Short (<5s) open live visit with non-zero WindowHandle must NOT overwrite an existing app's DisplayName/WindowHandle.
        var shortLiveSnap = new UsageReportSnapshot([],
            new UsageReportSnapshot.LiveVisit(
                new AppUsageRecord
                {
                    ProcessName = "browser",
                    ApplicationName = "Should Not Overwrite",
                    Date = fallDay,
                    StartTime = fallDay.AddHours(10),
                    IsFocused = true,
                    WindowHandle = (IntPtr)777,
                    _accumulatedDuration = TimeSpan.FromSeconds(2)
                },
                new TaskCompletionSource<UsageSlice?>().Task),
            null);
        var shortRange = db.GetRangeReportWithLive(fallDay, fallDay, shortLiveSnap, fallDay.AddHours(11))!;
        Assert.AreEqual("Browser", shortRange.ListedApps.Single(a => a.ProcessName == "browser").Record.DisplayName);
        Assert.AreEqual(IntPtr.Zero, shortRange.ListedApps.Single(a => a.ProcessName == "browser").Record.WindowHandle);

        // ARN-303: Skewed backward-clock live visit (EndTime > now while Date == today)
        var skewedToday = fallDay;
        var skewedNow = fallDay.AddHours(10); // wall clock stepped back before live EndTime (10:05)
        var skewedSnap = new UsageReportSnapshot([],
            new UsageReportSnapshot.LiveVisit(
                new AppUsageRecord
                {
                    ProcessName = "skewed-app",
                    ApplicationName = "Skewed App",
                    Date = skewedToday,
                    StartTime = fallDay.AddHours(10).AddMinutes(4),
                    IsFocused = true,
                    _accumulatedDuration = TimeSpan.FromMinutes(1)
                },
                new TaskCompletionSource<UsageSlice?>().Task),
            null);

        var legSkewRows = db.GetDashboardRecordsWithLive(fallDay, fallDay, skewedSnap)!;
        var legSkewUsage = DashboardUsage.Calculate(legSkewRows, fallDay, fallDay, skewedNow);
        var legSkewDaily = ChartHelper.CalculateDailyHours(legSkewUsage.ActiveVisits, fallDay, 1, skewedNow);
        var repSkewRange = db.GetRangeReportWithLive(fallDay, fallDay, skewedSnap, skewedNow)!;
        AssertRangeParity(
            legSkewUsage,
            DashboardUsage.ListedApps(legSkewUsage.Visits).ToArray(),
            DashboardUsage.RankApps(legSkewUsage.ActiveVisits).FirstOrDefault(),
            legSkewDaily,
            repSkewRange);
        Assert.IsTrue(repSkewRange.ListedApps.Any(a => a.ProcessName == "skewed-app"));
    }

    [TestMethod]
    public void ReportEngine_RandomizedLedgersAndOverlays_MatchesLegacyPipeline()
    {
        var processes = new[] { "Code", "Code (x64)", "msedge", "Idle / Away", "dwm", "cmd", "notepad" };

        PropertyCheck.ForAll(
            generate: rng =>
            {
                int seed = rng.NextInt(1, 100_000);
                int days = rng.NextInt(1, 6);
                int rows = rng.NextInt(1, 25);
                int pendingCount = rng.NextInt(0, 4);
                bool hasLive = rng.NextBool(0.6);
                return (seed, days, rows, pendingCount, hasLive);
            },
            property: spec =>
            {
                string dbPath = CreateTrialDbPath();
                try
                {
                    var rng = new Random(spec.seed);
                    var startDay = new DateTime(2026, 8, 1);
                    var endDay = startDay.AddDays(spec.days - 1);
                    var now = endDay.AddHours(20);
                    var offset = TimeSpan.FromHours(-4);

                    using var db = OpenDatabaseAt(dbPath);
                    var pending = new List<UsageSlice>();
                    for (int i = 0; i < spec.rows; i++)
                    {
                        var day = startDay.AddDays(rng.Next(spec.days));
                        var proc = processes[rng.Next(processes.Length)];
                        var start = day.AddHours(8).AddSeconds(rng.Next(0, 36000));
                        int sec = rng.Next(1, 180);
                        var slice = MakeSlice(proc, proc == "cmd" ? "Microsoft® Windows® Operating System" : proc + " App", start, sec, offset);
                        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice));
                        if (pending.Count < spec.pendingCount && rng.NextDouble() < 0.3)
                            pending.Add(slice);
                    }
                    while (pending.Count < spec.pendingCount)
                    {
                        var day = startDay.AddDays(rng.Next(spec.days));
                        var proc = processes[rng.Next(processes.Length)];
                        pending.Add(MakeSlice(proc, proc + " Pending", day.AddHours(19).AddMinutes(pending.Count), 15, offset));
                    }

                    UsageReportSnapshot MakeSnap() => new(
                        [.. pending],
                        spec.hasLive ? new UsageReportSnapshot.LiveVisit(
                            new AppUsageRecord
                            {
                                ProcessName = processes[rng.Next(processes.Length)],
                                ApplicationName = "Live App",
                                Date = endDay,
                                StartTime = endDay.AddHours(19).AddMinutes(30),
                                IsFocused = true,
                                WindowHandle = (IntPtr)7,
                                _accumulatedDuration = TimeSpan.FromSeconds(12)
                            },
                            new TaskCompletionSource<UsageSlice?>().Task) : null,
                        null);

                    // Snapshot live proc deterministically before comparing
                    var snapForLegacy = MakeSnap();
                    var liveProc = snapForLegacy.Live?.UnrepresentedRecord?.ProcessName;
                    UsageReportSnapshot CloneSnap() => new(
                        [.. pending],
                        liveProc != null ? new UsageReportSnapshot.LiveVisit(
                            new AppUsageRecord
                            {
                                ProcessName = liveProc,
                                ApplicationName = "Live App",
                                Date = endDay,
                                StartTime = endDay.AddHours(19).AddMinutes(30),
                                IsFocused = true,
                                WindowHandle = (IntPtr)7,
                                _accumulatedDuration = TimeSpan.FromSeconds(12)
                            },
                            new TaskCompletionSource<UsageSlice?>().Task) : null,
                        null);

                    var legRows = db.GetDashboardRecordsWithLive(startDay, endDay, CloneSnap())!;
                    var legUsage = DashboardUsage.Calculate(legRows, startDay, endDay, now);
                    var legListed = DashboardUsage.ListedApps(legUsage.Visits).ToArray();
                    var legMost = DashboardUsage.RankApps(legUsage.ActiveVisits).FirstOrDefault();
                    var legDaily = ChartHelper.CalculateDailyHours(legUsage.ActiveVisits, startDay, spec.days, now);

                    // Cold then Warm
                    for (int pass = 0; pass < 2; pass++)
                    {
                        var rep = db.GetRangeReportWithLive(startDay, endDay, CloneSnap(), now)!;
                        AssertRangeParity(legUsage, legListed, legMost, legDaily, rep);
                    }
                }
                finally
                {
                    CleanupTrialDb(dbPath);
                }
            },
            trials: 40);
    }

    [TestMethod]
    public void GetRangeReportWithLive_PendingReportKeys_TracksOnlyUnmergedReportableInRangeSlices()
    {
        var day1 = new DateTime(2026, 7, 1);
        var day2 = new DateTime(2026, 7, 2);
        var futureDay = new DateTime(2026, 7, 3);
        var now = day2.AddHours(12);
        var offset = TimeSpan.Zero;

        using var db = OpenDatabase();
        var saved = MakeSlice("code", "VS Code", day1.AddHours(9), 60, offset);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(saved));

        var pendingNew = MakeSlice("msedge", "Microsoft Edge", day2.AddHours(10), 40, offset);
        var pendingIgnored = MakeSlice("dwm", "Desktop Window Manager", day2.AddHours(11), 30, offset);
        var pendingFuture = MakeSlice("notepad", "Notepad", futureDay.AddHours(8), 25, offset);
        var pending = new[] { saved, pendingNew, pendingNew, pendingIgnored, pendingFuture };

        var evidence = new UsageReportEvidence([saved.StorageKey]);
        var report = db.GetRangeReportWithLive(day1, futureDay, new UsageReportSnapshot(pending, null, evidence), now)!;

        Assert.IsFalse(report.HasNoUsage);
        Assert.IsNotNull(report.PendingReportKeys);
        CollectionAssert.AreEquivalent(new[] { pendingNew.StorageKey }, report.PendingReportKeys);
        Assert.IsTrue(evidence.Committed.Contains(saved.StorageKey));

        var withoutEvidence = db.GetRangeReportWithLive(day1, day2, new UsageReportSnapshot(pending, null, null), now)!;
        Assert.IsNull(withoutEvidence.PendingReportKeys);

        var withoutPending = db.GetRangeReportWithLive(day1, day2, new UsageReportSnapshot([], null, new UsageReportEvidence()), now)!;
        Assert.IsNull(withoutPending.PendingReportKeys);
    }

    [TestMethod]
    public void GetDailyReportWithLive_OnlyListIfMissing_SkipsDetailRowsUntilEvidenceMissing()
    {
        var day = new DateTime(2026, 7, 10);
        var now = day.AddHours(15);
        using var db = OpenDatabase();
        var saved = MakeSlice("code", "VS Code", day.AddHours(9), 120, TimeSpan.Zero);
        var missing = MakeSlice("slack", "Slack", day.AddHours(10), 90, TimeSpan.Zero);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(saved));

        var satisfied = new UsageReportEvidence([saved.StorageKey], [saved.StorageKey]);
        var skipped = db.GetDailyReportWithLive(
            day, new UsageReportSnapshot([], null, satisfied), now, TimeZoneInfo.Utc,
            requireHistory: true, onlyListIfMissing: true, includeHourly: true)!;
        Assert.IsNull(skipped.DetailRows);
        Assert.AreEqual(TimeSpan.FromSeconds(120), skipped.Summary.Total);
        Assert.AreEqual("code", skipped.MostUsed.ProcessName);
        Assert.IsNotNull(skipped.HourlyHours);
        Assert.IsTrue(skipped.HasHourlySlot![9 << 1]);
        Assert.IsTrue(satisfied.Committed.Contains(saved.StorageKey));
        Assert.IsFalse(satisfied.HasMissing);

        var refused = new UsageReportEvidence([saved.StorageKey, missing.StorageKey], [missing.StorageKey]);
        var rebuilt = db.GetDailyReportWithLive(
            day, new UsageReportSnapshot([], null, refused), now, TimeZoneInfo.Utc,
            requireHistory: true, onlyListIfMissing: true, includeHourly: true)!;
        Assert.IsTrue(refused.HasMissing);
        Assert.IsNotNull(rebuilt.DetailRows);
        Assert.HasCount(1, rebuilt.DetailRows);
        Assert.AreEqual("code", rebuilt.DetailRows[0].ProcessName);
    }

    [TestMethod]
    public void LiveVisitCloneAndEmptyReport_KeepIndependentRepresentationAndZeroState()
    {
        Assert.IsTrue(DashboardReport.Empty.HasNoUsage);
        Assert.AreEqual(TimeSpan.Zero, DashboardReport.Empty.Summary.Total);
        Assert.IsEmpty(DashboardReport.Empty.ListedApps);
        Assert.IsNull(DashboardReport.Empty.MostUsed.Record);

        var tcs = new TaskCompletionSource<UsageSlice?>();
        var record = new AppUsageRecord
        {
            ProcessName = "code",
            ApplicationName = "VS Code",
            Date = new DateTime(2026, 7, 12),
            StartTime = new DateTime(2026, 7, 12, 9, 0, 0),
            IsFocused = true,
            _accumulatedDuration = TimeSpan.FromSeconds(15)
        };
        var original = new UsageReportSnapshot.LiveVisit(record, tcs.Task);
        var clone = original.Clone()!;

        original.MarkRepresented();
        Assert.IsNull(original.UnrepresentedRecord);
        Assert.IsNotNull(clone.UnrepresentedRecord);
        Assert.AreNotSame(record, clone.UnrepresentedRecord);
        Assert.AreEqual(TimeSpan.FromSeconds(15), clone.UnrepresentedRecord.Duration);

        var finalized = MakeSlice("code", "VS Code", new DateTime(2026, 7, 12, 9, 0, 0), 15, TimeSpan.Zero);
        tcs.SetResult(finalized);
        Assert.AreEqual(finalized.StorageKey, original.FinalizedKey);
        Assert.AreEqual(finalized.StorageKey, clone.FinalizedKey);
    }

    [TestMethod]
    public void GetRangeReportWithLive_PreWarmedCacheOverflow365DayQuery_PreservesEarlyDaysAndWarmHits()
    {
        var today = new DateTime(2026, 12, 14, 12, 0, 0);
        var start2025 = new DateTime(2025, 1, 1);
        var end2025 = new DateTime(2025, 12, 31);
        var emptySnap = new UsageReportSnapshot([], null, null);

        using var db = OpenDatabase();
        Assert.AreEqual(
            PersistenceResult.Saved,
            db.SaveSliceWithResult(MakeSlice("code", "VS Code", new DateTime(2025, 1, 10, 10, 0, 0), 7200, TimeSpan.Zero)));

        var legacyRows = db.GetDashboardRecordsWithLive(start2025, end2025, emptySnap)!;
        var legacyUsage = DashboardUsage.Calculate(legacyRows, start2025, end2025, today);
        var legacyListed = DashboardUsage.ListedApps(legacyUsage.Visits).ToArray();
        var legacyMost = DashboardUsage.RankApps(legacyUsage.ActiveVisits).FirstOrDefault();
        var legacyDaily = ChartHelper.CalculateDailyHours(legacyUsage.ActiveVisits, start2025, 365, today);

        // Warm 800 days so a subsequent 365-day query crosses the 1,096-day cache cap mid-stream.
        _ = db.GetRangeReportWithLive(new DateTime(2020, 1, 1), new DateTime(2022, 3, 10), emptySnap, today);

        for (int pass = 0; pass < 3; pass++)
        {
            var report = db.GetRangeReportWithLive(start2025, end2025, emptySnap, today)!;
            AssertRangeParity(legacyUsage, legacyListed, legacyMost, legacyDaily, report);
            Assert.AreEqual(TimeSpan.FromHours(2), report.Summary.Total);
            Assert.HasCount(1, report.ListedApps);
            Assert.AreEqual(2.0, report.DailyHours![9], 1e-12);
        }

        // Partial-hit + eviction: seed early 2025 hits first, fill the rest of the cache to capacity, then query all of 2025.
        using var dbPartial = OpenDatabaseAt(DatabasePath);
        _ = dbPartial.GetRangeReportWithLive(start2025, new DateTime(2025, 1, 10), emptySnap, today);
        _ = dbPartial.GetRangeReportWithLive(new DateTime(2019, 1, 1), new DateTime(2021, 12, 21), emptySnap, today);

        for (int pass = 0; pass < 2; pass++)
        {
            var partialReport = dbPartial.GetRangeReportWithLive(start2025, end2025, emptySnap, today)!;
            AssertRangeParity(legacyUsage, legacyListed, legacyMost, legacyDaily, partialReport);
        }
    }

    [TestMethod]
    public void GetRangeReportWithLive_SingleRangeExceedingCacheCapacity_PreservesAllDays()
    {
        var today = new DateTime(2026, 12, 14, 12, 0, 0);
        var rangeStart = new DateTime(2023, 1, 1);
        var rangeEnd = new DateTime(2026, 1, 4); // 1,100 days (> MaxCachedDays = 1,096)
        var emptySnap = new UsageReportSnapshot([], null, null);

        using (var seedDb = OpenDatabase())
        {
            Assert.AreEqual(
                PersistenceResult.Saved,
                seedDb.SaveSliceWithResult(MakeSlice("firefox", "Firefox", new DateTime(2023, 1, 10, 10, 0, 0), 10800, TimeSpan.Zero)));
            Assert.AreEqual(
                PersistenceResult.Saved,
                seedDb.SaveSliceWithResult(MakeSlice("code", "VS Code", new DateTime(2025, 1, 10, 10, 0, 0), 7200, TimeSpan.Zero)));
        }

        using var freshDb = OpenDatabaseAt(DatabasePath);
        var report = freshDb.GetRangeReportWithLive(rangeStart, rangeEnd, emptySnap, today)!;

        var legacyRows = freshDb.GetDashboardRecordsWithLive(rangeStart, rangeEnd, emptySnap)!;
        var legacyUsage = DashboardUsage.Calculate(legacyRows, rangeStart, rangeEnd, today);
        var legacyListed = DashboardUsage.ListedApps(legacyUsage.Visits).ToArray();
        var legacyMost = DashboardUsage.RankApps(legacyUsage.ActiveVisits).FirstOrDefault();
        var legacyDaily = ChartHelper.CalculateDailyHours(legacyUsage.ActiveVisits, rangeStart, 1100, today);

        AssertRangeParity(legacyUsage, legacyListed, legacyMost, legacyDaily, report);
        Assert.AreEqual(TimeSpan.FromHours(5), report.Summary.Total);
        Assert.HasCount(2, report.ListedApps);
        Assert.AreEqual("firefox", report.MostUsed.ProcessName);
        Assert.AreEqual(3.0, report.DailyHours![9], 1e-12);
        Assert.AreEqual(2.0, report.DailyHours![(new DateTime(2025, 1, 10) - rangeStart).Days], 1e-12);

        // Warm 365-day follow-up inside the tail of the 1,100-day query must remain intact.
        var followUp = freshDb.GetRangeReportWithLive(new DateTime(2025, 1, 1), new DateTime(2025, 12, 31), emptySnap, today)!;
        Assert.AreEqual(TimeSpan.FromHours(2), followUp.Summary.Total);
        Assert.HasCount(1, followUp.ListedApps);

        // The first days of a cold range longer than the cache cap leave the cache while the range streams.
        Assert.AreEqual(
            PersistenceResult.Saved,
            freshDb.SaveSliceWithResult(MakeSlice("slack", "Slack", rangeStart.AddHours(9), 3600, TimeSpan.Zero)));
        using var coldDb = OpenDatabaseAt(DatabasePath);
        var withFirstDay = coldDb.GetRangeReportWithLive(rangeStart, rangeEnd, emptySnap, today)!;
        Assert.AreEqual(TimeSpan.FromHours(6), withFirstDay.Summary.Total);
        Assert.HasCount(3, withFirstDay.ListedApps);
        Assert.AreEqual(1.0, withFirstDay.DailyHours![0], 1e-12);
    }

    [TestMethod]
    public void GetDailyReportWithLive_IncludeHourlyFalse_FoldsEligibleOpenLiveVisitAndSkipsRepresented()
    {
        var today = new DateTime(2026, 12, 14, 12, 0, 0);
        var day = today.Date;

        using var db = OpenDatabase();

        UsageReportSnapshot MakeLiveSnap(string process, string appName, TimeSpan duration, Task<UsageSlice?>? finalizeTask = null) =>
            new(
                [],
                new UsageReportSnapshot.LiveVisit(
                    new AppUsageRecord
                    {
                        ProcessName = process,
                        ApplicationName = appName,
                        WindowTitle = "Editor Tab",
                        WindowHandle = (IntPtr)77,
                        ProcessId = 2048,
                        Date = day,
                        StartTime = day.AddHours(11),
                        IsFocused = true,
                        _accumulatedDuration = duration
                    },
                    finalizeTask ?? new TaskCompletionSource<UsageSlice?>().Task),
                null);

        // Live-only on initialized empty DB with includeHourly: false must match includeHourly: true on Summary/ListedApps/MostUsed/DetailRows.
        var noHourly = db.GetDailyReportWithLive(day, MakeLiveSnap("code", "VS Code", TimeSpan.FromMinutes(10)), today, includeHourly: false)!;
        var withHourly = db.GetDailyReportWithLive(day, MakeLiveSnap("code", "VS Code", TimeSpan.FromMinutes(10)), today, TimeZoneInfo.Utc, includeHourly: true)!;

        Assert.IsNull(noHourly.HourlyHours);
        Assert.IsNull(noHourly.HasHourlySlot);
        Assert.AreEqual(TimeSpan.FromMinutes(10), noHourly.Summary.Total);
        Assert.AreEqual(withHourly.Summary.Total, noHourly.Summary.Total);
        Assert.AreEqual("code", noHourly.MostUsed.ProcessName);
        Assert.AreEqual(TimeSpan.FromMinutes(10), noHourly.MostUsed.Duration);
        Assert.AreEqual((IntPtr)77, noHourly.MostUsed.Record.WindowHandle);
        Assert.AreEqual(2048, noHourly.MostUsed.Record.ProcessId);
        Assert.AreEqual("Editor Tab", noHourly.MostUsed.Record.WindowTitle);
        Assert.HasCount(1, noHourly.ListedApps);
        Assert.AreEqual(TimeSpan.FromMinutes(10), noHourly.ListedApps[0].Duration);
        Assert.IsNotNull(noHourly.DetailRows);
        Assert.HasCount(1, noHourly.DetailRows);
        Assert.AreEqual(TimeSpan.FromMinutes(10), noHourly.DetailRows[0].Duration);

        // Saved + active open live visit combines cleanly without double-counting DetailRows.
        var saved = MakeSlice("firefox", "Firefox", day.AddHours(9), 1200, TimeSpan.Zero);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(saved));

        var combined = db.GetDailyReportWithLive(day, MakeLiveSnap("code", "VS Code", TimeSpan.FromMinutes(10)), today, includeHourly: false)!;
        Assert.IsNull(combined.HourlyHours);
        Assert.AreEqual(TimeSpan.FromMinutes(30), combined.Summary.Total);
        Assert.AreEqual("firefox", combined.MostUsed.ProcessName);
        Assert.HasCount(2, combined.ListedApps);
        Assert.HasCount(2, combined.DetailRows!);

        // Idle open live visit folds into IdleTotal without inflating active Total.
        var idleReport = db.GetDailyReportWithLive(
            day, MakeLiveSnap(AppUsageRecord.IdleProcessName, AppUsageRecord.IdleProcessName, TimeSpan.FromMinutes(5)), today, includeHourly: false)!;
        Assert.AreEqual(TimeSpan.FromMinutes(20), idleReport.Summary.Total);
        Assert.AreEqual(TimeSpan.FromMinutes(5), idleReport.Summary.IdleTotal);

        // Already finalized and saved live visit is represented and must not be double-counted when includeHourly is false.
        var finalizedSlice = MakeSlice("code", "VS Code", day.AddHours(11), 600, TimeSpan.Zero);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(finalizedSlice));
        var represented = db.GetDailyReportWithLive(
            day, MakeLiveSnap("code", "VS Code", TimeSpan.FromMinutes(10), Task.FromResult<UsageSlice?>(finalizedSlice)), today, includeHourly: false)!;
        Assert.AreEqual(TimeSpan.FromMinutes(30), represented.Summary.Total);
        Assert.HasCount(2, represented.ListedApps);
    }

    [TestMethod]
    public void GetDailyReportWithLive_UninitializedDatabase_FallsBackToLiveOnlyAndHonorsRequireHistory()
    {
        var today = new DateTime(2026, 12, 14, 12, 0, 0);
        var day = today.Date;
        var corruptPath = CreateTrialDbPath();

        try
        {
            File.WriteAllText(corruptPath, "not-a-valid-sqlite-database");
            using var db = new DatabaseService(corruptPath);
            Assert.IsFalse(db.IsDatabaseInitialized());

            var liveRecord = new AppUsageRecord
            {
                ProcessName = "code",
                ApplicationName = "VS Code",
                WindowTitle = "Live Scratch",
                WindowHandle = (IntPtr)55,
                ProcessId = 3072,
                Date = day,
                StartTime = day.AddHours(11),
                IsFocused = true,
                _accumulatedDuration = TimeSpan.FromMinutes(10)
            };
            var liveSnap = new UsageReportSnapshot(
                [],
                new UsageReportSnapshot.LiveVisit(liveRecord, new TaskCompletionSource<UsageSlice?>().Task),
                null);

            Assert.ThrowsExactly<InvalidOperationException>(() =>
                db.GetDailyReportWithLive(day, liveSnap, today, TimeZoneInfo.Utc, requireHistory: true));

            var withHourly = db.GetDailyReportWithLive(day, liveSnap, today, TimeZoneInfo.Utc, requireHistory: false, includeHourly: true)!;
            Assert.AreEqual(TimeSpan.FromMinutes(10), withHourly.Summary.Total);
            Assert.AreEqual("code", withHourly.MostUsed.ProcessName);
            Assert.AreEqual((IntPtr)55, withHourly.MostUsed.Record.WindowHandle);
            Assert.AreEqual(3072, withHourly.MostUsed.Record.ProcessId);
            Assert.HasCount(1, withHourly.ListedApps);
            Assert.IsNotNull(withHourly.HourlyHours);
            Assert.IsTrue(withHourly.HasHourlySlot![11 << 1]);
            Assert.AreEqual(10.0 / 60.0, withHourly.HourlyHours[11 << 1], 1e-6);
            Assert.IsNotNull(withHourly.DetailRows);
            Assert.HasCount(1, withHourly.DetailRows);

            var noHourly = db.GetDailyReportWithLive(day, liveSnap, today, chartZone: null, requireHistory: false, includeHourly: false)!;
            Assert.IsNull(noHourly.HourlyHours);
            Assert.IsNull(noHourly.HasHourlySlot);
            Assert.AreEqual(TimeSpan.FromMinutes(10), noHourly.Summary.Total);
            Assert.AreEqual("code", noHourly.MostUsed.ProcessName);
            Assert.HasCount(1, noHourly.ListedApps);
            Assert.HasCount(1, noHourly.DetailRows!);

            var skipDetail = db.GetDailyReportWithLive(
                day, liveSnap, today, chartZone: null, requireHistory: false, onlyListIfMissing: true, includeHourly: false)!;
            Assert.AreEqual(TimeSpan.FromMinutes(10), skipDetail.Summary.Total);
            Assert.IsNull(skipDetail.DetailRows);

            var empty = db.GetDailyReportWithLive(day, new UsageReportSnapshot([], null, null), today, TimeZoneInfo.Utc, requireHistory: false)!;
            Assert.AreEqual(TimeSpan.Zero, empty.Summary.Total);
            Assert.IsEmpty(empty.ListedApps);
            Assert.IsNotNull(empty.DetailRows);
            Assert.IsEmpty(empty.DetailRows);
        }
        finally
        {
            CleanupTrialDb(corruptPath);
        }
    }

    private static UsageSlice MakeSlice(string process, string appName, DateTime startLocal, int seconds, TimeSpan offset)
    {
        var s = new DateTimeOffset(startLocal, offset);
        Assert.IsTrue(UsageSlice.TryCreate(process, appName, "", s, s.AddSeconds(seconds), TimeSpan.FromSeconds(seconds), out var slice));
        return slice!;
    }

    private static UsageSlice MakeExactSlice(string process, string appName, DateTimeOffset start, DateTimeOffset end)
    {
        Assert.IsTrue(UsageSlice.TryCreate(process, appName, "", start, end, end - start, out var slice));
        return slice!;
    }

    private string CreateTrialDbPath() => Path.Combine(Path.GetDirectoryName(DatabasePath)!, $"trial_{Guid.NewGuid():N}.db");

    private static DatabaseService OpenDatabaseAt(string path)
    {
        var db = new DatabaseService(path);
        Assert.IsTrue(db.IsDatabaseInitialized());
        return db;
    }

    private static void CleanupTrialDb(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var f = path + suffix;
            if (File.Exists(f)) File.Delete(f);
        }
    }

    private static void AssertRangeParity(
        DashboardUsage legUsage,
        (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] legListed,
        (string ProcessName, AppUsageRecord Record, TimeSpan Duration) legMost,
        double[] legDaily,
        DashboardReport rep)
    {
        Assert.AreEqual(legUsage.Total, rep.Summary.Total);
        Assert.AreEqual(legUsage.DailyAverage, rep.Summary.DailyAverage);
        Assert.AreEqual(legUsage.IdleTotal, rep.Summary.IdleTotal);
        Assert.AreEqual(legMost.ProcessName, rep.MostUsed.ProcessName);
        Assert.AreEqual(legMost.Duration, rep.MostUsed.Duration);
        Assert.AreEqual(legMost.Record?.DisplayName, rep.MostUsed.Record?.DisplayName);
        Assert.HasCount(legListed.Length, rep.ListedApps);
        for (int i = 0; i < legListed.Length; i++)
        {
            Assert.AreEqual(legListed[i].ProcessName, rep.ListedApps[i].ProcessName);
            Assert.AreEqual(legListed[i].Duration, rep.ListedApps[i].Duration);
            Assert.AreEqual(legListed[i].Record.DisplayName, rep.ListedApps[i].Record.DisplayName);
        }
        Assert.IsNotNull(rep.DailyHours);
        Assert.HasCount(legDaily.Length, rep.DailyHours);
        for (int i = 0; i < legDaily.Length; i++)
            Assert.AreEqual(legDaily[i], rep.DailyHours[i], 1e-12);
    }

    private static void AssertDailyParity(
        DashboardUsage legUsage,
        (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] legListed,
        (string ProcessName, AppUsageRecord Record, TimeSpan Duration) legMost,
        double[] legHours,
        bool[] legHas,
        List<AppUsageRecord> legDetail,
        DashboardReport rep)
    {
        Assert.AreEqual(legUsage.Total, rep.Summary.Total);
        Assert.AreEqual(legUsage.DailyAverage, rep.Summary.DailyAverage);
        Assert.AreEqual(legUsage.IdleTotal, rep.Summary.IdleTotal);
        Assert.AreEqual(legMost.ProcessName, rep.MostUsed.ProcessName);
        Assert.AreEqual(legMost.Duration, rep.MostUsed.Duration);
        Assert.HasCount(legListed.Length, rep.ListedApps);
        for (int i = 0; i < legListed.Length; i++)
        {
            Assert.AreEqual(legListed[i].ProcessName, rep.ListedApps[i].ProcessName);
            Assert.AreEqual(legListed[i].Duration, rep.ListedApps[i].Duration);
        }
        AssertHourlyParity(legHours, legHas, rep.HourlyHours!, rep.HasHourlySlot!);
        Assert.IsNotNull(rep.DetailRows);
        Assert.HasCount(legDetail.Count, rep.DetailRows);
        for (int i = 0; i < legDetail.Count; i++)
        {
            Assert.AreEqual(legDetail[i].ProcessName, rep.DetailRows[i].ProcessName);
            Assert.AreEqual(legDetail[i].DisplayName, rep.DetailRows[i].DisplayName);
            Assert.AreEqual(legDetail[i].Duration, rep.DetailRows[i].Duration);
            Assert.AreEqual(legDetail[i].WindowHandle, rep.DetailRows[i].WindowHandle);
            Assert.AreEqual(legDetail[i].WindowTitle, rep.DetailRows[i].WindowTitle);
        }
    }

    private static void AssertHourlyParity(double[] expectedHours, bool[] expectedHas, double[] actualHours, bool[] actualHas)
    {
        Assert.HasCount(48, actualHours);
        Assert.HasCount(48, actualHas);
        for (int i = 0; i < 48; i++)
        {
            Assert.AreEqual(expectedHas[i], actualHas[i], $"Slot {i} presence mismatch");
            Assert.AreEqual(expectedHours[i], actualHours[i], 1e-12, $"Slot {i} hours mismatch");
        }
    }
}
