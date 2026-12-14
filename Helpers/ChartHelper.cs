#if !UNIT_TEST
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.UI.Xaml;
using SkiaSharp;
#endif
using ScreenTimeTracker.Models;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ScreenTimeTracker.Helpers
{
    public class ChartHelper
    {
        private struct IntervalSlot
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

                    if (!UsageIntervals.IsWithinCapturedDay(start, end, _zone)) return;
                    for (long segStart = localStart; segStart < localEnd;)
                    {
                        long nextDay = segStart - (segStart % TimeSpan.TicksPerDay) + TimeSpan.TicksPerDay;
                        long segEnd = localEnd < nextDay ? localEnd : nextDay;
                        EmitWall(segStart, segEnd);
                        segStart = segEnd;
                    }
                    return;
                }

                if (!UsageIntervals.IsWithinCapturedDay(start, end, _zone)) return;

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
        private static ReadOnlySpan<AppUsageRecord> AsSpan(IEnumerable<AppUsageRecord> records) =>
            records switch
            {
                List<AppUsageRecord> list => CollectionsMarshal.AsSpan(list),
                AppUsageRecord[] array => array,
                _ => CollectionsMarshal.AsSpan(records.ToList())
            };

        internal static double[] CalculateDailyHours(
            IEnumerable<AppUsageRecord> usageRecords,
            DateTime rangeStartDate,
            int daysToShow,
            DateTime now)
        {
            var values = new double[daysToShow];
            if (daysToShow <= 0) return values;

            long rangeStartTicks = rangeStartDate.Date.Ticks;
            long rangeEndTicks = rangeStartTicks + (long)daysToShow * TimeSpan.TicksPerDay;
            ComputeDailyFromSpan(AsSpan(usageRecords), rangeStartTicks, rangeEndTicks, now.Ticks, values);
            return values;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryExtractDailyInterval(
            AppUsageRecord record,
            long rangeStartTicks,
            long rangeEndTicks,
            long nowTicks,
            out long rawDayTicks,
            out long startTicks,
            out long endTicks,
            out bool isCaptured)
        {
            if (record.CapturedInterval is { } captured)
            {
                rawDayTicks = record.Date != default ? record.Date.Ticks : captured.Start.Date.Ticks;
                if (rawDayTicks < rangeStartTicks || rawDayTicks >= rangeEndTicks)
                {
                    startTicks = 0;
                    endTicks = 0;
                    isCaptured = true;
                    return false;
                }

                startTicks = captured.Start.UtcTicks;
                endTicks = captured.End.UtcTicks;
                if (endTicks <= startTicks)
                {
                    isCaptured = true;
                    return false;
                }

                long durTicks = record.Duration.Ticks;
                if (durTicks > 0 && endTicks - startTicks > durTicks)
                    endTicks = startTicks + durTicks;

                isCaptured = true;
                return true;
            }

            rawDayTicks = record.Date != default ? record.Date.Ticks : record.StartTime.Ticks;
            if (rawDayTicks < rangeStartTicks || rawDayTicks >= rangeEndTicks)
            {
                startTicks = 0;
                endTicks = 0;
                isCaptured = false;
                return false;
            }

            startTicks = record.StartTime.Ticks;
            long wallDurTicks = record.Duration.Ticks;
            if (record.EndTime is { } end)
                endTicks = wallDurTicks > 0 ? startTicks + wallDurTicks : end.Ticks;
            else if (record.IsFocused)
                endTicks = nowTicks > startTicks ? nowTicks : startTicks + wallDurTicks;
            else
                endTicks = startTicks + wallDurTicks;

            isCaptured = false;
            return endTicks > startTicks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long FinalizeSlotTicks(in IntervalSlot slot) =>
            slot.Count == 0 ? 0 : slot.MergedTicks + (slot.CurEnd - slot.CurStart);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long ResolveSlotTicks(in IntervalSlot slot, int bucket, int[] offsets, long[] startBuf, long[] endBuf) =>
            slot.OutOfOrder
                ? MergeAndSumTicks(startBuf.AsSpan(offsets[bucket], slot.Count), endBuf.AsSpan(offsets[bucket], slot.Count))
                : FinalizeSlotTicks(in slot);

        private static void AssignOutOfOrderOffsets(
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

        private static void ComputeDailyFromSpan(
            ReadOnlySpan<AppUsageRecord> records,
            long rangeStartTicks,
            long rangeEndTicks,
            long nowTicks,
            double[] values)
        {
            int daysToShow = values.Length;
            var capturedSlots = new IntervalSlot[daysToShow];
            IntervalSlot[]? wallSlots = null;
            bool anyOutOfOrder = false;
            long cachedDayStart = long.MinValue;
            long cachedDayEnd = long.MinValue;
            int cachedDayIndex = -1;

            for (int i = 0; i < records.Length; i++)
            {
                if (!TryExtractDailyInterval(records[i], rangeStartTicks, rangeEndTicks, nowTicks,
                        out long rawDayTicks, out long startTicks, out long endTicks, out bool isCaptured))
                    continue;

                int dayIndex;
                if (rawDayTicks >= cachedDayStart && rawDayTicks < cachedDayEnd)
                {
                    dayIndex = cachedDayIndex;
                }
                else
                {
                    dayIndex = (int)((rawDayTicks - rangeStartTicks) / TimeSpan.TicksPerDay);
                    cachedDayIndex = dayIndex;
                    cachedDayStart = rangeStartTicks + dayIndex * TimeSpan.TicksPerDay;
                    cachedDayEnd = cachedDayStart + TimeSpan.TicksPerDay;
                }

                if (isCaptured)
                {
                    if (!TryAppendMonotonic(ref capturedSlots[dayIndex], startTicks, endTicks))
                        anyOutOfOrder = true;
                }
                else
                {
                    wallSlots ??= new IntervalSlot[daysToShow];
                    if (!TryAppendMonotonic(ref wallSlots[dayIndex], startTicks, endTicks))
                        anyOutOfOrder = true;
                }
            }

            if (!anyOutOfOrder)
            {
                for (int i = 0; i < daysToShow; i++)
                {
                    long totalTicks = FinalizeSlotTicks(in capturedSlots[i]);
                    if (wallSlots != null) totalTicks += FinalizeSlotTicks(in wallSlots[i]);
                    if (totalTicks > 0)
                        values[i] = Math.Min(24.0, totalTicks / (double)TimeSpan.TicksPerHour);
                }
                return;
            }

            int bucketCount = wallSlots != null ? daysToShow * 2 : daysToShow;
            int totalOutOfOrder = 0;
            var offsets = ArrayPool<int>.Shared.Rent(bucketCount);
            var cursors = ArrayPool<int>.Shared.Rent(bucketCount);
            AssignOutOfOrderOffsets(capturedSlots, 0, offsets, cursors, ref totalOutOfOrder);
            if (wallSlots != null)
                AssignOutOfOrderOffsets(wallSlots, daysToShow, offsets, cursors, ref totalOutOfOrder);

            var startBuf = ArrayPool<long>.Shared.Rent(totalOutOfOrder);
            var endBuf = ArrayPool<long>.Shared.Rent(totalOutOfOrder);
            try
            {
                cachedDayStart = long.MinValue;
                cachedDayEnd = long.MinValue;
                cachedDayIndex = -1;
                for (int i = 0; i < records.Length; i++)
                {
                    if (!TryExtractDailyInterval(records[i], rangeStartTicks, rangeEndTicks, nowTicks,
                            out long rawDayTicks, out long startTicks, out long endTicks, out bool isCaptured))
                        continue;

                    int dayIndex;
                    if (rawDayTicks >= cachedDayStart && rawDayTicks < cachedDayEnd)
                    {
                        dayIndex = cachedDayIndex;
                    }
                    else
                    {
                        dayIndex = (int)((rawDayTicks - rangeStartTicks) / TimeSpan.TicksPerDay);
                        cachedDayIndex = dayIndex;
                        cachedDayStart = rangeStartTicks + dayIndex * TimeSpan.TicksPerDay;
                        cachedDayEnd = cachedDayStart + TimeSpan.TicksPerDay;
                    }

                    int bucket;
                    if (isCaptured)
                    {
                        if (!capturedSlots[dayIndex].OutOfOrder) continue;
                        bucket = dayIndex;
                    }
                    else
                    {
                        if (!wallSlots![dayIndex].OutOfOrder) continue;
                        bucket = daysToShow + dayIndex;
                    }

                    int pos = cursors[bucket]++;
                    startBuf[pos] = startTicks;
                    endBuf[pos] = endTicks;
                }

                for (int i = 0; i < daysToShow; i++)
                {
                    long totalTicks = ResolveSlotTicks(in capturedSlots[i], i, offsets, startBuf, endBuf);
                    if (wallSlots != null)
                        totalTicks += ResolveSlotTicks(in wallSlots[i], daysToShow + i, offsets, startBuf, endBuf);
                    if (totalTicks > 0)
                        values[i] = Math.Min(24.0, totalTicks / (double)TimeSpan.TicksPerHour);
                }
            }
            finally
            {
                ArrayPool<long>.Shared.Return(startBuf);
                ArrayPool<long>.Shared.Return(endBuf);
                ArrayPool<int>.Shared.Return(offsets);
                ArrayPool<int>.Shared.Return(cursors);
            }
        }

        internal static double[] CalculateHourlyHours(
            IEnumerable<AppUsageRecord> records,
            TimeZoneInfo zone,
            DateTime now,
            out bool[] hasSlot)
        {
            long nowTicks = now.Ticks;
            var span = AsSpan(records);
            using var acc = new HourlyIntervalAccumulator(zone);
            for (int i = 0; i < span.Length; i++)
            {
                var record = span[i];
                if (record.CapturedInterval is { } captured)
                {
                    acc.AddCaptured(captured.Start, captured.End);
                }
                else
                {
                    long wallStartTicks = record.StartTime.Ticks;
                    long wallEndTicks = record.EndTime is { } we
                        ? we.Ticks
                        : (record.IsFocused ? nowTicks : wallStartTicks + record.Duration.Ticks);
                    acc.AddWall(wallStartTicks, wallEndTicks);
                }
            }
            return acc.Finish(out hasSlot);
        }

        private static bool TryAppendMonotonic(ref IntervalSlot slot, long startTicks, long endTicks)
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

        private static long MergeAndSumTicks(Span<long> starts, Span<long> ends)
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

        private static bool IsWithinDayTicks(long startTicks, long endTicks)
        {
            long startDay = startTicks - (startTicks % TimeSpan.TicksPerDay);
            long endDay = endTicks - (endTicks % TimeSpan.TicksPerDay);
            return endDay == startDay || (endTicks == endDay && endDay == startDay + TimeSpan.TicksPerDay);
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

#if !UNIT_TEST
        private static SKColor GetSeriesColor()
        {
            try
            {
                if (Application.Current?.Resources is { } resources &&
                    resources.TryGetValue("SystemAccentColor", out object? accentColorObj) &&
                    accentColorObj is Windows.UI.Color accentColor)
                    return new SKColor(accentColor.R, accentColor.G, accentColor.B);
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
            return SKColors.DodgerBlue;
        }

        private static SolidColorPaint CreateSeparatorPaint() => new(SKColors.LightGray.WithAlpha(100));

        private static Axis[] CreateXAxes(IList<string> labels, double rotation, double minStep) =>
        [
            new Axis
            {
                Labels = labels,
                LabelsRotation = rotation,
                ForceStepToMin = true,
                MinStep = minStep,
                TextSize = 11,
                SeparatorsPaint = CreateSeparatorPaint()
            }
        ];

        private static Axis[] CreateYAxes(double maxLimit, double minStep) =>
        [
            new Axis
            {
                Name = string.Empty,
                NamePaint = null,
                NameTextSize = 12,
                TextSize = 11,
                MinLimit = 0,
                MaxLimit = maxLimit,
                ForceStepToMin = true,
                MinStep = minStep,
                Labeler = TimeUtil.FormatHoursForYAxis,
                SeparatorsPaint = CreateSeparatorPaint()
            }
        ];

        private static ColumnSeries<double> CreateColumnSeries(List<double> values, SKColor seriesColor) =>
            new()
            {
                Values = values,
                Fill = new SolidColorPaint(seriesColor),
                Stroke = null,
                Name = "Usage"
            };

        public static void UpdateUsageChart(
            LiveChartsCore.SkiaSharpView.WinUI.CartesianChart chart,
            IEnumerable<AppUsageRecord> usageRecords,
            DateTime selectedDate,
            DateTime? selectedEndDate = null)
        {
            if (chart == null) return;

            var now = DateTime.Now;
            if (selectedEndDate is not { } endDate)
            {
                var hourlySlots = CalculateHourlyHours(usageRecords, TimeZoneInfo.Local, now, out var hasSlot);
                ApplyHourlyChart(chart, hourlySlots, hasSlot, selectedDate, now);
            }
            else
            {
                var rangeStartDate = selectedDate.Date;
                int daysToShow = Math.Max(1, (endDate.Date - rangeStartDate).Days + 1);
                var dailyHours = CalculateDailyHours(usageRecords, rangeStartDate, daysToShow, now);
                ApplyDailyChart(chart, dailyHours, rangeStartDate, now);
            }
        }

        internal static void UpdateUsageChart(
            LiveChartsCore.SkiaSharpView.WinUI.CartesianChart chart,
            DashboardReport report,
            DateTime selectedDate,
            DateTime? selectedEndDate = null)
        {
            if (chart == null || report == null) return;

            var now = DateTime.Now;
            if (selectedEndDate is not { })
            {
                var hourlySlots = report.HourlyHours is { Length: 48 } h ? (double[])h.Clone() : new double[48];
                var hasSlot = report.HasHourlySlot is { Length: 48 } s ? (bool[])s.Clone() : new bool[48];
                ApplyHourlyChart(chart, hourlySlots, hasSlot, selectedDate, now);
            }
            else
            {
                var rangeStartDate = selectedDate.Date;
                int daysToShow = Math.Max(1, (selectedEndDate.Value.Date - rangeStartDate).Days + 1);
                var dailyHours = report.DailyHours is { Length: var len } d && len == daysToShow ? d : new double[daysToShow];
                ApplyDailyChart(chart, dailyHours, rangeStartDate, now);
            }
        }

        private static void ApplyHourlyChart(
            LiveChartsCore.SkiaSharpView.WinUI.CartesianChart chart,
            double[] hourlySlots,
            bool[] hasSlot,
            DateTime selectedDate,
            DateTime now)
        {
            var seriesColor = GetSeriesColor();
            var today = now.Date;
            var accessibleBars = new List<(string Hour, string Duration)>();
            {
                var nonZeroHours = new List<int>(24);
                for (int hr = 0; hr < 24; hr++)
                {
                    if (hasSlot[hr << 1] || hasSlot[(hr << 1) | 1])
                        nonZeroHours.Add(hr);
                }

                bool hasUsage = nonZeroHours.Count > 0;
                if (!hasUsage)
                {
                    hourlySlots[now.Hour << 1] = 0.001;
                    hasSlot[now.Hour << 1] = true;
                    nonZeroHours.Add(now.Hour);
                }

                bool showCompact = selectedDate.Date == today || selectedDate.Date == today.AddDays(-1);

                List<int> displayHours;
                if (showCompact)
                {
                    displayHours = nonZeroHours;
                }
                else
                {
                    int earliestHour = nonZeroHours[0];
                    int latestHour = nonZeroHours[^1];
                    int filteredStartHour;
                    int filteredEndHour;

                    if (nonZeroHours.Count <= 3)
                    {
                        int middleHour = (earliestHour + latestHour) / 2;
                        filteredStartHour = Math.Clamp(middleHour - 3, 0, earliestHour);
                        filteredEndHour = Math.Clamp(middleHour + 3, latestHour, 23);
                    }
                    else
                    {
                        filteredStartHour = Math.Max(0, earliestHour - 1);
                        filteredEndHour = Math.Min(23, latestHour + 1);
                    }

                    while (filteredEndHour - filteredStartHour < 5 && (filteredStartHour > 0 || filteredEndHour < 23))
                    {
                        if (filteredStartHour > 0) filteredStartHour--; else filteredEndHour++;
                    }

                    displayHours = new List<int>(Math.Max(0, filteredEndHour - filteredStartHour + 1));
                    for (int h = filteredStartHour; h <= filteredEndHour; h++)
                        displayHours.Add(h);
                }

                var values = new List<double>(displayHours.Count + 1);
                var labels = new List<string>(displayHours.Count + 1);
                bool useShortLabels = chart.ActualWidth < 500;
                bool useMediumLabels = !useShortLabels && chart.ActualWidth < 700;

                foreach (int hr in displayHours)
                {
                    int clockHour = hr % 12 == 0 ? 12 : hr % 12;
                    string period = hr >= 12 ? "PM" : "AM";
                    string hour = $"{clockHour} {period}";
                    string label = useShortLabels ? $"{clockHour}{(hr >= 12 ? "p" : "a")}"
                        : useMediumLabels ? $"{clockHour}{period}" : hour;
                    int firstIdx = hr << 1;
                    int secondIdx = firstIdx | 1;
                    bool hasRepeatedHour = hasSlot[secondIdx];
                    if (!showCompact || !hasRepeatedHour || hasSlot[firstIdx])
                    {
                        AddBar(hourlySlots[firstIdx],
                            hasRepeatedHour ? $"{label} (1st)" : label,
                            hasRepeatedHour ? $"{hour} (first occurrence)" : hour);
                    }
                    if (hasRepeatedHour)
                        AddBar(hourlySlots[secondIdx], $"{label} (2nd)", $"{hour} (second occurrence)");
                }

                void AddBar(double hours, string axisLabel, string hour)
                {
                    values.Add(hours);
                    labels.Add(axisLabel);
                    if (hasUsage && hours > 0)
                    {
                        var duration = TimeSpan.FromTicks((long)Math.Round(hours * TimeSpan.TicksPerHour));
                        accessibleBars.Add((hour, TimeFormatter.FormatTimeSpan(duration)));
                    }
                }

                // Reuse existing series to avoid visual jump animations on every live tick.
                if (chart.Series?.FirstOrDefault() is ColumnSeries<double> existingSeries)
                {
                    existingSeries.Values = values;
                }
                else
                {
                    var series = CreateColumnSeries(values, seriesColor);
                    series.Padding = 0;
                    series.AnimationsSpeed = TimeSpan.Zero;
                    series.EasingFunction = null;
                    chart.Series = [series];
                }

                chart.AnimationsSpeed = TimeSpan.Zero;
                chart.XAxes = CreateXAxes(labels, useShortLabels ? 0 : 45, 1);
                chart.YAxes = CreateYAxes(1, 0.25);
            }

            chart.LegendPosition = LiveChartsCore.Measure.LegendPosition.Hidden;

            if (chart.Parent is HourlyChartHost host)
                host.SetBars(accessibleBars);
        }

        private static void ApplyDailyChart(
            LiveChartsCore.SkiaSharpView.WinUI.CartesianChart chart,
            double[] dailyHours,
            DateTime rangeStartDate,
            DateTime now)
        {
            var seriesColor = GetSeriesColor();
            var today = now.Date;
            var yesterday = today.AddDays(-1);
            var culture = CultureInfo.CurrentCulture;
            int daysToShow = dailyHours.Length;
            {
                var values = new List<double>(daysToShow);
                var labels = new List<string>(daysToShow);
                bool allZero = true;
                double maxValue = 0;
                int todayIndex = -1;

                for (int i = 0; i < daysToShow; i++)
                {
                    var date = rangeStartDate.AddDays(i);
                    double hours = dailyHours[i];
                    values.Add(hours);
                    if (hours >= 0.0001) allZero = false;
                    if (hours > maxValue) maxValue = hours;

                    if (date == today)
                    {
                        todayIndex = i;
                        labels.Add("Today");
                    }
                    else if (date == yesterday)
                    {
                        labels.Add("Yesterday");
                    }
                    else
                    {
                        labels.Add(date.ToString("MMM d", culture));
                    }
                }

                if (allZero || maxValue < 0.001)
                {
                    values[todayIndex >= 0 ? todayIndex : values.Count - 1] = 0.001;
                    maxValue = 0.001;
                }

                double yAxisMax = Math.Ceiling((maxValue switch
                {
                    < 0.005 => 0.01,
                    < 0.05 => 0.1,
                    < 0.5 => 1,
                    _ => Math.Ceiling(maxValue * 1.2)
                }) / 2) * 2;

                bool rotateDateLabels = labels.Count > 12;
                double minStep = Math.Max(1, Math.Ceiling(labels.Count / 12.0));

                const double baseHourStep = 2;
                const int standardMaxYAxisIntervals = 6;
                double yAxisStep = baseHourStep;
                if (yAxisMax > baseHourStep * standardMaxYAxisIntervals)
                {
                    int maxYAxisIntervals = rotateDateLabels ? 4 : standardMaxYAxisIntervals;
                    yAxisStep = baseHourStep * Math.Ceiling(yAxisMax / (baseHourStep * maxYAxisIntervals));
                }

                var series = CreateColumnSeries(values, seriesColor);
                series.MaxBarWidth = 30;
                chart.XAxes = CreateXAxes(labels, rotateDateLabels ? 45 : 0, minStep);
                chart.YAxes = CreateYAxes(yAxisMax, yAxisStep);
                chart.Series = [series];
            }

            chart.LegendPosition = LiveChartsCore.Measure.LegendPosition.Hidden;

            if (chart.Parent is HourlyChartHost host)
                host.SetBars([]);
        }
#endif
    }
}
