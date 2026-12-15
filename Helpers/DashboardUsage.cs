using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using ScreenTimeTracker.Models;

namespace ScreenTimeTracker.Helpers;

internal sealed record DashboardUsage(TimeSpan Total, TimeSpan DailyAverage, TimeSpan IdleTotal)
{
    internal static readonly TimeSpan ShortestListedVisit = TimeSpan.FromSeconds(5);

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
}

internal sealed class DashboardReport(
    DashboardUsage summary,
    (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] listedApps,
    (string ProcessName, AppUsageRecord Record, TimeSpan Duration) mostUsed,
    double[]? dailyHours = null,
    double[]? hourlyHours = null,
    bool[]? hasHourlySlot = null,
    List<AppUsageRecord>? detailRows = null,
    List<StoredUsageSliceKey>? pendingReportKeys = null)
{
    internal static readonly DashboardReport Empty = new(
        new DashboardUsage(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero),
        [],
        default);

    public DashboardUsage Summary { get; } = summary;
    public bool HasNoUsage => Summary.Total == TimeSpan.Zero && Summary.IdleTotal == TimeSpan.Zero;
    public (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] ListedApps { get; } = listedApps;
    public (string ProcessName, AppUsageRecord Record, TimeSpan Duration) MostUsed { get; } = mostUsed;
    public double[]? DailyHours { get; } = dailyHours;
    public double[]? HourlyHours { get; } = hourlyHours;
    public bool[]? HasHourlySlot { get; } = hasHourlySlot;
    public List<AppUsageRecord>? DetailRows { get; } = detailRows;
    public List<StoredUsageSliceKey>? PendingReportKeys { get; } = pendingReportKeys;
}

internal static class UsageIntervalEngine
{
    internal struct DailyIntervalAccumulator : IDisposable
    {
        private IntervalBuffer _captured;
        private IntervalBuffer _wall;

        public void AddCaptured(long startUtcTicks, long endUtcTicks, long durationTicks)
        {
            if (endUtcTicks <= startUtcTicks) return;
            if (durationTicks > 0 && endUtcTicks - startUtcTicks > durationTicks)
                endUtcTicks = startUtcTicks + durationTicks;
            _captured.Add(startUtcTicks, endUtcTicks);
        }

        public void AddWall(long startTicks, long endTicks, long durationTicks)
        {
            long effectiveEnd = durationTicks > 0 ? startTicks + durationTicks : endTicks;
            if (effectiveEnd > startTicks) _wall.Add(startTicks, effectiveEnd);
        }

        public long CompleteDay() => _captured.TakeMergedTicks() + _wall.TakeMergedTicks();

        public void Dispose()
        {
            _captured.Dispose();
            _wall.Dispose();
        }
    }

    internal struct HourlyIntervalAccumulator : IDisposable
    {
        private readonly TimeZoneInfo _zone;
        private readonly bool _supportsDst;
        private long _cachedUtcDay;
        private bool _cachedDayConstant;
        private long _cachedDayOffsetTicks;
        private IntervalBuffer _hours;
        private IntervalBuffer _repeatedHours;

        public HourlyIntervalAccumulator(TimeZoneInfo zone)
        {
            _zone = zone;
            _supportsDst = zone.SupportsDaylightSavingTime;
            _cachedUtcDay = long.MinValue;
            _cachedDayConstant = !_supportsDst;
            _cachedDayOffsetTicks = _supportsDst ? 0 : zone.BaseUtcOffset.Ticks;
        }

