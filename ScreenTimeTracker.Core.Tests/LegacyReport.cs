using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;

namespace ScreenTimeTracker.Tests;

// Reference oracle for the pre-streaming report pipeline: materialized rows, per-visit aggregation, and interval charts.
internal sealed record LegacyUsage(List<AppUsageRecord> Visits, TimeSpan Total, TimeSpan DailyAverage, TimeSpan IdleTotal)
{
    public IEnumerable<AppUsageRecord> ActiveVisits => Visits.Where(visit => !visit.IsIdle);
}

internal static class LegacyReport
{
    internal static LegacyUsage Calculate(IEnumerable<AppUsageRecord> records, DateTime start, DateTime end, DateTime now)
    {
        var lastDay = end.Date < now.Date ? end.Date : now.Date;
        var visits = records.Where(record =>
        {
            var day = (record.Date == default ? record.StartTime : record.Date).Date;
            return day >= start.Date && day <= lastDay &&
                record.EndTime.HasValue && record.HasPositiveInterval &&
                !(record.Id != 0 && record.IsFocused) &&
                DashboardUsage.GetReportableProcessName(record.ProcessName ?? string.Empty) != null &&
                record.Duration > TimeSpan.Zero;
        }).ToList();

        var active = visits.Where(visit => !visit.IsIdle).ToList();
        long maxTotalTicks = ((end.Date - start.Date).Days + 1L) * TimeSpan.TicksPerDay;
        long total = Math.Min(active.Sum(visit => visit.Duration.Ticks), maxTotalTicks);
        int activeDays = active.Select(visit => (visit.Date == default ? visit.StartTime : visit.Date).Date).Distinct().Count();
        return new LegacyUsage(
            visits,
            TimeSpan.FromTicks(total),
            TimeSpan.FromTicks(total / Math.Max(1, activeDays)),
            TimeSpan.FromTicks(visits.Where(visit => visit.IsIdle).Sum(visit => visit.Duration.Ticks)));
    }

    internal static IEnumerable<(string ProcessName, AppUsageRecord Record, TimeSpan Duration)> ListedApps(IEnumerable<AppUsageRecord> visits) =>
        RankApps(visits).Where(app => app.Duration >= DashboardUsage.ShortestListedVisit);

