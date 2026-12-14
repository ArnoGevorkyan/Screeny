using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ScreenTimeTracker.Models;

namespace ScreenTimeTracker.Helpers;

internal sealed record DashboardUsage(List<AppUsageRecord> Visits, TimeSpan Total, TimeSpan DailyAverage, TimeSpan IdleTotal)
{
    internal static readonly TimeSpan ShortestListedVisit = TimeSpan.FromSeconds(5);

    private List<AppUsageRecord>? _activeVisits;

    internal IEnumerable<AppUsageRecord> ActiveVisits => _activeVisits ?? Visits.Where(visit => !visit.IsIdle);

    public bool Equals(DashboardUsage? other) =>
        other is not null &&
        EqualityComparer<List<AppUsageRecord>>.Default.Equals(Visits, other.Visits) &&
        Total == other.Total &&
        DailyAverage == other.DailyAverage &&
        IdleTotal == other.IdleTotal;

    public override int GetHashCode() => HashCode.Combine(Visits, Total, DailyAverage, IdleTotal);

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
        RankAppsCore(visits, ShortestListedVisit);

    internal static IEnumerable<(string ProcessName, AppUsageRecord Record, TimeSpan Duration)> RankApps(IEnumerable<AppUsageRecord> visits) =>
        RankAppsCore(visits, TimeSpan.MinValue);

    private struct RefIndexSlot { public string? Key; public int Index; }
    private struct RefFlagsSlot { public string? Key; public byte Flags; }

