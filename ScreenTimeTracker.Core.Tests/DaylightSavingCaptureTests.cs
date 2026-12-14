using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class DaylightSavingCaptureTests : LedgerFixture
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LongVisit_LiveAndReopened_PreservesElapsedTime(bool idle)
    {
        var start = new DateTimeOffset(Start.Date.AddHours(1));
        var now = start;
        var expected = TimeSpan.FromHours(18);
        using (var db = OpenDatabase())
        using (var tracker = new WindowTrackingService { ClockForTest = () => new(now, now - start) })
        {
            var writer = new UsageSliceWriter(db, (_, _, _) => { });
            tracker.UsageSliceFinalized += (_, slice) => writer.Enqueue(slice);
            try
            {
                tracker.StartTracking();
                if (idle)
                    tracker.ApplyIdleStateForTest(true);
                else
                    tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Fixture document");

                for (int hour = 1; hour <= 18; hour++)
                {
                    now = TimeZoneInfo.ConvertTime(start.AddHours(hour), TimeZoneInfo.Local);
                    tracker.ApplyIdleStateForTest(idle);
                }

                var snapshot = tracker.CaptureLiveVisit(start.Date)?.UnrepresentedRecord;
                Assert.IsNotNull(snapshot);
                Assert.AreEqual(expected, snapshot.Duration);
                Assert.IsEmpty(db.GetRawRecordsForDateRange(start.Date, start.Date));

                tracker.StopTracking();
                tracker.StopTracking();
                Assert.IsTrue(await writer.WaitForDrainAsync());
            }
            finally
            {
                writer.Stop();
            }
        }

        using var reopened = OpenDatabase();
        var saved = reopened.GetRawRecordsForDateRange(start.Date, start.Date).Single();
        Assert.AreEqual(expected, saved.Duration);
        Assert.AreEqual(expected, saved.EndTime - saved.StartTime);
    }

    [TestMethod]
    [DataRow("2026-03-08T01:50:00-05:00", "2026-03-08T03:10:00-04:00")]
    [DataRow("2026-11-01T01:50:00-04:00", "2026-11-01T01:10:00-05:00")]
    public async Task StopTracking_VisitAcrossOffsetChange_SavesElapsedTime(string from, string until)
    {
        var start = DateTimeOffset.Parse(from, CultureInfo.InvariantCulture);
        var end = DateTimeOffset.Parse(until, CultureInfo.InvariantCulture);
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var now = start;
        using (var db = OpenDatabase())
        using (var tracker = new WindowTrackingService { ClockForTest = () => new(now, now - start, zone) })
        {
            var writer = new UsageSliceWriter(db, (_, _, _) => { });
            tracker.UsageSliceFinalized += (_, slice) => writer.Enqueue(slice);
            try
            {
                tracker.StartTracking();
                tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Fixture document");
                now = end;
                tracker.StopTracking();
                tracker.StopTracking();
                Assert.IsTrue(await writer.WaitForDrainAsync());
            }
            finally
            {
                writer.Stop();
            }
        }

        using var connection = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT date, start_time, end_time, duration FROM app_usage";
        using var rows = command.ExecuteReader();
        Assert.IsTrue(rows.Read(), "No finalized visit was saved.");
        Assert.AreEqual(1_200_000L, rows.GetInt64(3));
        Assert.AreEqual(start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), rows.GetString(0));
        Assert.AreEqual(start.ToString("o"), rows.GetString(1));
        Assert.AreEqual(end.ToString("o"), rows.GetString(2));
        Assert.IsFalse(rows.Read(), "Stopping twice saved the visit twice.");
    }

    [TestMethod]
    [DataRow(3, 8)]
    [DataRow(11, 1)]
    public void StopTracking_CrossesMidnightBeforeClockChange_SplitsAtLocalDayBoundary(int month, int day)
    {
        var midnight = new DateTime(2026, month, day, 0, 0, 0, DateTimeKind.Local);
        var start = new DateTimeOffset(midnight.AddMinutes(-10));
        var end = new DateTimeOffset(midnight.AddHours(3).AddMinutes(10));
        var now = start;
        using var tracker = new WindowTrackingService { ClockForTest = () => new(now, now - start) };
        var slices = new List<UsageSlice>();
        tracker.UsageSliceFinalized += (_, slice) => slices.Add(slice);
        tracker.StartTracking();
        tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Fixture document");
        now = end;
        tracker.StopTracking();

        Assert.HasCount(2, slices);
        Assert.AreEqual(start.Date, slices[0].Date);
        Assert.AreEqual(end.Date, slices[1].Date);
        Assert.AreEqual(new DateTimeOffset(midnight), slices[0].EndTime);
        Assert.AreEqual(slices[0].EndTime, slices[1].StartTime);
        Assert.AreEqual(TimeSpan.FromMinutes(10), slices[0].Duration);
        Assert.AreEqual(end - start, slices[0].Duration + slices[1].Duration);
    }

    [TestMethod]
    public void StopTracking_MidnightDstSpringForward_SplitsAtFirstInstantOfNextDay()
    {
        var havana = TimeZoneInfo.FindSystemTimeZoneById("America/Havana");
        var start = new DateTimeOffset(2026, 3, 7, 23, 50, 0, TimeSpan.FromHours(-5));
        var now = start;
        using var tracker = new WindowTrackingService { ClockForTest = () => new(now, now - start, havana) };
        var slices = new List<UsageSlice>();
        tracker.UsageSliceFinalized += (_, slice) => slices.Add(slice);

        tracker.StartTracking();
        tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Fixture document");
        now = TimeZoneInfo.ConvertTime(start.AddMinutes(15), havana);
        tracker.StopTracking();

        Assert.HasCount(2, slices);
        Assert.AreEqual(new DateTime(2026, 3, 7), slices[0].Date);
        Assert.AreEqual(new DateTimeOffset(2026, 3, 8, 1, 0, 0, TimeSpan.FromHours(-4)), slices[0].EndTime);
        Assert.AreEqual(TimeSpan.FromMinutes(10), slices[0].Duration);
        Assert.AreEqual(new DateTime(2026, 3, 8), slices[1].Date);
        Assert.AreEqual(slices[0].EndTime, slices[1].StartTime);
        Assert.AreEqual(TimeSpan.FromMinutes(5), slices[1].Duration);
    }
}
