using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class DashboardRankingTests
{
    [TestMethod]
    public void RankApps_SelectedWeek_GroupsEligibleVisitsByProcessAndBreaksTiesByName()
    {
        var day = new DateTime(2026, 11, 23);
        AppUsageRecord Visit(string process, int offset, int hours) => new()
        {
            Id = 1, ProcessName = process, ApplicationName = "Shared display name",
            Date = day.AddDays(offset), StartTime = day.AddDays(offset),
            EndTime = day.AddDays(offset).AddHours(hours), _accumulatedDuration = TimeSpan.FromHours(hours)
        };
        var records = new[]
        {
            Visit("Editor (x64)", 0, 10), Visit("editor", 1, 9), Visit("Mail", 2, 2),
            Visit("Chat", 3, 2), Visit("Mail", 7, 15)
        };
        var report = DashboardUsage.Calculate(records, day, day.AddDays(6), day.AddDays(8));
        var apps = DashboardUsage.RankApps(report.Visits).ToList();

        CollectionAssert.AreEqual(new[] { "Editor", "Chat", "Mail" }, apps.Select(a => a.ProcessName).ToArray());
        CollectionAssert.AreEqual(new[] { 19d, 2d, 2d }, apps.Select(a => a.Duration.TotalHours).ToArray());
        Assert.AreEqual(TimeSpan.FromHours(23), report.Total);
        Assert.HasCount(4, report.Visits);
        Assert.AreEqual(TimeSpan.FromHours(10), records[0].Duration);
    }
}