    private static (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] RankAppsCore(
        IEnumerable<AppUsageRecord> visits, TimeSpan minDuration)
    {
        var byNormalized = new Dictionary<string, int>(32, StringComparer.OrdinalIgnoreCase);
        var byRaw = new Dictionary<string, int>(32, StringComparer.Ordinal);
        var groups = new List<AppGroup>(32);
        var refCache = new RefIndexSlot[64];

        if (visits is List<AppUsageRecord> list)
        {
            var span = CollectionsMarshal.AsSpan(list);
            for (int i = 0; i < span.Length; i++)
                AccumulateVisit(span[i], byNormalized, byRaw, groups, refCache);
        }
        else if (visits is AppUsageRecord[] array)
        {
            for (int i = 0; i < array.Length; i++)
                AccumulateVisit(array[i], byNormalized, byRaw, groups, refCache);
        }
        else
        {
            foreach (var visit in visits)
                AccumulateVisit(visit, byNormalized, byRaw, groups, refCache);
        }

        if (groups.Count == 0)
            return [];

        long minTicks = minDuration.Ticks;
        int matchCount = 0;
        var groupSpan = CollectionsMarshal.AsSpan(groups);
        for (int i = 0; i < groupSpan.Length; i++)
        {
            if (groupSpan[i].Ticks >= minTicks) matchCount++;
        }

        if (matchCount == 0)
            return [];

        var result = new (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[matchCount];
        int dest = 0;
        for (int i = 0; i < groupSpan.Length; i++)
        {
            ref readonly var g = ref groupSpan[i];
            if (g.Ticks >= minTicks)
                result[dest++] = (g.ProcessName, g.Record, TimeSpan.FromTicks(g.Ticks));
        }

        Array.Sort(result, static (a, b) =>
        {
            int cmp = b.Duration.CompareTo(a.Duration);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName, b.ProcessName);
        });

        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulateVisit(
        AppUsageRecord visit,
        Dictionary<string, int> byNormalized,
        Dictionary<string, int> byRaw,
        List<AppGroup> groups,
        RefIndexSlot[] refCache)
    {
        var rawName = visit.ProcessName ?? string.Empty;
        ref var cacheSlot = ref refCache[RuntimeHelpers.GetHashCode(rawName) & 63];
        int index;
        if (ReferenceEquals(cacheSlot.Key, rawName))
        {
            index = cacheSlot.Index;
        }
        else
        {
            if (!byRaw.TryGetValue(rawName, out index))
            {
                var normalized = ApplicationNameNormalizer.NormalizeProcessName(rawName);
                if (!byNormalized.TryGetValue(normalized, out index))
                {
                    index = groups.Count;
                    byNormalized[normalized] = index;
                    groups.Add(new AppGroup(normalized, visit, 0));
                }
                byRaw[rawName] = index;
            }
            cacheSlot.Key = rawName;
            cacheSlot.Index = index;
        }

        ref var group = ref CollectionsMarshal.AsSpan(groups)[index];
        group.Ticks += visit.Duration.Ticks;
        if (group.Record.WindowHandle == IntPtr.Zero && visit.WindowHandle != IntPtr.Zero)
            group.Record = visit;
    }

    private struct AppGroup(string processName, AppUsageRecord record, long ticks)
    {
        public readonly string ProcessName = processName;
        public AppUsageRecord Record = record;
        public long Ticks = ticks;
    }

    internal static DashboardUsage Calculate(IEnumerable<AppUsageRecord> records, DateTime start, DateTime end, DateTime now)
    {
        long startTicks = start.Date.Ticks;
        long endTicks = end.Date.Ticks;
        long maxDayTicks = Math.Min(endTicks, now.Date.Ticks);
        long daySpan = (endTicks - startTicks) / TimeSpan.TicksPerDay + 1L;
        var maxTotalTicks = daySpan * TimeSpan.TicksPerDay;
        int initialCapacity = records.TryGetNonEnumeratedCount(out int count) ? count : 0;
        var visits = new List<AppUsageRecord>(initialCapacity);
        List<AppUsageRecord>? activeVisits = null;

        Span<ulong> activeDayBits = daySpan is > 0 and <= 4096 ? stackalloc ulong[((int)daySpan + 63) >> 6] : default;
        HashSet<DateTime>? overflowActiveDays = activeDayBits.IsEmpty ? new HashSet<DateTime>() : null;
        int activeDayCount = 0;
        long lastActiveDayTicks = long.MinValue;

        Dictionary<string, byte>? processFlagsCache = null;
        var refFlagsCache = new RefFlagsSlot[64];
        long cachedDayStart = long.MinValue;
        long cachedDayEnd = long.MinValue;

        long totalTicks = 0;
        long idleTotalTicks = 0;

        if (records is List<AppUsageRecord> list)
        {
            var span = CollectionsMarshal.AsSpan(list);
            for (int i = 0; i < span.Length; i++)
                ProcessRecord(span[i], activeDayBits);
        }
        else if (records is AppUsageRecord[] array)
        {
            for (int i = 0; i < array.Length; i++)
                ProcessRecord(array[i], activeDayBits);
        }
        else
        {
            foreach (var record in records)
                ProcessRecord(record, activeDayBits);
        }

        var result = new DashboardUsage(
            visits,
            TimeSpan.FromTicks(totalTicks),
            TimeSpan.FromTicks(totalTicks / Math.Max(1, activeDayCount)),
            TimeSpan.FromTicks(idleTotalTicks));
        result._activeVisits = activeVisits ?? visits;
        return result;

        void ProcessRecord(AppUsageRecord record, Span<ulong> dayBits)
        {
            var rawDay = record.Date == default ? record.StartTime : record.Date;
            long rawTicks = rawDay.Ticks;
            long dayTicks;
            if (rawTicks >= cachedDayStart && rawTicks < cachedDayEnd)
            {
                dayTicks = cachedDayStart;
            }
            else
            {
                dayTicks = rawTicks - (rawTicks % TimeSpan.TicksPerDay);
                cachedDayStart = dayTicks;
                cachedDayEnd = dayTicks + TimeSpan.TicksPerDay;
            }
            if (dayTicks < startTicks || dayTicks > maxDayTicks ||
                !record.EndTime.HasValue || !record.HasPositiveInterval ||
                (record.Id != 0 && record.IsFocused))
                return;

            var rawProcess = record.ProcessName ?? string.Empty;
            ref var flagSlot = ref refFlagsCache[RuntimeHelpers.GetHashCode(rawProcess) & 63];
            byte flags;
            if (ReferenceEquals(flagSlot.Key, rawProcess))
            {
                flags = flagSlot.Flags;
            }
            else
            {
                processFlagsCache ??= new Dictionary<string, byte>(32, StringComparer.Ordinal);
                if (!processFlagsCache.TryGetValue(rawProcess, out flags))
                {
                    bool rep = GetReportableProcessName(rawProcess) != null;
                    bool idle = rep && record.IsIdle;
                    flags = (byte)((rep ? 1 : 0) | (idle ? 2 : 0));
                    processFlagsCache[rawProcess] = flags;
                }
                flagSlot.Key = rawProcess;
                flagSlot.Flags = flags;
            }
            if ((flags & 1) == 0) return;

            long durationTicks = record.Duration.Ticks;
            if (durationTicks <= 0) return;

            visits.Add(record);
            if ((flags & 2) != 0)
            {
                if (activeVisits == null)
                {
                    activeVisits = new List<AppUsageRecord>(Math.Max(initialCapacity, visits.Count));
                    for (int j = 0; j < visits.Count - 1; j++)
                        activeVisits.Add(visits[j]);
                }
                idleTotalTicks += durationTicks;
                return;
            }

            activeVisits?.Add(record);

            if (dayTicks != lastActiveDayTicks)
            {
                lastActiveDayTicks = dayTicks;
                if (overflowActiveDays != null)
                {
                    if (overflowActiveDays.Add(new DateTime(dayTicks)))
                        activeDayCount++;
                }
                else
                {
                    int offset = (int)((dayTicks - startTicks) / TimeSpan.TicksPerDay);
                    int word = offset >> 6;
                    ulong mask = 1UL << (offset & 63);
                    if ((dayBits[word] & mask) == 0)
                    {
                        dayBits[word] |= mask;
                        activeDayCount++;
                    }
                }
            }

            long nextTotal = totalTicks + durationTicks;
            totalTicks = nextTotal < maxTotalTicks ? nextTotal : maxTotalTicks;
        }
    }
}

internal sealed class DashboardReport
{
    internal static readonly DashboardReport Empty = new(
        new DashboardUsage([], TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero),
        [],
        default);

