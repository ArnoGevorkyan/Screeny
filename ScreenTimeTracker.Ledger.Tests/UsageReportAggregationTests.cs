using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;
using Windows.Media.Control;

namespace ScreenTimeTracker.Ledger.Tests;

[TestClass]
public sealed class UsageReportAggregationTests : LedgerFixture
{
    [TestMethod]
    public void RangeReport_MixedTimestampSeparators_OrdersEqualDurationVisitsByStart()
    {
        using var db = OpenDatabase();
        InsertHistory(("late", "Legacy afternoon", " 18:00:00", " 18:00:12"));
        var start = Start.Date.AddHours(8);
        Assert.AreEqual(PersistenceResult.Saved,
            db.SaveSliceWithResult(CreateSlice("early", start, 12)));

        var records = db.GetDashboardRecordsWithLive(Start.Date.AddDays(-1), Start.Date,
            new([], null, null), includeAllStoredRows: true);
        Assert.IsNotNull(records);
        var listed = records.Where(r => DashboardUsage.IsListed(r) && r.EndTime.HasValue)
            .OrderByDescending(r => r.Duration).ToArray();
        Assert.AreEqual(24, listed.Sum(r => r.Duration.TotalSeconds));
        Assert.AreEqual("early, late", string.Join(", ", listed.Select(r => r.ProcessName)));
    }

    [TestMethod]
    public void GetRawRecordsForDateRange_MixedPrecisionAndOffsets_PreservesWallTimeAndBreaksTies()
    {
        using var db = OpenDatabase();
        InsertHistory(
            ("fixture", "Later tick", " 09:00:00.0000002", " 09:00:12.0000002"),
            ("fixture", "Earlier tick", "T09:00:00.0000001", "T09:00:12.0000001"),
            ("fixture-z", "Legacy whole second", " 09:00:00", " 09:00:12"),
            ("fixture-z", "Later process", "T09:00:00.0000000", "T09:00:12.0000000"),
            ("fixture-a", "First row", "T09:00:00.0000000", "T09:00:13.0000000"),
            ("fixture-a", "Second row", "T09:00:00.0000000", "T09:00:12.0000000"),
            ("fixture", "Earlier instant", "T08:00:00.0000000+02:00", "T08:00:12.0000000+02:00"),
            ("fixture", "Earlier wall time", "T07:00:00.0000000-02:00", "T07:00:12.0000000-02:00"));

        var records = db.GetRawRecordsForDateRange(Start.Date, Start.Date);
        CollectionAssert.AreEqual(new[]
        {
            "Earlier wall time", "Earlier instant", "Legacy whole second", "First row",
            "Second row", "Later process", "Earlier tick", "Later tick"
        }, records.Select(r => r.ApplicationName).ToArray());
        var expectedStart = new DateTimeOffset(Start.Date.AddHours(7), TimeSpan.FromHours(-2));
        Assert.IsTrue(records[0].CapturedInterval is { } captured && captured.Start.EqualsExact(expectedStart));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Reports_FractionalMilliseconds_PreserveExactTotalsBeforeAndAfterCommit(bool separated)
    {
        var start = new DateTimeOffset(Start, TimeSpan.Zero).AddTicks(8);
        var firstDuration = TimeSpan.FromTicks(separated ? 69_993_003 : 70_006_003);
        var secondDuration = TimeSpan.FromTicks(separated ? 69_993_003 : 69_993_997);
        var secondStart = start + firstDuration + (separated ? TimeSpan.FromSeconds(2) : TimeSpan.Zero);
        Assert.IsTrue(UsageSlice.TryCreate("fixture-first", "First", "", start, start + firstDuration, firstDuration, out var first));
        Assert.IsTrue(UsageSlice.TryCreate("fixture-second", "Second", "", secondStart, secondStart + secondDuration, secondDuration, out var second));
        var day = start.Date;
        var expected = firstDuration + secondDuration;
        using (var db = OpenDatabase())
        {
            CheckReports(db, new([first!, second!], null, null));
            Assert.IsEmpty(db.GetRawRecordsForDateRange(day, day));
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(first!));
            CheckReports(db, new([first!, second!], null, null));
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(second!));
            Assert.AreEqual(PersistenceResult.DuplicateIgnored, db.SaveSliceWithResult(second!));
        }

