using System;
using System.Collections.Generic;
using ScreenTimeTracker.Models;

namespace ScreenTimeTracker.Helpers;

internal sealed record DashboardUsage(List<AppUsageRecord> Visits, TimeSpan Total, TimeSpan DailyAverage, TimeSpan IdleTotal)
{
    internal static readonly TimeSpan ShortestListedVisit = TimeSpan.FromSeconds(5);

    internal IEnumerable<AppUsageRecord> ActiveVisits => Visits.Where(visit => !visit.IsIdle);

    internal static bool IsListed(AppUsageRecord record) =>
        record.Duration >= ShortestListedVisit &&
        GetReportableProcessName(record.ProcessName) != null;

    internal static string? GetReportableProcessName(string processName)
    {
        var name = ApplicationNameNormalizer.NormalizeProcessName(processName);
        return ProcessFilter.ShouldIgnoreProcess(name) ? null : name;
    }

    internal static bool IsShortIgnoredRow(AppUsageRecord record) =>
        ProcessFilter.ShouldIgnoreProcess(record.ProcessName) && record.Duration < TimeSpan.FromSeconds(10);

    internal static IEnumerable<(string ProcessName, AppUsageRecord Record, TimeSpan Duration)> ListedApps(IEnumerable<AppUsageRecord> visits) =>
        RankApps(visits).Where(app => app.Duration >= ShortestListedVisit);

    internal static IEnumerable<(string ProcessName, AppUsageRecord Record, TimeSpan Duration)> RankApps(IEnumerable<AppUsageRecord> visits) =>
        visits.GroupBy(r => ApplicationNameNormalizer.NormalizeProcessName(r.ProcessName), StringComparer.OrdinalIgnoreCase)
            .Select(group => (ProcessName: group.Key,
                Record: group.FirstOrDefault(r => r.WindowHandle != IntPtr.Zero) ?? group.First(),
                Duration: group.Aggregate(TimeSpan.Zero, (sum, visit) => sum + visit.Duration)))
            .OrderByDescending(app => app.Duration)
            .ThenBy(app => app.ProcessName, StringComparer.OrdinalIgnoreCase);

    internal static DashboardUsage Calculate(IEnumerable<AppUsageRecord> records, DateTime start, DateTime end, DateTime now)
    {
        start = start.Date;
        end = end.Date;
        var maxTotalTicks = ((end - start).Days + 1L) * TimeSpan.TicksPerDay;
        var visits = new List<AppUsageRecord>();
        var activeDays = new HashSet<DateTime>();
        long totalTicks = 0;
        var idleTotal = TimeSpan.Zero;

        foreach (var record in records)
        {
            var day = (record.Date == default ? record.StartTime : record.Date).Date;
            if (day < start || day > end || day > now.Date ||
                record.EndTime is not { } endTime || !record.HasPositiveInterval ||
                (record.Id != 0 ? record.IsFocused : endTime > now) ||
                GetReportableProcessName(record.ProcessName) == null)
                continue;

            var duration = record.Duration;
            if (duration <= TimeSpan.Zero) continue;

            visits.Add(record);
            if (record.IsIdle)
            {
                idleTotal += duration;
                continue;
            }
            activeDays.Add(day);
            totalTicks = Math.Min(totalTicks + duration.Ticks, maxTotalTicks);
        }

        return new DashboardUsage(visits, TimeSpan.FromTicks(totalTicks),
            TimeSpan.FromTicks(totalTicks / Math.Max(1, activeDays.Count)), idleTotal);
    }
}
