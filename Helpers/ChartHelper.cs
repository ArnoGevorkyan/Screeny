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
            var hours = new double[48];
            hasSlot = new bool[48];
            var slots = new IntervalSlot[48];
            bool anyOutOfOrder = false;
            bool supportsDst = zone.SupportsDaylightSavingTime;
            long cachedUtcDay = long.MinValue;
            bool cachedDayConstant = !supportsDst;
            long cachedDayOffsetTicks = supportsDst ? 0 : zone.BaseUtcOffset.Ticks;
            long nowTicks = now.Ticks;
            var span = AsSpan(records);

            for (int i = 0; i < span.Length; i++)
                ProcessHourlyRecord(span[i], zone, supportsDst, nowTicks, ref cachedUtcDay, ref cachedDayConstant, ref cachedDayOffsetTicks, slots, ref anyOutOfOrder, null, null, null);

            if (!anyOutOfOrder)
            {
                for (int i = 0; i < 48; i++)
                {
                    if (slots[i].Count == 0) continue;
                    hasSlot[i] = true;
                    hours[i] = Math.Clamp(FinalizeSlotTicks(in slots[i]) / (double)TimeSpan.TicksPerHour, 0.0, 1.0);
                }
                return hours;
            }

            int totalOutOfOrder = 0;
            var offsets = ArrayPool<int>.Shared.Rent(48);
            var cursors = ArrayPool<int>.Shared.Rent(48);
            AssignOutOfOrderOffsets(slots, 0, offsets, cursors, ref totalOutOfOrder);

            var startBuf = ArrayPool<long>.Shared.Rent(totalOutOfOrder);
            var endBuf = ArrayPool<long>.Shared.Rent(totalOutOfOrder);
            try
            {
                for (int i = 0; i < span.Length; i++)
                    ProcessHourlyRecord(span[i], zone, supportsDst, nowTicks, ref cachedUtcDay, ref cachedDayConstant, ref cachedDayOffsetTicks, slots, ref anyOutOfOrder, cursors, startBuf, endBuf);

                for (int i = 0; i < 48; i++)
                {
                    if (slots[i].Count == 0) continue;
                    hasSlot[i] = true;
                    long totalTicks = ResolveSlotTicks(in slots[i], i, offsets, startBuf, endBuf);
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

        private static void ProcessHourlyRecord(
            AppUsageRecord record,
            TimeZoneInfo zone,
            bool supportsDst,
            long nowTicks,
            ref long cachedUtcDay,
            ref bool cachedDayConstant,
            ref long cachedDayOffsetTicks,
            IntervalSlot[] slots,
            ref bool anyOutOfOrder,
            int[]? cursors,
            long[]? startBuf,
            long[]? endBuf)
        {
            if (record.CapturedInterval is { } captured)
            {
                long startUtcTicks = captured.Start.UtcTicks;
                long endUtcTicks = captured.End.UtcTicks;
                if (endUtcTicks <= startUtcTicks) return;

                if (supportsDst)
                {
                    long utcDay = startUtcTicks / TimeSpan.TicksPerDay;
                    if (utcDay != cachedUtcDay)
                    {
                        cachedUtcDay = utcDay;
                        long checkStart = Math.Max(0, utcDay * TimeSpan.TicksPerDay - TimeSpan.TicksPerDay);
                        long checkEnd = Math.Min(DateTime.MaxValue.Ticks, (utcDay + 2) * TimeSpan.TicksPerDay);
                        var offStart = zone.GetUtcOffset(new DateTime(checkStart, DateTimeKind.Utc));
                        var offMid = zone.GetUtcOffset(new DateTime(startUtcTicks, DateTimeKind.Utc));
                        var offEnd = zone.GetUtcOffset(new DateTime(checkEnd, DateTimeKind.Utc));
                        cachedDayConstant = offStart == offMid && offMid == offEnd;
                        cachedDayOffsetTicks = offMid.Ticks;
                    }
                }

                if (cachedDayConstant)
                {
                    long localStart = startUtcTicks + cachedDayOffsetTicks;
                    long localEnd = endUtcTicks + cachedDayOffsetTicks;
                    if (localStart < 0 || localEnd > DateTime.MaxValue.Ticks) return;

                    if (captured.Start.Offset.Ticks == cachedDayOffsetTicks &&
                        captured.End.Offset.Ticks == cachedDayOffsetTicks)
                    {
                        if (!IsWithinDayTicks(localStart, localEnd)) return;
                        EmitWallHours(localStart, localEnd, slots, ref anyOutOfOrder, cursors, startBuf, endBuf);
                        return;
                    }

                    if (!UsageIntervals.IsWithinCapturedDay(captured.Start, captured.End, zone)) return;
                    for (long segStart = localStart; segStart < localEnd;)
                    {
                        long nextDay = segStart - (segStart % TimeSpan.TicksPerDay) + TimeSpan.TicksPerDay;
                        long segEnd = localEnd < nextDay ? localEnd : nextDay;
                        EmitWallHours(segStart, segEnd, slots, ref anyOutOfOrder, cursors, startBuf, endBuf);
                        segStart = segEnd;
                    }
                    return;
                }

                if (!UsageIntervals.IsWithinCapturedDay(captured.Start, captured.End, zone)) return;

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
                    int slotIndex = (wall.Hour << 1) | (repeated ? 1 : 0);
                    EmitHourlySlot(slotIndex, wall.Ticks, wall.Ticks + (until - cursor).Ticks, slots, ref anyOutOfOrder, cursors, startBuf, endBuf);
                    cursor = until;
                }
                return;
            }

            long wallStartTicks = record.StartTime.Ticks;
            long wallEndTicks = record.EndTime is { } we
                ? we.Ticks
                : (record.IsFocused ? nowTicks : wallStartTicks + record.Duration.Ticks);
            if (wallEndTicks <= wallStartTicks || !IsWithinDayTicks(wallStartTicks, wallEndTicks)) return;

            EmitWallHours(wallStartTicks, wallEndTicks, slots, ref anyOutOfOrder, cursors, startBuf, endBuf);
        }

        private static void EmitWallHours(
            long wallStartTicks,
            long wallEndTicks,
            IntervalSlot[] slots,
            ref bool anyOutOfOrder,
            int[]? cursors,
            long[]? startBuf,
            long[]? endBuf)
        {
            long dayStart = wallStartTicks - (wallStartTicks % TimeSpan.TicksPerDay);
            int firstHour = (int)((wallStartTicks - dayStart) / TimeSpan.TicksPerHour);
            long endDayStart = wallEndTicks - (wallEndTicks % TimeSpan.TicksPerDay);
            int lastHour = endDayStart > dayStart ? 23 : (int)((wallEndTicks - dayStart) / TimeSpan.TicksPerHour);

            for (int hour = firstHour; hour <= lastHour; hour++)
            {
                int slotIndex = hour << 1;
                if (cursors != null && !slots[slotIndex].OutOfOrder) continue;
                long slotStart = dayStart + hour * TimeSpan.TicksPerHour;
                long slotEnd = slotStart + TimeSpan.TicksPerHour;
                long overlapStart = wallStartTicks > slotStart ? wallStartTicks : slotStart;
                long overlapEnd = wallEndTicks < slotEnd ? wallEndTicks : slotEnd;
                if (overlapEnd > overlapStart)
                    EmitHourlySlot(slotIndex, overlapStart, overlapEnd, slots, ref anyOutOfOrder, cursors, startBuf, endBuf);
            }
        }

        private static void EmitHourlySlot(
            int slotIndex,
            long startTicks,
            long endTicks,
            IntervalSlot[] slots,
            ref bool anyOutOfOrder,
            int[]? cursors,
            long[]? startBuf,
            long[]? endBuf)
        {
            ref var slot = ref slots[slotIndex];
            if (cursors != null)
            {
                if (slot.OutOfOrder)
                {
                    int pos = cursors[slotIndex]++;
                    startBuf![pos] = startTicks;
                    endBuf![pos] = endTicks;
                }
            }
            else if (!TryAppendMonotonic(ref slot, startTicks, endTicks))
            {
                anyOutOfOrder = true;
            }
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
            ChartViewMode viewMode,
            TimePeriod timePeriod,
            DateTime selectedDate,
            DateTime? selectedEndDate = null)
        {
            if (chart == null) return;

            var seriesColor = GetSeriesColor();
            var now = DateTime.Now;
            var today = now.Date;
            var accessibleBars = new List<(string Hour, string Duration)>();

            if (viewMode == ChartViewMode.Hourly)
            {
                var hourlySlots = CalculateHourlyHours(usageRecords, TimeZoneInfo.Local, now, out var hasSlot);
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

                bool showCompact = selectedEndDate == null &&
                                   (selectedDate.Date == today || selectedDate.Date == today.AddDays(-1));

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
            else
            {
                int daysToShow;
                DateTime rangeStartDate;
                if (selectedEndDate.HasValue && selectedDate.Date <= selectedEndDate.Value.Date)
                {
                    rangeStartDate = selectedDate.Date;
                    daysToShow = (selectedEndDate.Value.Date - selectedDate.Date).Days + 1;
                }
                else
                {
                    daysToShow = timePeriod == TimePeriod.Weekly ? 7 : 1;
                    rangeStartDate = selectedDate.Date.AddDays(-(daysToShow - 1));
                }

                var yesterday = today.AddDays(-1);
                var culture = CultureInfo.CurrentCulture;
                var dailyHours = CalculateDailyHours(usageRecords, rangeStartDate, daysToShow, now);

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

                double yAxisMax = maxValue switch
                {
                    < 0.005 => 0.01,
                    < 0.05 => 0.1,
                    < 0.5 => 1,
                    _ => Math.Ceiling(maxValue * 1.2)
                };
                if (timePeriod == TimePeriod.Weekly)
                    yAxisMax = Math.Ceiling(yAxisMax / 2) * 2;

                bool rotateDateLabels = labels.Count > 12;
                double minStep = Math.Max(1, Math.Ceiling(labels.Count / 12.0));

                const double baseHourStep = 2;
                const int standardMaxYAxisIntervals = 6;
                double yAxisStep = timePeriod == TimePeriod.Weekly || yAxisMax > 4 ? baseHourStep : (yAxisMax < 0.1 ? 0.05 : 0.5);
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
                host.SetBars(accessibleBars);
        }
#endif
    }
}
