using ScreenTimeTracker.Models;

namespace ScreenTimeTracker.Helpers;

internal static class UsageIntervals
{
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
