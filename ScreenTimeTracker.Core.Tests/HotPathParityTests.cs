using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Tests;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class HotPathParityTests
{
    [TestMethod]
    public void DynamicTimeZoneInformation_Layout_MatchesWin32StructSize()
    {
        Assert.AreEqual(432, WindowTrackingService.DynamicTimeZoneInfoSize);
    }

    [TestMethod]
    public void DashboardUsage_WideDateSpanAndWindowHandles_PreservesTotalsAverageAndPreferredRecord()
    {
        var start = new DateTime(2010, 1, 1);
        var end = new DateTime(2026, 12, 31); // > 4096 days: exercises overflow active-day tracking
        var now = end.AddDays(1);

        var preferred = new AppUsageRecord
        {
            Id = 2, ProcessName = "code (x64)", ApplicationName = "Visual Studio Code",
            WindowHandle = (IntPtr)42, Date = start.AddDays(5000),
            StartTime = start.AddDays(5000).AddHours(10), EndTime = start.AddDays(5000).AddHours(10).AddSeconds(30),
            _accumulatedDuration = TimeSpan.FromSeconds(30)
        };
        var records = new[]
        {
            new AppUsageRecord
            {
                Id = 1, ProcessName = "Code", ApplicationName = "Visual Studio Code",
                Date = start, StartTime = start.AddHours(9), EndTime = start.AddHours(9).AddSeconds(20),
                _accumulatedDuration = TimeSpan.FromSeconds(20)
            },
            preferred,
            new AppUsageRecord
            {
                Id = 3, ProcessName = "Idle / Away", ApplicationName = "Idle / Away",
                Date = start, StartTime = start.AddHours(11), EndTime = start.AddHours(11).AddSeconds(60),
                _accumulatedDuration = TimeSpan.FromSeconds(60)
            },
            new AppUsageRecord
            {
                Id = 4, ProcessName = "dwm", ApplicationName = "Desktop Window Manager",
                Date = start, StartTime = start.AddHours(12), EndTime = start.AddHours(12).AddSeconds(90),
                _accumulatedDuration = TimeSpan.FromSeconds(90)
            }
        };

        // Pass as non-List IEnumerable to exercise fallback enumerable path too
        var report = LegacyReport.Calculate(records.Select(r => r), start, end, now);
        Assert.AreEqual(TimeSpan.FromSeconds(50), report.Total);
        Assert.AreEqual(TimeSpan.FromSeconds(25), report.DailyAverage);
        Assert.AreEqual(TimeSpan.FromSeconds(60), report.IdleTotal);
        Assert.HasCount(3, report.Visits);

        var listed = LegacyReport.ListedApps(report.Visits).ToList();
        CollectionAssert.AreEqual(new[] { "Idle / Away", "Code" }, listed.Select(x => x.ProcessName).ToArray());
        Assert.AreSame(preferred, listed[1].Record);

        var mostUsed = LegacyReport.RankApps(report.ActiveVisits).First();
        Assert.AreEqual("Code", mostUsed.ProcessName);
        Assert.AreEqual(TimeSpan.FromSeconds(50), mostUsed.Duration);
        Assert.AreSame(preferred, mostUsed.Record);
    }

    [TestMethod]
    public void WindowTrackingService_PollsWithoutSubscribers_UpdatesOpenRecordCleanly()
    {
        int tick = 10_000;
        var start = new DateTimeOffset(2026, 5, 20, 9, 0, 0, TimeSpan.Zero);
        using var tracker = new WindowTrackingService
        {
            ClockForTest = () => new(start.AddMilliseconds(tick - 10_000), TimeSpan.FromMilliseconds(tick - 10_000)),
            ReadLastInputForTest = () => (true, (uint)(tick - 100)),
            TickCountForTest = () => tick
        };
        var finalized = new List<UsageSlice>();
        tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);

        tracker.StartTracking();
        tracker.ProcessWindowChangeForTest((IntPtr)1, 100, "fixture-editor", "Doc");
        for (int i = 0; i < 10; i++)
        {
            tick += 500;
            tracker.PollForTest();
        }
        Assert.AreEqual(TimeSpan.FromSeconds(5), tracker.CurrentRecord?.Duration);
        tracker.StopTracking();

        Assert.HasCount(1, finalized);
        Assert.AreEqual(TimeSpan.FromSeconds(5), finalized[0].Duration);
    }
}