    public DashboardReport(
        DashboardUsage summary,
        (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] listedApps,
        (string ProcessName, AppUsageRecord Record, TimeSpan Duration) mostUsed,
        double[]? dailyHours = null,
        double[]? hourlyHours = null,
        bool[]? hasHourlySlot = null,
        List<AppUsageRecord>? detailRows = null,
        List<StoredUsageSliceKey>? pendingReportKeys = null)
    {
        Summary = summary;
        ListedApps = listedApps;
        MostUsed = mostUsed;
        DailyHours = dailyHours;
        HourlyHours = hourlyHours;
        HasHourlySlot = hasHourlySlot;
        DetailRows = detailRows;
        PendingReportKeys = pendingReportKeys;
    }

    public DashboardUsage Summary { get; }
    public bool HasNoUsage => Summary.Total == TimeSpan.Zero && Summary.IdleTotal == TimeSpan.Zero;
    public (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] ListedApps { get; }
    public (string ProcessName, AppUsageRecord Record, TimeSpan Duration) MostUsed { get; }
    public double[]? DailyHours { get; }
    public double[]? HourlyHours { get; }
    public bool[]? HasHourlySlot { get; }
    public List<AppUsageRecord>? DetailRows { get; }
    public List<StoredUsageSliceKey>? PendingReportKeys { get; }
}

internal static class UsageIntervalEngine
{
    internal struct IntervalSlot
    {
        public int Count;
        public bool OutOfOrder;
        public long CurStart;
        public long CurEnd;
        public long MergedTicks;
    }