        using var reopened = OpenDatabase();
        CheckReports(reopened, new([], null, null));
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT duration FROM app_usage ORDER BY id";
        using var rows = command.ExecuteReader();
        Assert.IsTrue(rows.Read());
        Assert.AreEqual(firstDuration.TotalMilliseconds, rows.GetDouble(0));
        Assert.AreEqual((long)firstDuration.TotalMilliseconds, rows.GetInt64(0));
        Assert.IsTrue(rows.Read());
        Assert.AreEqual(secondDuration.TotalMilliseconds, rows.GetDouble(0));
        Assert.IsFalse(rows.Read());

        void CheckReports(DatabaseService db, UsageReportSnapshot snapshot)
        {
            var hourly = new List<AppUsageRecord>();
            var apps = db.GetDetailRecordsWithLive(day, snapshot, hourly, requireHistory: true)!;
            var range = db.GetDashboardRecordsWithLive(day, day, snapshot)!;
            CollectionAssert.AreEquivalent(new[] { firstDuration, secondDuration }, apps.Select(r => r.Duration).ToArray());
            foreach (var visits in new[] { hourly, range })
            {
                Assert.HasCount(2, visits);
                var report = DashboardUsage.Calculate(visits, day, day, day.AddDays(1));
                Assert.AreEqual(expected, report.Total);
                var bins = UsageIntervals.HourlyHours(report.Visits, TimeZoneInfo.Utc, day.AddDays(1));
                Assert.AreEqual(expected.TotalHours, bins.Values.Sum(), 1e-12);
            }
        }
    }

    [TestMethod]
    public async Task Reports_ConsistentLongVisit_CountsFullDurationBeforeAndAfterCommit()
    {
        var start = Start.Date.AddHours(1);
        var captured = CreateSlice("fixture-editor", start, 18 * 3600);
        var expected = new[] { ("fixture-editor", "Fixture app", 64_800d) };
        using (var db = OpenDatabase())
        {
            AssertReports(db, () => new([captured], null, null), expected, expected);
            Assert.IsEmpty(db.GetRawRecordsForDateRange(start.Date, start.Date));

            var writer = new UsageSliceWriter(db, (_, _, _) => { });
            try
            {
                writer.Enqueue(captured);
                Assert.IsTrue(await writer.WaitForDrainAsync());
                Assert.AreEqual(PersistenceResult.DuplicateIgnored, db.SaveSliceWithResult(captured));
            }
            finally
            {
                writer.Stop();
            }
        }

        using var reopened = OpenDatabase();
        AssertReports(reopened, () => new([captured], null, null), expected, expected);
        CollectionAssert.AreEquivalent(expected, Rows(reopened.GetRawRecordsForDateRange(start.Date, start.Date)));
    }

    [TestMethod]
    [DataRow("2025-11-02T00:30:00.0000000-04:00", "2025-11-02T18:30:00.0000000-05:00", 18, 18)]
    [DataRow("2026-03-08T00:30:00.0000000-05:00", "2026-03-08T18:30:00.0000000-04:00", 18, 16)]
    [DataRow("2026-05-20T01:00:00", "2026-05-20T19:00:00", 18, 18)]
    [DataRow("2026-05-20T01:00:00+00:00", "2026-05-21T04:00:00+00:00", 26, 24)]
    public void Reports_LegacyLongRow_UsesStoredDurationOnlyWhenWithinSpan(string start, string end,
        int storedHours, int reportedHours)
    {
        var day = DateTime.ParseExact(start[..10], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        using var db = OpenDatabase();
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused)
            VALUES ($date, 'fixture-legacy', 'Fixture app', $start, $end, $duration, 0)
            """;
        command.Parameters.AddWithValue("$date", start[..10]);
        command.Parameters.AddWithValue("$start", start);
        command.Parameters.AddWithValue("$end", end);
        command.Parameters.AddWithValue("$duration", storedHours * 3_600_000L);
        Assert.AreEqual(1, command.ExecuteNonQuery());

        var expected = new[] { ("fixture-legacy", "Fixture app", reportedHours * 3600d) };
        AssertReports(db, () => new([], null, null), expected, expected, day);
        CollectionAssert.AreEquivalent(expected, Rows(db.GetRawRecordsForDateRange(day, day)));

        command.CommandText = "SELECT start_time, end_time, duration FROM app_usage";
        using var row = command.ExecuteReader();
        Assert.IsTrue(row.Read());
        Assert.AreEqual((start, end, storedHours * 3_600_000L), (row.GetString(0), row.GetString(1), row.GetInt64(2)));
        Assert.IsFalse(row.Read());
    }

    [TestMethod]
    public void Reports_LongVisitThroughRepeatedHour_PreservesElapsedSpanAndChartBins()
    {
        var start = DateTimeOffset.Parse("2026-11-01T00:30:00-04:00", System.Globalization.CultureInfo.InvariantCulture);
        var end = DateTimeOffset.Parse("2026-11-01T17:30:00-05:00", System.Globalization.CultureInfo.InvariantCulture);
        var day = start.Date;
        Assert.IsTrue(UsageSlice.TryCreate("fixture-editor", "Fixture editor", "", start, end, end - start, out var slice));
        Assert.IsNotNull(slice);

        using var db = OpenDatabase();
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice));
        var pending = new UsageReportSnapshot([slice], null, null);
        var hourly = new List<AppUsageRecord>();
        var daily = db.GetDetailRecordsWithLive(day, pending, hourly, requireHistory: true);
        var range = db.GetDashboardRecordsWithLive(day.AddDays(-1), day, pending);
        Assert.AreEqual(TimeSpan.FromHours(18), daily!.Single().Duration);

        var eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        foreach (var visits in new[] { hourly, range! })
        {
            var copy = visits.Single().CreateSnapshot();
            Assert.AreEqual((start, end), copy.CapturedInterval);
            var report = DashboardUsage.Calculate([copy], day, day, day.AddDays(1));
            Assert.AreEqual(TimeSpan.FromHours(18), report.Total);
            var bins = UsageIntervals.HourlyHours(report.Visits, eastern, day.AddDays(1));
            Assert.AreEqual(1d, bins[(1, false)]);
            Assert.AreEqual(1d, bins[(1, true)]);
            Assert.AreEqual(18d, bins.Values.Sum());
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Reports_SavedVisitOverlapsLiveCopy_UsesSavedNameAndDuration(bool includeQueuedCopy)
    {
        using var db = OpenDatabase();
        var saved = CreateSlice("fixture-editor", Start, 23) with { ApplicationName = "Saved editor" };
        var queued = saved with { ApplicationName = "Queued editor" };
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(saved));

        var expected = new[] { ("fixture-editor", "Saved editor", 23d) };
        AssertReports(db, () => new(
            includeQueuedCopy ? [queued] : [],
            OpenVisit("fixture-editor", "Live editor", Start, 8, finalized: saved),
            null), expected, expected);
    }

    [TestMethod]
    public void Reports_DistinctQueuedAndOpenVisits_SumByProcessWithoutSavingOverlays()
    {
        using var db = OpenDatabase();
        var saved = CreateSlice("fixture-editor", Start, 11);
        var otherProcess = CreateSlice("fixture-viewer", Start.AddMinutes(1), 19);
        var queued = CreateSlice("fixture-editor", Start.AddMinutes(2), 17);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(saved));
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(otherProcess));

        AssertReports(db, () => new(
            [queued],
            OpenVisit("fixture-editor", "Fixture app", Start.AddMinutes(3), 29),
            null),
            [("fixture-editor", "Fixture app", 57d), ("fixture-viewer", "Fixture app", 19d)],
            [
                ("fixture-editor", "Fixture app", 11d),
                ("fixture-viewer", "Fixture app", 19d),
                ("fixture-editor", "Fixture app", 17d),
                ("fixture-editor", "Fixture app", 29d)
            ]);

        CollectionAssert.AreEquivalent(
            new[] { ("fixture-editor", "Fixture app", 11d), ("fixture-viewer", "Fixture app", 19d) },
            Rows(db.GetRawRecordsForDateRange(Start.Date, Start.Date)));
    }

    [TestMethod]
    public void DailyReport_ShortStoredVisitAndReturningApp_GroupsBeforeFiltering()
    {
        var day = Start.Date;
        var first = CreateSlice("fixture-editor", Start, 4);
        var second = CreateSlice("fixture-editor", Start.AddMinutes(1), 6);
        using (var db = OpenDatabase())
        {
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(first));
            AssertReports(db, () => new([], OpenVisit(first.ProcessName, first.ApplicationName, Start.AddMinutes(1), 3), null),
                [], [(first.ProcessName, first.ApplicationName, 4d)]);
            var expected = new[] { (first.ProcessName, first.ApplicationName, 10d) };
            var visits = new[] { (first.ProcessName, first.ApplicationName, 4d), (first.ProcessName, first.ApplicationName, 6d) };
            AssertReports(db, () => new([], OpenVisit(first.ProcessName, first.ApplicationName, Start.AddMinutes(1), 6), null), expected, visits);
            AssertReports(db, () => new([second], OpenVisit(first.ProcessName, first.ApplicationName, Start.AddMinutes(1), 6, finalized: second), null),
                expected, visits);
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(second));
        }

        using var reopened = OpenDatabase();
        AssertReports(reopened, () => new([], null, null), [(first.ProcessName, first.ApplicationName, 10d)],
            [(first.ProcessName, first.ApplicationName, 4d), (first.ProcessName, first.ApplicationName, 6d)], day);
    }

    [TestMethod]
    public void Reports_ShortStoredVisitsAndSystemProcess_KeepEligibleTimeAndGroupDailyRows()
    {
        using var db = OpenDatabase();
        var first = CreateSlice("fixture-editor (x64)", Start, 4);
        var second = CreateSlice("fixture-editor", Start.AddMinutes(1), 4);
        var ignored = CreateSlice("dwm (x64)", Start.AddMinutes(2), 30);
        var idle = CreateSlice("Idle / Away", Start.AddMinutes(3), 5);
        foreach (var slice in new[] { first, second, ignored, idle })
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice));

        AssertReports(db, () => new([], null, null),
            [("fixture-editor", "Fixture app", 8d), ("Idle / Away", "Fixture app", 5d)],
            [(first.ProcessName, "Fixture app", 4d), (second.ProcessName, "Fixture app", 4d),
                (idle.ProcessName, "Fixture app", 5d)]);
    }

    [TestMethod]
    public void Reports_UnfinishedLegacyRowAndOpenAwayVisit_OnlyCountCurrentAwayVisit()
    {
        using var db = OpenDatabase();
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused, last_updated)
                VALUES ($date, 'Idle / Away', 'Idle / Away', $start, NULL, 600000, 1, $updated)
                """;
            insert.Parameters.AddWithValue("$date", Start.ToString("yyyy-MM-dd"));
            insert.Parameters.AddWithValue("$start", Start.ToString("o"));
            insert.Parameters.AddWithValue("$updated", Start.AddMinutes(10).ToString("o"));
            Assert.AreEqual(1, insert.ExecuteNonQuery());
        }

        var expected = new[] { ("Idle / Away", "Idle / Away", 31d) };
        AssertReports(db, () => new(
            [],
            OpenVisit("Idle / Away", "Idle / Away", Start.AddHours(1), 31, focused: false),
            null), expected, expected);

        var stored = db.GetRawRecordsForDateRange(Start.Date, Start.Date).Single();
        Assert.IsNull(stored.EndTime);
    }

    [TestMethod]
    public async Task Reports_BoundarySkewedLiveVisit_MatchesAppListUsageTimeAndCharts()
    {
        using var db = OpenDatabase();
        var writer = new UsageSliceWriter(db, (_, _, _) => { });
        var zone = TimeZoneInfo.Local;
        var today = Start.Date;
        var baseOffset = zone.GetUtcOffset(today.AddHours(10));
        var t0 = new DateTimeOffset(today.AddHours(10), baseOffset);

        var wall = t0;
        var mono = TimeSpan.Zero;
        using var tracker = new WindowTrackingService
        {
            ClockForTest = () => new WindowTrackingService.ClockReading(wall, mono, zone),
            TickCountForTest = () => (int)mono.TotalMilliseconds,
            ReadLastInputForTest = () => (true, (uint)mono.TotalMilliseconds),
            RequestMediaManagerForTest = () => Task.FromResult(new GlobalSystemMediaTransportControlsSessionManager()),
            ReadWindowOwnerForTest = h => ((uint)h, (uint)h)
        };
        tracker.UsageSliceFinalized += (_, s) => writer.Enqueue(s);

        try
        {
            tracker.StartTracking();
            tracker.ProcessWindowChangeForTest((IntPtr)1, 101, "AppA", "A");

            // 10s monotonic elapsed while wall clock nudged backward 200ms (routine NTP drift <= 1s).
            // StartSegment clamps AppB's StartTime forward to 10:00:10.000 so adjacent visits stay contiguous.
            mono += TimeSpan.FromSeconds(10);
            wall = t0 + TimeSpan.FromSeconds(9.8);
            tracker.ProcessWindowChangeForTest((IntPtr)2, 102, "AppB", "B");

            // 12s monotonic elapsed -> wall = 10:00:21.800, AppB EndTime = 10:00:22.000 > wall.
            mono += TimeSpan.FromSeconds(12);
            wall = t0 + TimeSpan.FromSeconds(21.8);
            tracker.PollForTest();

            Assert.IsTrue(await writer.WaitForDrainAsync());

            var live = tracker.CaptureLiveVisit(today);
            var pending = writer.SnapshotPending(today, today);
            var snapshot = new UsageReportSnapshot(pending, live, null);
            var hourlyRecords = new List<AppUsageRecord>();
            var listRows = db.GetDetailRecordsWithLive(today, snapshot, hourlyRecords, requireHistory: true)!;
            var dashboard = DashboardUsage.Calculate(hourlyRecords, today, today, wall.DateTime);
            var hourlyBins = ChartHelper.CalculateHourlyHours(dashboard.ActiveVisits, zone, wall.DateTime, out _);
            var dailyBars = ChartHelper.CalculateDailyHours(dashboard.ActiveVisits, today, 1, wall.DateTime);

            Assert.IsTrue(listRows.Any(r => r.ProcessName == "AppB"));
            Assert.IsTrue(dashboard.Visits.Any(r => r.ProcessName == "AppB"));
            Assert.AreEqual(22.0, listRows.Sum(r => r.Duration.TotalSeconds), 0.001);
            Assert.AreEqual(22.0, dashboard.Total.TotalSeconds, 0.001);
            Assert.AreEqual(22.0 / 3600.0, hourlyBins.Sum(), 1e-9);
            Assert.AreEqual(22.0 / 3600.0, dailyBars[0], 1e-9);
        }
        finally
        {
            writer.Stop();
        }
    }

    [TestMethod]
    public async Task Reports_BackwardClockSteppedLiveVisit_IncludesActiveAndIdleWhileRejectingInvalidRows()
    {
        using var db = OpenDatabase();
        var writer = new UsageSliceWriter(db, (_, _, _) => { });
        var zone = TimeZoneInfo.Local;
        var today = Start.Date;
        var baseOffset = zone.GetUtcOffset(today.AddHours(10));
        var t0 = new DateTimeOffset(today.AddHours(10), baseOffset);

        var wall = t0;
        var mono = TimeSpan.Zero;
        uint lastInputMs = 0;
        using var tracker = new WindowTrackingService
        {
            ClockForTest = () => new WindowTrackingService.ClockReading(wall, mono, zone),
            TickCountForTest = () => (int)mono.TotalMilliseconds,
            ReadLastInputForTest = () => (true, lastInputMs),
            RequestMediaManagerForTest = () => Task.FromResult(new GlobalSystemMediaTransportControlsSessionManager()),
            ReadWindowOwnerForTest = h => ((uint)h, (uint)h)
        };
        tracker.UsageSliceFinalized += (_, s) => writer.Enqueue(s);

        try
        {
            tracker.StartTracking();
            tracker.ProcessWindowChangeForTest((IntPtr)1, 101, "AppA", "A");

            // Manual 5-minute backward clock step on Today during an open active visit.
            mono += TimeSpan.FromSeconds(15);
            lastInputMs = (uint)mono.TotalMilliseconds;
            wall = t0 - TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(15);
            tracker.PollForTest();

            var activeSnap = new UsageReportSnapshot(writer.SnapshotPending(today, today), tracker.CaptureLiveVisit(today), null);
            var activeHourly = new List<AppUsageRecord>();
            var activeList = db.GetDetailRecordsWithLive(today, activeSnap, activeHourly, requireHistory: true)!;
            var activeUsage = DashboardUsage.Calculate(activeHourly, today, today, wall.DateTime);
            Assert.AreEqual(15.0, activeList.Sum(r => r.Duration.TotalSeconds), 0.001);
            Assert.AreEqual(15.0, activeUsage.Total.TotalSeconds, 0.001);
            Assert.AreEqual(15.0 / 3600.0, ChartHelper.CalculateHourlyHours(activeUsage.ActiveVisits, zone, wall.DateTime, out _).Sum(), 1e-9);
            Assert.AreEqual(15.0 / 3600.0, ChartHelper.CalculateDailyHours(activeUsage.ActiveVisits, today, 1, wall.DateTime)[0], 1e-9);

            // Enter Idle / Away (live _idleRecord has Id == 0 and IsFocused == false) while wall clock is still stepped back.
            mono += TimeSpan.FromSeconds(305);
            wall = t0 - TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(320);
            tracker.PollForTest();
            Assert.IsTrue(await writer.WaitForDrainAsync());

            var idleSnap = new UsageReportSnapshot(writer.SnapshotPending(today, today), tracker.CaptureLiveVisit(today), null);
            var idleHourly = new List<AppUsageRecord>();
            var idleList = db.GetDetailRecordsWithLive(today, idleSnap, idleHourly, requireHistory: true)!;
            var idleUsage = DashboardUsage.Calculate(idleHourly, today, today, wall.DateTime);
            Assert.IsTrue(idleList.Any(r => r.IsIdle && r.Duration >= TimeSpan.FromSeconds(300)));
            Assert.AreEqual(idleList.Where(r => r.IsIdle).Sum(r => r.Duration.TotalSeconds), idleUsage.IdleTotal.TotalSeconds, 0.001);
            Assert.AreEqual(15.0, idleUsage.Total.TotalSeconds, 0.001);

            // Future-day, null-EndTime, focused-stored, and non-positive-interval records must still be excluded.
            var invalid = new[]
            {
                new AppUsageRecord
                {
                    Id = 0, ProcessName = "FutureDay", Date = today.AddDays(1),
                    StartTime = today.AddDays(1).AddHours(9), EndTime = today.AddDays(1).AddHours(10),
                    _accumulatedDuration = TimeSpan.FromHours(1)
                },
                new AppUsageRecord
                {
                    Id = 0, ProcessName = "UnfinishedLive", Date = today,
                    StartTime = today.AddHours(9), EndTime = null, IsFocused = true,
                    _accumulatedDuration = TimeSpan.FromMinutes(10)
                },
                new AppUsageRecord
                {
                    Id = 99, ProcessName = "LegacyFocused", Date = today,
                    StartTime = today.AddHours(9), EndTime = today.AddHours(10), IsFocused = true,
                    _accumulatedDuration = TimeSpan.FromHours(1)
                },
                new AppUsageRecord
                {
                    Id = 0, ProcessName = "Inverted", Date = today,
                    StartTime = today.AddHours(10), EndTime = today.AddHours(9),
                    _accumulatedDuration = TimeSpan.FromHours(1)
                }
            };
            var rejected = DashboardUsage.Calculate(invalid, today, today.AddDays(2), wall.DateTime);
            Assert.AreEqual(TimeSpan.Zero, rejected.Total);
            Assert.IsEmpty(rejected.Visits);
        }
        finally
        {
            writer.Stop();
        }
    }

    private static void AssertReports(DatabaseService db, Func<UsageReportSnapshot> capture,
        (string, string, double)[] expectedApps, (string, string, double)[] expectedVisits, DateTime? selectedDay = null)
    {
        var day = selectedDay ?? Start.Date;
        var hourly = new List<AppUsageRecord>();
        var apps = db.GetDetailRecordsWithLive(day, capture(), hourly, requireHistory: true);
        var range = db.GetDashboardRecordsWithLive(day.AddDays(-1), day, capture());

        Assert.IsNotNull(apps);
        Assert.IsNotNull(range);
        CollectionAssert.AreEquivalent(expectedApps, Rows(apps));
        CollectionAssert.AreEquivalent(expectedVisits, Rows(hourly));
        CollectionAssert.AreEquivalent(expectedVisits, Rows(range));
        Assert.IsTrue(hourly.Concat(range).All(visit => visit.EndTime > visit.StartTime));
    }

    private static (string, string, double)[] Rows(IEnumerable<AppUsageRecord> records) =>
        records.Select(record => (record.ProcessName, record.DisplayName, record.Duration.TotalSeconds)).ToArray();

    private void InsertHistory(params (string Process, string Name, string Start, string End)[] visits)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration)
            VALUES ($day, $process, $name, $start, $end, 12000)
            """;
        var day = Start.ToString("yyyy-MM-dd");
        insert.Parameters.AddWithValue("$day", day);
        var process = insert.Parameters.Add("$process", SqliteType.Text);
        var name = insert.Parameters.Add("$name", SqliteType.Text);
        var start = insert.Parameters.Add("$start", SqliteType.Text);
        var end = insert.Parameters.Add("$end", SqliteType.Text);
        foreach (var visit in visits)
        {
            process.Value = visit.Process;
            name.Value = visit.Name;
            start.Value = day + visit.Start;
            end.Value = day + visit.End;
            insert.ExecuteNonQuery();
        }
    }

    private static UsageReportSnapshot.LiveVisit OpenVisit(string process, string app, DateTime start, int seconds,
        bool focused = true, UsageSlice? finalized = null)
    {
        var snapshot = new AppUsageRecord
        {
            ProcessName = process,
            ApplicationName = app,
            WindowTitle = "Fixture live window",
            StartTime = start,
            Date = start.Date,
            _accumulatedDuration = TimeSpan.FromSeconds(seconds)
        }.CreateSnapshot();
        snapshot.IsFocused = focused;
        return new(snapshot, finalized == null
            ? new TaskCompletionSource<UsageSlice?>().Task
            : Task.FromResult<UsageSlice?>(finalized));
    }
}
