using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class TimeFormatterTests
{
    [TestMethod]
    public void DurationFormatting_Boundaries_PreservesSummaryAndRowText()
    {
        var cases = new (TimeSpan Duration, string Summary, string Row)[]
        {
            (TimeSpan.Zero, "0s", "0s"),
            (TimeSpan.FromSeconds(59), "59s", "59s"),
            (TimeSpan.FromSeconds(61), "1m 1s", "1m 1s"),
            (TimeSpan.FromSeconds(3601), "1h 0m 1s", "1h 0m 1s"),
            (TimeSpan.FromSeconds(90061), "1d 1h 1m", "25h 1m 1s"),
            (TimeSpan.FromDays(366), "365d 0h 0m", "8784h 0m 0s"),
            (TimeSpan.FromSeconds(-3601), "-1s", "-1s"),
            (TimeSpan.FromSeconds(-60), "0s", "0s")
        };

        foreach (var (duration, summary, row) in cases)
        {
            var record = new AppUsageRecord { IsAggregate = true, _accumulatedDuration = duration };
            Assert.AreEqual(summary, TimeFormatter.FormatTimeSpan(duration));
            Assert.AreEqual(row, record.FormattedDuration);
        }
    }
}
