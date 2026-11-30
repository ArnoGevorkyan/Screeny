using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class CalendarUsageTests : LedgerFixture
{
    [TestMethod]
    [DataRow(1, 1, 2025, 12, 26, DisplayName = "New year")]
    [DataRow(3, 9, 2026, 3, 3, DisplayName = "Spring-forward week")]
    [DataRow(11, 2, 2026, 10, 27, DisplayName = "Fall-back week")]
    public void GetRawRecordsForDateRange_SelectedDayOrWeek_ReadsInclusiveCalendarDates(
        int month, int day, int firstYear, int firstMonth, int firstDay)
    {
        using var db = OpenDatabase();
        var today = new DateTime(2026, month, day);
        var yesterday = today.AddDays(-1);
        var weekStart = new DateTime(firstYear, firstMonth, firstDay);

        for (int offset = -1; offset <= 7; offset++)
        {
            var midday = weekStart.AddDays(offset).AddHours(12);
            var slice = CreateSlice("fixture-editor", midday, (offset + 2) * 60);
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice));
        }

        AssertReport(today, today, [today], totalMinutes: 8, averageMinutes: 8);
        AssertReport(yesterday, yesterday, [yesterday], totalMinutes: 7, averageMinutes: 7);
        AssertReport(weekStart, today, Enumerable.Range(0, 7).Select(offset => weekStart.AddDays(offset)).ToArray(),
            totalMinutes: 35, averageMinutes: 5);

        void AssertReport(DateTime start, DateTime end, DateTime[] expectedDays, int totalMinutes, int averageMinutes)
        {
            var records = db.GetRawRecordsForDateRange(start, end);
            var report = DashboardUsage.Calculate(records, start, end, today.AddHours(23));
            CollectionAssert.AreEqual(expectedDays, records.Select(record => record.Date).ToArray());
            Assert.AreEqual(TimeSpan.FromMinutes(totalMinutes), report.Total);
            Assert.AreEqual(TimeSpan.FromMinutes(averageMinutes), report.DailyAverage);
        }
    }

    [TestMethod]
    [DataRow(3, 8, false)]
    [DataRow(11, 1, false)]
    [DataRow(3, 8, true)]
    [DataRow(11, 1, true)]
    public async Task StopTracking_VisitCrossesLocalMidnight_ReportsBothDays(int month, int day, bool tickAfterMidnight)
    {
        var midnight = new DateTime(2026, month, day, 0, 0, 0, DateTimeKind.Local);
        var now = midnight.AddSeconds(-11);
        using var db = OpenDatabase();
        using var tracker = new WindowTrackingService { ClockForTest = () => now };
        var writer = new UsageSliceWriter(db, (_, _, _) => { });
        var finalized = new List<UsageSlice>();
        tracker.UsageSliceFinalized += (_, slice) =>
        {
            finalized.Add(slice);
            writer.Enqueue(slice);
        };

        try
        {
            tracker.StartTracking();
            tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Fixture document");
            if (tickAfterMidnight)
            {
                now = midnight.AddSeconds(5);
                tracker.UpdateFocusedRecordForTest(now);
                Assert.HasCount(1, finalized);
            }
            now = midnight.AddSeconds(19);
            tracker.StopTracking();

            Assert.HasCount(2, finalized);
            Assert.IsTrue(await writer.WaitForDrainAsync());
            var previousDay = midnight.AddDays(-1);
            var before = db.GetRawRecordsForDateRange(previousDay, previousDay).Single();
            var after = db.GetRawRecordsForDateRange(midnight, midnight).Single();
            Assert.AreEqual((previousDay, midnight.AddSeconds(-11), midnight, TimeSpan.FromSeconds(11)),
                (before.Date, before.StartTime, before.EndTime!.Value, before.Duration));
            Assert.AreEqual((midnight, midnight, now, TimeSpan.FromSeconds(19)),
                (after.Date, after.StartTime, after.EndTime!.Value, after.Duration));

            var report = DashboardUsage.Calculate([before, after], previousDay, midnight, now);
            Assert.AreEqual(TimeSpan.FromSeconds(30), report.Total);
            Assert.AreEqual(TimeSpan.FromSeconds(15), report.DailyAverage);
        }
        finally
        {
            writer.Stop();
        }
    }
}
