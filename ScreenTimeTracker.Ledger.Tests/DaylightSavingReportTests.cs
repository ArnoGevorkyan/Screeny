using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Ledger.Tests;

[TestClass]
public sealed class DaylightSavingReportTests : LedgerFixture
{
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    [TestMethod]
    [DataRow("2026-03-08T01:50:00-05:00", "2026-03-08T03:10:00-04:00", 3, false)]
    [DataRow("2026-11-01T01:50:00-04:00", "2026-11-01T01:10:00-05:00", 1, true)]
    public void Reports_VisitCrossesDstTransition_CountsOneTwentyMinuteVisit(
        string start, string end, int secondHour, bool repeated)
    {
        var from = DateTimeOffset.Parse(start, CultureInfo.InvariantCulture);
        var until = DateTimeOffset.Parse(end, CultureInfo.InvariantCulture);
        var day = from.Date;
        var slice = MakeSlice(from, until);
        using var db = OpenDatabase();
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice));

        var hourly = new List<AppUsageRecord>();
        var apps = db.GetDetailRecordsWithLive(day, SnapshotWithCopies(), hourly, requireHistory: true);
        Assert.AreEqual(TimeSpan.FromMinutes(20), apps!.Single().Duration);
        var refresh = db.GetDashboardRecordsWithLive(day, day, SnapshotWithCopies());
        foreach (var input in new[] { hourly, refresh! })
        {
            var report = DashboardUsage.Calculate(input, day, day, day.AddDays(1));
            Assert.HasCount(1, report.Visits);
            Assert.AreEqual(TimeSpan.FromMinutes(20), report.Total);
            var plotted = UsageIntervals.HourlyHours(report.Visits, Eastern, day.AddDays(1));
            Assert.HasCount(2, plotted);
            Assert.AreEqual(10, plotted[(1, false)] * 60, 0.0001);
            Assert.AreEqual(10, plotted[(secondHour, repeated)] * 60, 0.0001);
        }

        UsageReportSnapshot SnapshotWithCopies() => new([slice],
            new(new AppUsageRecord
            {
                ProcessName = slice.ProcessName,
                StartTime = from.DateTime,
                Date = day,
                _accumulatedDuration = TimeSpan.FromMinutes(15)
            }, Task.FromResult<UsageSlice?>(slice)), null);
    }

    [TestMethod]
    public void HourlyReport_SameClockTimesInBothOccurrences_MergesOnlyRealOverlaps()
    {
        var first = new DateTimeOffset(2026, 11, 1, 1, 10, 0, TimeSpan.FromHours(-4));
        var second = first.AddHours(1).ToOffset(TimeSpan.FromHours(-5));
        using var db = OpenDatabase();
        foreach (var start in new[] { first, first.AddMinutes(5), second })
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(MakeSlice(start, start.AddMinutes(20))));

        var hourly = new List<AppUsageRecord>();
        db.GetDetailRecordsWithLive(first.Date, new([], null, null), hourly, requireHistory: true);
        var plotted = UsageIntervals.HourlyHours(hourly, Eastern, first.Date.AddDays(1));
        Assert.HasCount(2, plotted);
        Assert.AreEqual(25, plotted[(1, false)] * 60, 0.0001);
        Assert.AreEqual(20, plotted[(1, true)] * 60, 0.0001);
    }

    [TestMethod]
    public void HourlyReport_OffsetlessRows_RetainsWallTimeAndStoredDuration()
    {
        var day = new DateTime(2026, 3, 8);
        using var db = OpenDatabase();
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO app_usage (date, process_name, start_time, end_time, duration, is_focused)
            VALUES ('2026-03-08', 'fixture-editor', '2026-03-08T01:50:00', '2026-03-08T03:10:00', 1200000, 0)
            """;
        Assert.AreEqual(1, insert.ExecuteNonQuery());

        var hourly = new List<AppUsageRecord>();
        db.GetDetailRecordsWithLive(day, new([], null, null), hourly, requireHistory: true);
        var report = DashboardUsage.Calculate(hourly, day, day, day.AddDays(1));
        Assert.AreEqual(TimeSpan.FromMinutes(20), report.Total);
        var plotted = UsageIntervals.HourlyHours(report.Visits, Eastern, day.AddDays(1));
        Assert.HasCount(3, plotted);
        Assert.AreEqual(10, plotted[(1, false)] * 60, 0.0001);
        Assert.AreEqual(60, plotted[(2, false)] * 60, 0.0001);
        Assert.AreEqual(10, plotted[(3, false)] * 60, 0.0001);
        var daily = ChartHelper.CalculateDailyHours(report.Visits, day, 1, day.AddDays(1));
        Assert.AreEqual(20.0 / 60.0, daily[0], 1e-9);
    }

    [TestMethod]
    public void DailyRangeChart_FallBackAndSpringForwardVisits_PreservesRealElapsedHoursAndDisjointOccurrences()
    {
        // Fall-back visit (01:50 EDT -> 01:10 EST = 20m) where local EndTime (01:10) <= local StartTime (01:50).
        var fallBackDay = new DateTime(2026, 11, 1);
        var fallShortStart = new DateTimeOffset(2026, 11, 1, 1, 50, 0, TimeSpan.FromHours(-4));
        var fallShortEnd = new DateTimeOffset(2026, 11, 1, 1, 10, 0, TimeSpan.FromHours(-5));

        using (var db = OpenDatabase())
        {
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(MakeSlice(fallShortStart, fallShortEnd)));
            var rows = db.GetRawRecordsForDateRange(fallBackDay, fallBackDay);
            Assert.HasCount(1, rows);
            // Force Eastern wall times on StartTime/EndTime so the test catches wall-clock drop regardless of host TZ.
            rows[0].StartTime = fallShortStart.DateTime;
            rows[0].EndTime = fallShortEnd.DateTime;

            var usage = DashboardUsage.Calculate(rows, fallBackDay, fallBackDay, fallBackDay.AddDays(1));
            var daily = ChartHelper.CalculateDailyHours(usage.ActiveVisits, fallBackDay, 1, fallBackDay.AddDays(1));
            Assert.AreEqual(20.0 / 60.0, daily[0], 1e-9);
        }

        // Fall-back spanning 2h (01:00 EDT -> 02:00 EST) and spring-forward spanning 1h (01:30 EST -> 03:30 EDT).
        var springDay = new DateTime(2026, 3, 8);
        var fallSpan = new AppUsageRecord
        {
            Id = 1, ProcessName = "fixture-editor", Date = fallBackDay,
            StartTime = new DateTime(2026, 11, 1, 1, 0, 0),
            EndTime = new DateTime(2026, 11, 1, 2, 0, 0),
            CapturedInterval = (
                new DateTimeOffset(2026, 11, 1, 1, 0, 0, TimeSpan.FromHours(-4)),
                new DateTimeOffset(2026, 11, 1, 2, 0, 0, TimeSpan.FromHours(-5))),
            _accumulatedDuration = TimeSpan.FromHours(2)
        };
        var springSpan = new AppUsageRecord
        {
            Id = 2, ProcessName = "fixture-editor", Date = springDay,
            StartTime = new DateTime(2026, 3, 8, 1, 30, 0),
            EndTime = new DateTime(2026, 3, 8, 3, 30, 0),
            CapturedInterval = (
                new DateTimeOffset(2026, 3, 8, 1, 30, 0, TimeSpan.FromHours(-5)),
                new DateTimeOffset(2026, 3, 8, 3, 30, 0, TimeSpan.FromHours(-4))),
            _accumulatedDuration = TimeSpan.FromHours(1)
        };
        Assert.AreEqual(2.0, ChartHelper.CalculateDailyHours([fallSpan], fallBackDay, 1, fallBackDay.AddDays(1))[0], 1e-9);
        Assert.AreEqual(1.0, ChartHelper.CalculateDailyHours([springSpan], springDay, 1, springDay.AddDays(1))[0], 1e-9);

        // Two disjoint 20m visits at the same wall clock (01:10..01:30) in 1st and 2nd occurrence of 1 AM,
        // plus one real 15m overlap in the 1st occurrence (01:15..01:35 -> 25m merged + 20m disjoint = 45m).
        var firstOccA = new DateTimeOffset(2026, 11, 1, 1, 10, 0, TimeSpan.FromHours(-4));
        var firstOccB = new DateTimeOffset(2026, 11, 1, 1, 15, 0, TimeSpan.FromHours(-4));
        var secondOcc = new DateTimeOffset(2026, 11, 1, 1, 10, 0, TimeSpan.FromHours(-5));
        var repeatedRows = new[]
        {
            new AppUsageRecord
            {
                Id = 1, ProcessName = "fixture-editor", Date = fallBackDay,
                StartTime = firstOccA.DateTime, EndTime = firstOccA.AddMinutes(20).DateTime,
                CapturedInterval = (firstOccA, firstOccA.AddMinutes(20)),
                _accumulatedDuration = TimeSpan.FromMinutes(20)
            },
            new AppUsageRecord
            {
                Id = 2, ProcessName = "fixture-editor", Date = fallBackDay,
                StartTime = firstOccB.DateTime, EndTime = firstOccB.AddMinutes(20).DateTime,
                CapturedInterval = (firstOccB, firstOccB.AddMinutes(20)),
                _accumulatedDuration = TimeSpan.FromMinutes(20)
            },
            new AppUsageRecord
            {
                Id = 3, ProcessName = "fixture-editor", Date = fallBackDay,
                StartTime = secondOcc.DateTime, EndTime = secondOcc.AddMinutes(20).DateTime,
                CapturedInterval = (secondOcc, secondOcc.AddMinutes(20)),
                _accumulatedDuration = TimeSpan.FromMinutes(20)
            }
        };
        Assert.AreEqual(45.0 / 60.0, ChartHelper.CalculateDailyHours(repeatedRows, fallBackDay, 1, fallBackDay.AddDays(1))[0], 1e-9);

        // Offset-less legacy fall-back rows (no CapturedInterval) must still use stored Duration.
        var legacyFallShort = new AppUsageRecord
        {
            Id = 4, ProcessName = "fixture-editor", Date = fallBackDay,
            StartTime = new DateTime(2026, 11, 1, 1, 50, 0),
            EndTime = new DateTime(2026, 11, 1, 1, 10, 0),
            _accumulatedDuration = TimeSpan.FromMinutes(20)
        };
        var legacyFallSpan = new AppUsageRecord
        {
            Id = 5, ProcessName = "fixture-editor", Date = fallBackDay,
            StartTime = new DateTime(2026, 11, 1, 1, 0, 0),
            EndTime = new DateTime(2026, 11, 1, 2, 0, 0),
            _accumulatedDuration = TimeSpan.FromHours(2)
        };
        Assert.AreEqual(20.0 / 60.0, ChartHelper.CalculateDailyHours([legacyFallShort], fallBackDay, 1, fallBackDay.AddDays(1))[0], 1e-9);
        Assert.AreEqual(2.0, ChartHelper.CalculateDailyHours([legacyFallSpan], fallBackDay, 1, fallBackDay.AddDays(1))[0], 1e-9);
    }

    [TestMethod]
    public void DailyRangeChart_CrossTimeZoneHistory_UsesRecordedDateBucket()
    {
        var recordedDay = new DateTime(2026, 12, 10);
        var start = new DateTimeOffset(2026, 12, 10, 20, 0, 0, TimeSpan.FromHours(-5));
        var end = new DateTimeOffset(2026, 12, 10, 22, 0, 0, TimeSpan.FromHours(-5));

        using var db = OpenDatabase();
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(MakeSlice(start, end)));
        var rows = db.GetRawRecordsForDateRange(recordedDay, recordedDay);
        // Simulate viewing from UTC where local StartTime falls on Dec 11 (01:00..03:00Z).
        rows[0].StartTime = start.UtcDateTime;
        rows[0].EndTime = end.UtcDateTime;

        var bars = ChartHelper.CalculateDailyHours(rows, recordedDay, 2, recordedDay.AddDays(2));
        Assert.AreEqual(2.0, bars[0], 1e-9);
        Assert.AreEqual(0.0, bars[1], 1e-9);
    }

    [TestMethod]
    [DataRow("America/Havana", 2026, 3, 7)]
    [DataRow("America/Santiago", 2026, 9, 5)]
    public void HourlyReport_MidnightDstSpringForward_BinsFinalizedSliceBeforeJump(
        string zoneId, int year, int month, int dayOfMonth)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var day = new DateTime(year, month, dayOfMonth);
        var end = FirstInstantOfDay(day.AddDays(1), zone);
        var start = TimeZoneInfo.ConvertTime(end.AddMinutes(-10), zone);
        Assert.AreEqual(day, start.Date);
        Assert.IsGreaterThan(TimeSpan.Zero, end.TimeOfDay, "Expected midnight spring-forward jump on Day+1.");
        if (zoneId == "America/Havana")
            Assert.AreEqual(TimeSpan.FromHours(1), end.TimeOfDay);

        var slice = MakeSlice(start, end);
        using var db = OpenDatabase();
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice));
        var rows = db.GetRawRecordsForDateRange(day, day);
        var report = DashboardUsage.Calculate(rows, day, day, day.AddDays(1));
        Assert.AreEqual(TimeSpan.FromMinutes(10), report.Total);

        var inZone = UsageIntervals.HourlyHours(report.ActiveVisits, zone, day.AddDays(1));
        Assert.HasCount(1, inZone);
        Assert.AreEqual(10, inZone[(23, false)] * 60, 0.0001);
        var chartInZone = ChartHelper.CalculateHourlyHours(report.ActiveVisits, zone, day.AddDays(1), out var chartHasZone);
        Assert.IsTrue(chartHasZone[23 << 1]);
        Assert.AreEqual(10, chartInZone[23 << 1] * 60, 0.0001);
        Assert.AreEqual(10, chartInZone.Sum() * 60, 0.0001);

        var inUtc = UsageIntervals.HourlyHours(report.ActiveVisits, TimeZoneInfo.Utc, day.AddDays(1));
        Assert.AreEqual(10, inUtc.Values.Sum() * 60, 0.0001);
        var chartInUtc = ChartHelper.CalculateHourlyHours(report.ActiveVisits, TimeZoneInfo.Utc, day.AddDays(1), out _);
        Assert.AreEqual(10, chartInUtc.Sum() * 60, 0.0001);
    }

    [TestMethod]
    public void HourlyReport_MidnightDstFallBack_SeparatesFirstAndRepeatedMidnightHour()
    {
        var midnightDst = TimeZoneInfo.CreateCustomTimeZone(
            "Fixture-Midnight-DST",
            TimeSpan.FromHours(-5),
            "Fixture-Midnight-DST",
            "Fixture-Midnight-DST",
            "Fixture-Midnight-DST",
            [
                TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                    new DateTime(2026, 1, 1),
                    new DateTime(2026, 12, 31),
                    TimeSpan.FromHours(1),
                    TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), 3, 8),
                    TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 1, 0, 0), 11, 1))
            ]);
        var start = new DateTimeOffset(2026, 11, 1, 0, 50, 0, TimeSpan.FromHours(-4));
        var end = new DateTimeOffset(2026, 11, 1, 0, 10, 0, TimeSpan.FromHours(-5));
        var day = start.Date;

        using var db = OpenDatabase();
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(MakeSlice(start, end)));
        var rows = db.GetRawRecordsForDateRange(day, day);
        var report = DashboardUsage.Calculate(rows, day, day, day.AddDays(1));
        var plotted = UsageIntervals.HourlyHours(report.ActiveVisits, midnightDst, day.AddDays(1));

        Assert.HasCount(2, plotted);
        Assert.AreEqual(10, plotted[(0, false)] * 60, 0.0001);
        Assert.AreEqual(10, plotted[(0, true)] * 60, 0.0001);
        var chartPlotted = ChartHelper.CalculateHourlyHours(report.ActiveVisits, midnightDst, day.AddDays(1), out var chartHasSlot);
        Assert.IsTrue(chartHasSlot[0]);
        Assert.IsTrue(chartHasSlot[1]);
        Assert.AreEqual(10, chartPlotted[0] * 60, 0.0001);
        Assert.AreEqual(10, chartPlotted[1] * 60, 0.0001);
    }

    [TestMethod]
    public void HourlyReport_CrossTimeZoneViewing_BinsSliceCrossingViewerMidnight()
    {
        var start = new DateTimeOffset(2026, 12, 10, 18, 0, 0, TimeSpan.FromHours(-5));
        var end = new DateTimeOffset(2026, 12, 10, 20, 0, 0, TimeSpan.FromHours(-5));
        var overlapStart = new DateTimeOffset(2026, 12, 10, 19, 15, 0, TimeSpan.FromHours(-5));
        var overlapEnd = new DateTimeOffset(2026, 12, 10, 20, 30, 0, TimeSpan.FromHours(-5));
        var day = start.Date;

        using var db = OpenDatabase();
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(MakeSlice(start, end)));
        var rows = db.GetRawRecordsForDateRange(day, day);
        var report = DashboardUsage.Calculate(rows, day, day, day.AddDays(1));
        Assert.AreEqual(TimeSpan.FromHours(2), report.Total);

        var plotted = UsageIntervals.HourlyHours(report.ActiveVisits, TimeZoneInfo.Utc, day.AddDays(1));
        Assert.HasCount(2, plotted);
        Assert.AreEqual(1.0, plotted[(23, false)], 0.0001);
        Assert.AreEqual(1.0, plotted[(0, false)], 0.0001);
        var chartPlotted = ChartHelper.CalculateHourlyHours(report.ActiveVisits, TimeZoneInfo.Utc, day.AddDays(1), out var chartHasSlot);
        Assert.IsTrue(chartHasSlot[23 << 1] && chartHasSlot[0]);
        Assert.AreEqual(1.0, chartPlotted[23 << 1], 0.0001);
        Assert.AreEqual(1.0, chartPlotted[0], 0.0001);

        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(MakeSlice(overlapStart, overlapEnd)));
        var mergedReport = DashboardUsage.Calculate(db.GetRawRecordsForDateRange(day, day), day, day, day.AddDays(1));
        var merged = UsageIntervals.HourlyHours(mergedReport.ActiveVisits, TimeZoneInfo.Utc, day.AddDays(1));
        Assert.HasCount(3, merged);
        Assert.AreEqual(1.0, merged[(23, false)], 0.0001);
        Assert.AreEqual(1.0, merged[(0, false)], 0.0001);
        Assert.AreEqual(0.5, merged[(1, false)], 0.0001);
        var chartMerged = ChartHelper.CalculateHourlyHours(mergedReport.ActiveVisits, TimeZoneInfo.Utc, day.AddDays(1), out _);
        Assert.AreEqual(1.0, chartMerged[23 << 1], 0.0001);
        Assert.AreEqual(1.0, chartMerged[0], 0.0001);
        Assert.AreEqual(0.5, chartMerged[1 << 1], 0.0001);
    }

    [TestMethod]
    [DataRow("America/Havana", "2026-03-07T23:50:00-05:00", "2026-03-08T01:05:00-04:00")]
    [DataRow("America/New_York", "2026-03-08T00:00:00-05:00", "2026-03-09T01:00:00-04:00")]
    [DataRow("UTC", "2026-05-20T01:00:00+00:00", "2026-05-21T04:00:00+00:00")]
    [DataRow("America/New_York", "2026-05-20T01:00:00+00:00", "2026-05-21T04:00:00+00:00")]
    [DataRow("UTC", "2026-05-20T10:00:00+00:00", "2026-05-20T10:00:00+00:00")]
    public void HourlyReport_MultiDayOrNonPositiveCapturedInterval_RemainsExcluded(
        string zoneId, string fromText, string untilText)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var start = DateTimeOffset.Parse(fromText, CultureInfo.InvariantCulture);
        var end = DateTimeOffset.Parse(untilText, CultureInfo.InvariantCulture);
        var record = new AppUsageRecord
        {
            Id = 1,
            ProcessName = "fixture-editor",
            Date = start.Date,
            StartTime = start.DateTime,
            EndTime = end.DateTime,
            CapturedInterval = (start, end),
            _accumulatedDuration = end > start ? end - start : TimeSpan.Zero
        };

        var plotted = UsageIntervals.HourlyHours([record], zone, start.Date.AddDays(2));
        Assert.IsEmpty(plotted);
        var chartPlotted = ChartHelper.CalculateHourlyHours([record], zone, start.Date.AddDays(2), out var chartHasSlot);
        Assert.IsTrue(chartHasSlot.All(s => !s));
        Assert.AreEqual(0.0, chartPlotted.Sum(), 0.0);
    }

    private static DateTimeOffset FirstInstantOfDay(DateTime localDay, TimeZoneInfo zone)
    {
        var probe = new DateTimeOffset(localDay, TimeSpan.Zero).AddHours(-16);
        long lo = probe.UtcTicks;
        long hi = probe.AddHours(32).UtcTicks;
        while (hi - lo > 1)
        {
            long mid = lo + (hi - lo) / 2;
            if (TimeZoneInfo.ConvertTime(new DateTimeOffset(mid, TimeSpan.Zero), zone).Date < localDay.Date)
                lo = mid;
            else
                hi = mid;
        }
        return TimeZoneInfo.ConvertTime(new DateTimeOffset(hi, TimeSpan.Zero), zone);
    }

    private static UsageSlice MakeSlice(DateTimeOffset from, DateTimeOffset until)
    {
        Assert.IsTrue(UsageSlice.TryCreate("fixture-editor", "Fixture editor", "", from, until, until - from, out var slice));
        Assert.IsNotNull(slice);
        return slice;
    }
}
