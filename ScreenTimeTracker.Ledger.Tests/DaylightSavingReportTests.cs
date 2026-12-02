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
    }

    private static UsageSlice MakeSlice(DateTimeOffset from, DateTimeOffset until)
    {
        Assert.IsTrue(UsageSlice.TryCreate("fixture-editor", "Fixture editor", "", from, until, until - from, out var slice));
        Assert.IsNotNull(slice);
        return slice;
    }
}
