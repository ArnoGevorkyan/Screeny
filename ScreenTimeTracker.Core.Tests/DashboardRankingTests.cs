using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Tests;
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
        var report = LegacyReport.Calculate(records, day, day.AddDays(6), day.AddDays(8));
        var apps = LegacyReport.RankApps(report.Visits).ToList();

        CollectionAssert.AreEqual(new[] { "Editor", "Chat", "Mail" }, apps.Select(a => a.ProcessName).ToArray());
        CollectionAssert.AreEqual(new[] { 19d, 2d, 2d }, apps.Select(a => a.Duration.TotalHours).ToArray());
        Assert.AreEqual(TimeSpan.FromHours(23), report.Total);
        Assert.HasCount(4, report.Visits);
        Assert.AreEqual(TimeSpan.FromHours(10), records[0].Duration);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Calculate_AwayOvernight_ReportsOnlyActiveUsage(bool hasActiveUsage)
    {
        var day = new DateTime(2026, 11, 23);
        AppUsageRecord Visit(string process, int startHour, int hours) => new()
        {
            Id = 1, ProcessName = process, Date = day,
            StartTime = day.AddHours(startHour), EndTime = day.AddHours(startHour + hours),
            _accumulatedDuration = TimeSpan.FromHours(hours)
        };
        var away = Visit("iDlE / aWaY", 0, 8);
        var records = hasActiveUsage ? new[] { away, Visit("Editor", 8, 1) } : new[] { away };

        var report = LegacyReport.Calculate(records, day, day, day.AddHours(12));

        Assert.AreEqual(TimeSpan.FromHours(hasActiveUsage ? 1 : 0), report.Total);
        Assert.AreEqual(report.Total, report.DailyAverage);
        Assert.AreEqual(TimeSpan.FromHours(8), report.IdleTotal);
        Assert.IsTrue(report.Visits.Contains(away));
        var mostUsed = LegacyReport.RankApps(report.ActiveVisits).FirstOrDefault();
        Assert.AreEqual(hasActiveUsage ? "Editor" : null, mostUsed.ProcessName);
    }

    [TestMethod]
    public void ListedApps_ShortScreenyAndIdleVisits_FollowDayListRules()
    {
        var day = new DateTime(2026, 11, 23);
        AppUsageRecord Visit(string process, string name, int milliseconds, int offset = 0) => new()
        {
            Id = 1, ProcessName = process, ApplicationName = name, Date = day.AddDays(offset),
            StartTime = day.AddDays(offset).AddHours(9), EndTime = day.AddDays(offset).AddHours(9).AddMilliseconds(milliseconds),
            _accumulatedDuration = TimeSpan.FromMilliseconds(milliseconds)
        };
        var records = new[]
        {
            Visit("Code", "Visual Studio Code", 600_000), Visit("Code", "Visual Studio Code", 3_000, 1),
            Visit("WindowsTerminal", "Windows Terminal", 51), Visit("Idle / Away", "Idle / Away", 300_000, 2),
            Visit(System.Diagnostics.Process.GetCurrentProcess().ProcessName, "Screeny", 120_000)
        };
        var report = LegacyReport.Calculate(records, day, day.AddDays(6), day.AddDays(8));
        var apps = LegacyReport.ListedApps(report.Visits).ToList();

        CollectionAssert.AreEqual(new[] { true, false, false, true, false }, records.Select(DashboardUsage.IsListed).ToArray());
        CollectionAssert.AreEqual(new[] { "Code", "Idle / Away" }, apps.Select(a => a.ProcessName).ToArray());
        CollectionAssert.AreEqual(new[] { 603d, 300d }, apps.Select(a => a.Duration.TotalSeconds).ToArray());
        Assert.AreEqual("Visual Studio Code", apps[0].Record.DisplayName);
        Assert.AreEqual(LegacyReport.RankApps(report.ActiveVisits).First(), apps[0]);
        Assert.AreEqual(TimeSpan.FromMilliseconds(603_051), report.Total);
        Assert.AreEqual(TimeSpan.FromTicks(TimeSpan.FromMilliseconds(603_051).Ticks / 2), report.DailyAverage);
        Assert.AreEqual(TimeSpan.FromMinutes(5), report.IdleTotal);
    }

    [TestMethod]
    [DataRow(9, true)]
    [DataRow(10, false)]
    public void IsShortIgnoredRow_LegacyNamePreservesTenSecondCutoff(int seconds, bool remove)
    {
        var record = new AppUsageRecord
        {
            ProcessName = "Windows (x (x64)86)",
            _accumulatedDuration = TimeSpan.FromSeconds(seconds)
        };
        ApplicationProcessingHelper.ProcessApplicationRecord(record);

        Assert.IsTrue(DashboardUsage.IsListed(record));
        Assert.AreEqual(remove, DashboardUsage.IsShortIgnoredRow(record));
    }
}