    internal struct DailyIntervalAccumulator : IDisposable
    {
        private IntervalSlot _capturedSlot;
        private IntervalSlot _wallSlot;
        private long[]? _capStarts;
        private long[]? _capEnds;
        private int _capCount;
        private long[]? _wallStarts;
        private long[]? _wallEnds;
        private int _wallCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddCaptured(long startUtcTicks, long endUtcTicks, long durationTicks)
        {
            if (endUtcTicks <= startUtcTicks) return;
            if (durationTicks > 0 && endUtcTicks - startUtcTicks > durationTicks)
                endUtcTicks = startUtcTicks + durationTicks;

            TryAppendMonotonic(ref _capturedSlot, startUtcTicks, endUtcTicks);
            AppendBuffer(ref _capStarts, ref _capEnds, ref _capCount, startUtcTicks, endUtcTicks);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddWall(long startTicks, long endTicks, long durationTicks)
        {
            long effectiveEnd = durationTicks > 0 ? startTicks + durationTicks : endTicks;
            if (effectiveEnd <= startTicks) return;

            TryAppendMonotonic(ref _wallSlot, startTicks, effectiveEnd);
            AppendBuffer(ref _wallStarts, ref _wallEnds, ref _wallCount, startTicks, effectiveEnd);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public (long CapturedTicks, long WallTicks) CompleteDay()
        {
            long capTicks = _capturedSlot.OutOfOrder
                ? MergeAndSumTicks(_capStarts.AsSpan(0, _capCount), _capEnds.AsSpan(0, _capCount))
                : FinalizeSlotTicks(in _capturedSlot);
            long wallTicks = _wallSlot.OutOfOrder
                ? MergeAndSumTicks(_wallStarts.AsSpan(0, _wallCount), _wallEnds.AsSpan(0, _wallCount))
                : FinalizeSlotTicks(in _wallSlot);

            _capturedSlot = default;
            _wallSlot = default;
            _capCount = 0;
            _wallCount = 0;
            return (capTicks, wallTicks);
        }

        public void Dispose()
        {
            if (_capStarts != null) { ArrayPool<long>.Shared.Return(_capStarts); _capStarts = null; }
            if (_capEnds != null) { ArrayPool<long>.Shared.Return(_capEnds); _capEnds = null; }
            if (_wallStarts != null) { ArrayPool<long>.Shared.Return(_wallStarts); _wallStarts = null; }
            if (_wallEnds != null) { ArrayPool<long>.Shared.Return(_wallEnds); _wallEnds = null; }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AppendBuffer(ref long[]? starts, ref long[]? ends, ref int count, long s, long e)
        {
            if (starts == null)
            {
                starts = ArrayPool<long>.Shared.Rent(512);
                ends = ArrayPool<long>.Shared.Rent(512);
            }
            else if (count >= starts.Length)
            {
                int nextLen = starts.Length * 2;
                var nextStarts = ArrayPool<long>.Shared.Rent(nextLen);
                var nextEnds = ArrayPool<long>.Shared.Rent(nextLen);
                starts.AsSpan(0, count).CopyTo(nextStarts);
                ends!.AsSpan(0, count).CopyTo(nextEnds);
                ArrayPool<long>.Shared.Return(starts);
                ArrayPool<long>.Shared.Return(ends!);
                starts = nextStarts;
                ends = nextEnds;
            }

            starts[count] = s;
            ends![count] = e;
            count++;
        }
    }

    internal struct HourlyIntervalAccumulator : IDisposable
    {
        private readonly TimeZoneInfo _zone;
        private readonly bool _supportsDst;
        private long _cachedUtcDay;
        private bool _cachedDayConstant;
        private long _cachedDayOffsetTicks;
        private readonly IntervalSlot[] _slots;
        private bool _anyOutOfOrder;
        private int[]? _segSlot;
        private long[]? _segStart;
        private long[]? _segEnd;
        private int _segCount;

        public HourlyIntervalAccumulator(TimeZoneInfo zone)
        {
            _zone = zone;
            _supportsDst = zone.SupportsDaylightSavingTime;
            _cachedUtcDay = long.MinValue;
            _cachedDayConstant = !_supportsDst;
            _cachedDayOffsetTicks = _supportsDst ? 0 : zone.BaseUtcOffset.Ticks;
            _slots = new IntervalSlot[48];
            _anyOutOfOrder = false;
            _segSlot = null;
            _segStart = null;
            _segEnd = null;
            _segCount = 0;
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
                int slotIndex = (wall.Hour << 1) | (repeated ? 1 : 0);
                RecordSegment(slotIndex, wall.Ticks, wall.Ticks + (until - cursor).Ticks);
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
                    RecordSegment(hour << 1, overlapStart, overlapEnd);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RecordSegment(int slotIndex, long startTicks, long endTicks)
        {
            if (!TryAppendMonotonic(ref _slots[slotIndex], startTicks, endTicks))
                _anyOutOfOrder = true;

            if (_segSlot == null)
            {
                _segSlot = ArrayPool<int>.Shared.Rent(256);
                _segStart = ArrayPool<long>.Shared.Rent(256);
                _segEnd = ArrayPool<long>.Shared.Rent(256);
            }
            else if (_segCount >= _segSlot.Length)
            {
                int nextLen = _segSlot.Length * 2;
                var nextSlot = ArrayPool<int>.Shared.Rent(nextLen);
                var nextStart = ArrayPool<long>.Shared.Rent(nextLen);
                var nextEnd = ArrayPool<long>.Shared.Rent(nextLen);
                _segSlot.AsSpan(0, _segCount).CopyTo(nextSlot);
                _segStart!.AsSpan(0, _segCount).CopyTo(nextStart);
                _segEnd!.AsSpan(0, _segCount).CopyTo(nextEnd);
                ArrayPool<int>.Shared.Return(_segSlot);
                ArrayPool<long>.Shared.Return(_segStart!);
                ArrayPool<long>.Shared.Return(_segEnd!);
                _segSlot = nextSlot;
                _segStart = nextStart;
                _segEnd = nextEnd;
            }

            _segSlot[_segCount] = slotIndex;
            _segStart![_segCount] = startTicks;
            _segEnd![_segCount] = endTicks;
            _segCount++;
        }

        public double[] Finish(out bool[] hasSlot)
        {
            var hours = new double[48];
            hasSlot = new bool[48];

            if (!_anyOutOfOrder)
            {
                for (int i = 0; i < 48; i++)
                {
                    if (_slots[i].Count == 0) continue;
                    hasSlot[i] = true;
                    hours[i] = Math.Clamp(FinalizeSlotTicks(in _slots[i]) / (double)TimeSpan.TicksPerHour, 0.0, 1.0);
                }
                return hours;
            }

            int totalOutOfOrder = 0;
            var offsets = ArrayPool<int>.Shared.Rent(48);
            var cursors = ArrayPool<int>.Shared.Rent(48);
            AssignOutOfOrderOffsets(_slots, 0, offsets, cursors, ref totalOutOfOrder);

            var startBuf = ArrayPool<long>.Shared.Rent(totalOutOfOrder);
            var endBuf = ArrayPool<long>.Shared.Rent(totalOutOfOrder);
            try
            {
                for (int i = 0; i < _segCount; i++)
                {
                    int slotIdx = _segSlot![i];
                    if (!_slots[slotIdx].OutOfOrder) continue;
                    int pos = cursors[slotIdx]++;
                    startBuf[pos] = _segStart![i];
                    endBuf[pos] = _segEnd![i];
                }

                for (int i = 0; i < 48; i++)
                {
                    if (_slots[i].Count == 0) continue;
                    hasSlot[i] = true;
                    long totalTicks = ResolveSlotTicks(in _slots[i], i, offsets, startBuf, endBuf);
                    hours[i] = Math.Clamp(totalTicks / (double)TimeSpan.TicksPerHour, 0.0, 1.0);
                }
            }
            finally
            {
                ArrayPool<long>.Shared.Return(startBuf);
                ArrayPool<long>.Shared.Return(endBuf);
                ArrayPool<int>.Shared.Return(offsets);
                ArrayPool<int>.Shared.Return(cursors);
            }

            return hours;
        }

        public void Dispose()
        {
            if (_segSlot != null) { ArrayPool<int>.Shared.Return(_segSlot); _segSlot = null; }
            if (_segStart != null) { ArrayPool<long>.Shared.Return(_segStart); _segStart = null; }
            if (_segEnd != null) { ArrayPool<long>.Shared.Return(_segEnd); _segEnd = null; }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long FinalizeSlotTicks(in IntervalSlot slot) =>
        slot.Count == 0 ? 0 : slot.MergedTicks + (slot.CurEnd - slot.CurStart);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long ResolveSlotTicks(in IntervalSlot slot, int bucket, int[] offsets, long[] startBuf, long[] endBuf) =>
        slot.OutOfOrder
            ? MergeAndSumTicks(startBuf.AsSpan(offsets[bucket], slot.Count), endBuf.AsSpan(offsets[bucket], slot.Count))
            : FinalizeSlotTicks(in slot);

    internal static void AssignOutOfOrderOffsets(
        IntervalSlot[] slots,
        int baseBucket,
        int[] offsets,
        int[] cursors,
        ref int totalOutOfOrder)
    {
        for (int i = 0; i < slots.Length; i++)
        {
            if (!slots[i].OutOfOrder) continue;
            int bucket = baseBucket + i;
            offsets[bucket] = totalOutOfOrder;
            cursors[bucket] = totalOutOfOrder;
            totalOutOfOrder += slots[i].Count;
        }
    }

    internal static bool TryAppendMonotonic(ref IntervalSlot slot, long startTicks, long endTicks)
    {
        int prevCount = slot.Count++;
        if (slot.OutOfOrder)
            return false;

        if (prevCount == 0)
        {
            slot.CurStart = startTicks;
            slot.CurEnd = endTicks;
            return true;
        }

        if (startTicks >= slot.CurStart)
        {
            if (startTicks <= slot.CurEnd)
            {
                if (endTicks > slot.CurEnd) slot.CurEnd = endTicks;
            }
            else
            {
                slot.MergedTicks += slot.CurEnd - slot.CurStart;
                slot.CurStart = startTicks;
                slot.CurEnd = endTicks;
            }
            return true;
        }

        slot.OutOfOrder = true;
        return false;
    }

    internal static long MergeAndSumTicks(Span<long> starts, Span<long> ends)
    {
        if (starts.Length == 0) return 0;
        if (starts.Length > 1)
            SortIntervalsByStart(starts, ends);

        long curStart = starts[0];
        long curEnd = ends[0];
        long total = 0;

        for (int i = 1; i < starts.Length; i++)
        {
            long s = starts[i];
            long e = ends[i];
            if (s <= curEnd)
            {
                if (e > curEnd) curEnd = e;
            }
            else
            {
                total += curEnd - curStart;
                curStart = s;
                curEnd = e;
            }
        }

        return total + (curEnd - curStart);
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

    internal static bool IsWithinDayTicks(long startTicks, long endTicks)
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