        public void AddCaptured(DateTimeOffset start, DateTimeOffset end)
        {
            long startUtcTicks = start.UtcTicks;
            long endUtcTicks = end.UtcTicks;
            if (endUtcTicks <= startUtcTicks) return;

            if (_supportsDst)
            {
                long utcDay = startUtcTicks / TimeSpan.TicksPerDay;
                if (utcDay != _cachedUtcDay)
                {
                    _cachedUtcDay = utcDay;
                    long checkStart = Math.Max(0, utcDay * TimeSpan.TicksPerDay - TimeSpan.TicksPerDay);
                    long checkEnd = Math.Min(DateTime.MaxValue.Ticks, (utcDay + 2) * TimeSpan.TicksPerDay);
                    var offStart = _zone.GetUtcOffset(new DateTime(checkStart, DateTimeKind.Utc));
                    var offMid = _zone.GetUtcOffset(new DateTime(startUtcTicks, DateTimeKind.Utc));
                    var offEnd = _zone.GetUtcOffset(new DateTime(checkEnd, DateTimeKind.Utc));
                    _cachedDayConstant = offStart == offMid && offMid == offEnd;
                    _cachedDayOffsetTicks = offMid.Ticks;
                }
            }

            if (_cachedDayConstant)
            {
                long localStart = startUtcTicks + _cachedDayOffsetTicks;
                long localEnd = endUtcTicks + _cachedDayOffsetTicks;
                if (localStart < 0 || localEnd > DateTime.MaxValue.Ticks) return;

                if (start.Offset.Ticks == _cachedDayOffsetTicks &&
                    end.Offset.Ticks == _cachedDayOffsetTicks)
                {
                    if (!IsWithinDayTicks(localStart, localEnd)) return;
                    EmitWall(localStart, localEnd);
                    return;
                }

                if (!IsWithinCapturedDay(start, end, _zone)) return;
                for (long segStart = localStart; segStart < localEnd;)
                {
                    long nextDay = segStart - (segStart % TimeSpan.TicksPerDay) + TimeSpan.TicksPerDay;
                    long segEnd = localEnd < nextDay ? localEnd : nextDay;
                    EmitWall(segStart, segEnd);
                    segStart = segEnd;
                }
                return;
            }

            if (!IsWithinCapturedDay(start, end, _zone)) return;

            var endUtc = end.UtcDateTime;
            for (var cursor = start.UtcDateTime; cursor < endUtc;)
            {
                var local = TimeZoneInfo.ConvertTime(new DateTimeOffset(cursor), _zone);
                var wall = local.DateTime;
                var until = cursor + (wall.Date.AddHours(wall.Hour + 1) - wall);
                if (until > endUtc) until = endUtc;
                if (_zone.GetUtcOffset(until) != local.Offset)
                    until = FindOffsetChange(cursor, until, local.Offset, _zone);

                bool repeated = _zone.IsAmbiguousTime(wall) &&
                    local.Offset == _zone.GetAmbiguousTimeOffsets(wall).Min();
                (repeated ? ref _repeatedHours : ref _hours).Add(wall.Ticks, wall.Ticks + (until - cursor).Ticks);
                cursor = until;
            }
        }

        public void AddWall(long wallStartTicks, long wallEndTicks)
        {
            if (wallEndTicks <= wallStartTicks || !IsWithinDayTicks(wallStartTicks, wallEndTicks)) return;
            EmitWall(wallStartTicks, wallEndTicks);
        }

        private void EmitWall(long wallStartTicks, long wallEndTicks)
        {
            long dayStart = wallStartTicks - (wallStartTicks % TimeSpan.TicksPerDay);
            int firstHour = (int)((wallStartTicks - dayStart) / TimeSpan.TicksPerHour);
            long endDayStart = wallEndTicks - (wallEndTicks % TimeSpan.TicksPerDay);
            int lastHour = endDayStart > dayStart ? 23 : (int)((wallEndTicks - dayStart) / TimeSpan.TicksPerHour);

            for (int hour = firstHour; hour <= lastHour; hour++)
            {
                long slotStart = dayStart + hour * TimeSpan.TicksPerHour;
                long slotEnd = slotStart + TimeSpan.TicksPerHour;
                long overlapStart = wallStartTicks > slotStart ? wallStartTicks : slotStart;
                long overlapEnd = wallEndTicks < slotEnd ? wallEndTicks : slotEnd;
                if (overlapEnd > overlapStart)
                    _hours.Add(overlapStart, overlapEnd);
            }
        }

        public double[] Finish(out bool[] hasSlot)
        {
            Span<long> ticks = stackalloc long[48];
            _hours.TakeHourlyTicks(ticks, repeatedBit: 0);
            _repeatedHours.TakeHourlyTicks(ticks, repeatedBit: 1);
            var hours = new double[48];
            hasSlot = new bool[48];
            for (int i = 0; i < 48; i++)
            {
                if (ticks[i] == 0) continue;
                hasSlot[i] = true;
                hours[i] = Math.Clamp(ticks[i] / (double)TimeSpan.TicksPerHour, 0.0, 1.0);
            }
            return hours;
        }