    internal static IEnumerable<(string ProcessName, AppUsageRecord Record, TimeSpan Duration)> RankApps(IEnumerable<AppUsageRecord> visits) =>
        visits
            .GroupBy(visit => ApplicationNameNormalizer.NormalizeProcessName(visit.ProcessName ?? string.Empty), StringComparer.OrdinalIgnoreCase)
            .Select(group => (
                ProcessName: group.Key,
                Record: group.FirstOrDefault(visit => visit.WindowHandle != IntPtr.Zero) ?? group.First(),
                Duration: TimeSpan.FromTicks(group.Sum(visit => visit.Duration.Ticks))))
            .OrderByDescending(app => app.Duration)
            .ThenBy(app => app.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    internal static double[] CalculateDailyHours(IEnumerable<AppUsageRecord> records, DateTime rangeStart, int days, DateTime now)
    {
        var values = new double[Math.Max(0, days)];
        long rangeStartTicks = rangeStart.Date.Ticks;
        var captured = new List<(DateTime Start, DateTime End)>[values.Length];
        var wall = new List<(DateTime Start, DateTime End)>[values.Length];
        foreach (var record in records)
        {
            long rawDay;
            long start;
            long end;
            bool isCaptured = record.CapturedInterval is { } interval;
            if (isCaptured)
            {
                var value = record.CapturedInterval!.Value;
                rawDay = record.Date != default ? record.Date.Ticks : value.Start.Date.Ticks;
                start = value.Start.UtcTicks;
                end = value.End.UtcTicks;
                if (end > start && record.Duration.Ticks > 0 && end - start > record.Duration.Ticks)
                    end = start + record.Duration.Ticks;
            }
            else
            {
                rawDay = record.Date != default ? record.Date.Ticks : record.StartTime.Ticks;
                start = record.StartTime.Ticks;
                long duration = record.Duration.Ticks;
                end = record.EndTime is { } endTime ? (duration > 0 ? start + duration : endTime.Ticks)
                    : record.IsFocused ? (now.Ticks > start ? now.Ticks : start + duration)
                    : start + duration;
            }

            if (rawDay < rangeStartTicks || end <= start) continue;
            long index = (rawDay - rangeStartTicks) / TimeSpan.TicksPerDay;
            if (index >= values.Length) continue;
            var target = isCaptured ? captured : wall;
            (target[index] ??= []).Add((new DateTime(start), new DateTime(end)));
        }

        for (int i = 0; i < values.Length; i++)
        {
            long ticks = Merge(captured[i] ?? []).Sum(span => (span.End - span.Start).Ticks) +
                Merge(wall[i] ?? []).Sum(span => (span.End - span.Start).Ticks);
            if (ticks > 0) values[i] = Math.Min(24.0, ticks / (double)TimeSpan.TicksPerHour);
        }
        return values;
    }

    internal static double[] CalculateHourlyHours(IEnumerable<AppUsageRecord> records, TimeZoneInfo zone, DateTime now, out bool[] hasSlot)
    {
        using var hourly = new UsageIntervalEngine.HourlyIntervalAccumulator(zone);
        foreach (var record in records)
        {
            if (record.CapturedInterval is { } captured)
                hourly.AddCaptured(captured.Start, captured.End);
            else
                hourly.AddWall(record.StartTime.Ticks,
                    record.EndTime?.Ticks ?? (record.IsFocused ? now.Ticks : record.StartTime.Ticks + record.Duration.Ticks));
        }
        return hourly.Finish(out hasSlot);
    }

    // The row-materializing daily list: grouped stored, pending, and live rows plus the hourly chart rows.
    internal static List<AppUsageRecord>? GetDetailRecordsWithLive(this DatabaseService db, DateTime date, UsageReportSnapshot snapshot,
        List<AppUsageRecord>? hourlyRecords = null, bool requireHistory = false, bool onlyListIfMissing = false)
    {
        if (hourlyRecords == null)
        {
            return db.GetDailyReportWithLive(
                date, snapshot, DateTime.Now, requireHistory: requireHistory, onlyListIfMissing: onlyListIfMissing, includeHourly: false)?.DetailRows;
        }

        var open = snapshot.Live?.UnrepresentedRecord;
        var openEnd = open?.EndTime;
        var rows = db.GetDashboardRecordsWithLive(date, date, snapshot, includeAllStoredRows: true);
        if (rows == null)
        {
            if (requireHistory) throw new InvalidOperationException("History storage is unavailable.");
            rows = [];
        }
        if (open != null)
        {
            rows.Remove(open);
            open.EndTime = openEnd;
        }
        rows.RemoveAll(row => row.EndTime == null || DashboardUsage.GetReportableProcessName(row.ProcessName) == null);
        bool representedOnChart = open != null && snapshot.Live!.UnrepresentedRecord == null &&
            DashboardUsage.GetReportableProcessName(open.ProcessName) != null;

        hourlyRecords.AddRange(rows.Where(row => row.HasPositiveInterval));
        if (onlyListIfMissing && snapshot.Evidence?.HasMissing != true)
        {
            if (!representedOnChart && open != null) AddLiveRecord(hourlyRecords, open);
            return null;
        }

        var aggregated = new Dictionary<string, AppUsageRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.Where(row => row.Duration > TimeSpan.Zero))
        {
            MergeGroupedRecord(aggregated, ApplicationNameNormalizer.NormalizeProcessName(row.ProcessName), row.ApplicationName,
                date, row.StartTime, row.EndTime, row.Duration, row.PendingReportKeys);
        }

        if (snapshot.Live?.UnrepresentedRecord is { } live && DashboardUsage.IsListed(live))
        {
            if (DashboardUsage.GetReportableProcessName(live.ProcessName) is { } normalizedLive)
            {
                var app = MergeGroupedRecord(aggregated, normalizedLive, live.ApplicationName, live.Date != default ? live.Date : date,
                    live.StartTime, live.EndTime, live.Duration, live.PendingReportKeys);
                if (live.WindowHandle != IntPtr.Zero)
                {
                    app.WindowHandle = live.WindowHandle;
                    app.ProcessId = live.ProcessId;
                }
                if (!string.IsNullOrEmpty(live.WindowTitle)) app.WindowTitle = live.WindowTitle;
            }

            if (snapshot.Evidence is { } evidence)
                evidence.ListedOpenVisit = (ApplicationNameNormalizer.NormalizeProcessName(live.ProcessName), live.StartTime);
        }

        if (!representedOnChart && open != null) AddLiveRecord(hourlyRecords, open);
        return aggregated.Values
            .Where(app => app.Duration >= DashboardUsage.ShortestListedVisit)
            .OrderByDescending(app => app.Duration)
            .ThenBy(app => app.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void AddLiveRecord(List<AppUsageRecord> records, AppUsageRecord record)
    {
        if ((record.EndTime == null && record.Duration < DashboardUsage.ShortestListedVisit) ||
            DashboardUsage.GetReportableProcessName(record.ProcessName) == null) return;
        record.EndTime ??= record.StartTime + record.Duration;
        records.Add(record);
    }

    private static AppUsageRecord MergeGroupedRecord(Dictionary<string, AppUsageRecord> groups, string normalizedProcess,
        string applicationName, DateTime date, DateTime startTime, DateTime? endTime, TimeSpan duration, List<StoredUsageSliceKey>? pendingKeys)
    {
        if (!groups.TryGetValue(normalizedProcess, out var app))
        {
            app = new AppUsageRecord
            {
                ProcessName = normalizedProcess, IsAggregate = true, ApplicationName = applicationName,
                Date = date, StartTime = startTime, EndTime = endTime
            };
            groups.Add(normalizedProcess, app);
        }
        else
        {
            if (startTime < app.StartTime) app.StartTime = startTime;
            if (endTime is { } et && (!app.EndTime.HasValue || et > app.EndTime.Value)) app.EndTime = et;
        }

        app._accumulatedDuration += duration;
        if (pendingKeys is { Count: > 0 })
            (app.PendingReportKeys ??= []).AddRange(pendingKeys);
        return app;
    }

    internal static List<AppUsageRecord> GetRawRecordsForDateRange(this DatabaseService db, DateTime start, DateTime end) =>
        db.GetDashboardRecordsWithLive(start, end, new UsageReportSnapshot([], null, null), includeAllStoredRows: true)
            ?? throw new InvalidOperationException("History storage is unavailable.");

    internal static Dictionary<(int Hour, bool Repeated), double> HourlyHours(
        IEnumerable<AppUsageRecord> records, TimeZoneInfo zone, DateTime now)
    {
        var bins = new Dictionary<(int Hour, bool Repeated), List<(DateTime Start, DateTime End)>>();
        foreach (var record in records)
        {
            if (record.CapturedInterval is { } captured)
            {
                if (!IsWithinCapturedDay(captured.Start, captured.End, zone)) continue;

                var endUtc = captured.End.UtcDateTime;
                for (var cursor = captured.Start.UtcDateTime; cursor < endUtc;)
                {
                    var local = TimeZoneInfo.ConvertTime(new DateTimeOffset(cursor), zone);
                    var wall = local.DateTime;
                    var until = cursor + (wall.Date.AddHours(wall.Hour + 1) - wall);
                    if (until > endUtc) until = endUtc;
                    if (zone.GetUtcOffset(until) != local.Offset)
                        until = FindOffsetChange(cursor, until, local.Offset, zone);

                    bool repeated = zone.IsAmbiguousTime(wall) &&
                        local.Offset == zone.GetAmbiguousTimeOffsets(wall).Min();
                    Add(wall.Hour, repeated, wall, wall + (until - cursor));
                    cursor = until;
                }
                continue;
            }

            var wallStart = record.StartTime;
            var wallEnd = record.EndTime ?? (record.IsFocused ? now : wallStart + record.Duration);
            if (wallEnd <= wallStart || !IsWithinDay(wallStart, wallEnd)) continue;

            int lastHour = wallEnd.Date > wallStart.Date ? 23 : wallEnd.Hour;
            for (int hour = wallStart.Hour; hour <= lastHour; hour++)
            {
                var slotStart = wallStart.Date.AddHours(hour);
                var slotEnd = slotStart.AddHours(1);
                var overlapStart = wallStart > slotStart ? wallStart : slotStart;
                var overlapEnd = wallEnd < slotEnd ? wallEnd : slotEnd;
                if (overlapEnd > overlapStart) Add(hour, false, overlapStart, overlapEnd);
            }
        }

        return bins.ToDictionary(bin => bin.Key,
            bin => Math.Clamp(Merge(bin.Value).Sum(interval => (interval.End - interval.Start).TotalHours), 0, 1));

        void Add(int hour, bool repeated, DateTime start, DateTime end)
        {
            var key = (hour, repeated);
            if (!bins.TryGetValue(key, out var intervals))
                bins[key] = intervals = [];
            intervals.Add((start, end));
        }
    }

    internal static bool IsWithinCapturedDay(DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone)
    {
        if (end <= start) return false;
        if (zone.GetUtcOffset(start) == start.Offset && zone.GetUtcOffset(end) == end.Offset)
            return start.Date == TimeZoneInfo.ConvertTime(end.AddTicks(-1), zone).Date;

        return IsWithinDay(start.DateTime, end.DateTime) ||
               end.Offset > start.Offset && IsWithinDay(start.DateTime, end.ToOffset(start.Offset).DateTime);
    }

    private static bool IsWithinDay(DateTime start, DateTime end) =>
        end.Date == start.Date || end.TimeOfDay == TimeSpan.Zero && end.Date == start.Date.AddDays(1);

    private static DateTime FindOffsetChange(DateTime start, DateTime end, TimeSpan offset, TimeZoneInfo zone)
    {
        while (end.Ticks - start.Ticks > 1)
        {
            var middle = start.AddTicks((end.Ticks - start.Ticks) / 2);
            if (zone.GetUtcOffset(middle) == offset) start = middle;
            else end = middle;
        }
        return end;
    }

    internal static List<(DateTime Start, DateTime End)> Merge(List<(DateTime Start, DateTime End)> intervals)
    {
        if (intervals.Count == 0) return [];

        var ordered = intervals.OrderBy(interval => interval.Start).ToList();
        var merged = new List<(DateTime Start, DateTime End)> { ordered[0] };
        for (int i = 1; i < ordered.Count; i++)
        {
            var current = ordered[i];
            var last = merged[^1];
            if (current.Start <= last.End)
            {
                if (current.End > last.End) merged[^1] = (last.Start, current.End);
            }
            else
            {
                merged.Add(current);
            }
        }
        return merged;
    }
}
