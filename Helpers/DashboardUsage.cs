using System;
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
    public DashboardReport(
        DashboardUsage summary,
        (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] listedApps,
        (string ProcessName, AppUsageRecord Record, TimeSpan Duration) mostUsed,
        double[]? dailyHours = null,
        double[]? hourlyHours = null,
        bool[]? hasHourlySlot = null,
        List<AppUsageRecord>? detailRows = null)
    {
        Summary = summary;
        ListedApps = listedApps;
        MostUsed = mostUsed;
        DailyHours = dailyHours;
        HourlyHours = hourlyHours;
        HasHourlySlot = hasHourlySlot;
        DetailRows = detailRows;
    }

    public DashboardUsage Summary { get; }
    public (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] ListedApps { get; }
    public (string ProcessName, AppUsageRecord Record, TimeSpan Duration) MostUsed { get; }
    public double[]? DailyHours { get; }
    public double[]? HourlyHours { get; }
    public bool[]? HasHourlySlot { get; }
    public List<AppUsageRecord>? DetailRows { get; }
}