        public void Dispose()
        {
            _hours.Dispose();
            _repeatedHours.Dispose();
        }
    }

    private struct IntervalBuffer : IDisposable
    {
        private long[]? _starts;
        private long[]? _ends;
        private int _count;

        public void Add(long start, long end)
        {
            if (_starts == null)
            {
                _starts = ArrayPool<long>.Shared.Rent(512);
                _ends = ArrayPool<long>.Shared.Rent(512);
            }
            else if (_count == _starts.Length)
            {
                _starts = Grow(_starts, _count);
                _ends = Grow(_ends!, _count);
            }

            _starts[_count] = start;
            _ends![_count] = end;
            _count++;
        }

        public long TakeMergedTicks()
        {
            Span<long> total = stackalloc long[1];
            Sweep(total, perHour: false, repeatedBit: 0);
            return total[0];
        }

        public void TakeHourlyTicks(Span<long> slots, int repeatedBit) => Sweep(slots, perHour: true, repeatedBit);

        private void Sweep(Span<long> totals, bool perHour, int repeatedBit)
        {
            if (_count == 0) return;
            var starts = _starts.AsSpan(0, _count);
            var ends = _ends.AsSpan(0, _count);
            _count = 0;
            SortIntervalsByStart(starts, ends);

            int slot = SlotOf(starts[0]);
            long curStart = starts[0];
            long curEnd = ends[0];
            for (int i = 1; i < starts.Length; i++)
            {
                int next = SlotOf(starts[i]);
                if (next == slot && starts[i] <= curEnd)
                {
                    if (ends[i] > curEnd) curEnd = ends[i];
                    continue;
                }

                totals[slot] += curEnd - curStart;
                slot = next;
                curStart = starts[i];
                curEnd = ends[i];
            }
            totals[slot] += curEnd - curStart;

            int SlotOf(long ticks) =>
                perHour ? (int)(ticks % TimeSpan.TicksPerDay / TimeSpan.TicksPerHour) << 1 | repeatedBit : 0;
        }

        private static long[] Grow(long[] array, int count)
        {
            var grown = ArrayPool<long>.Shared.Rent(array.Length * 2);
            array.AsSpan(0, count).CopyTo(grown);
            ArrayPool<long>.Shared.Return(array);
            return grown;
        }

        public void Dispose()
        {
            if (_starts != null) ArrayPool<long>.Shared.Return(_starts);
            if (_ends != null) ArrayPool<long>.Shared.Return(_ends);
            _starts = null;
            _ends = null;
            _count = 0;
        }
    }

    private static void SortIntervalsByStart(Span<long> starts, Span<long> ends)
    {
        int budget = starts.Length * 4;
        int shifts = 0;
        for (int i = 1; i < starts.Length; i++)
        {
            long keyStart = starts[i];
            if (keyStart >= starts[i - 1]) continue;

            long keyEnd = ends[i];
            int j = i - 1;
            do
            {
                starts[j + 1] = starts[j];
                ends[j + 1] = ends[j];
                j--;
                if (++shifts > budget)
                {
                    starts[j + 1] = keyStart;
                    ends[j + 1] = keyEnd;
                    starts.Sort(ends);
                    return;
                }
            }
            while (j >= 0 && starts[j] > keyStart);

            starts[j + 1] = keyStart;
            ends[j + 1] = keyEnd;
        }
    }

    private static bool IsWithinDayTicks(long startTicks, long endTicks)
    {
        long startDay = startTicks - (startTicks % TimeSpan.TicksPerDay);
        long endDay = endTicks - (endTicks % TimeSpan.TicksPerDay);
        return endDay == startDay || (endTicks == endDay && endDay == startDay + TimeSpan.TicksPerDay);
    }

    private static bool IsWithinCapturedDay(DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone)
    {
        if (end <= start) return false;
        if (zone.GetUtcOffset(start) == start.Offset && zone.GetUtcOffset(end) == end.Offset)
            return start.Date == TimeZoneInfo.ConvertTime(end.AddTicks(-1), zone).Date;

        return IsWithinDayTicks(start.DateTime.Ticks, end.DateTime.Ticks) ||
               (end.Offset > start.Offset && IsWithinDayTicks(start.DateTime.Ticks, end.ToOffset(start.Offset).DateTime.Ticks));
    }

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
}
