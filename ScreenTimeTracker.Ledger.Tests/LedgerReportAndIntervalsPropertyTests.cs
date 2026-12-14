using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Ledger.Tests;

[TestClass]
public sealed class LedgerReportAndIntervalsPropertyTests : LedgerFixture
{
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly TimeZoneInfo Kolkata = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
    private static readonly TimeZoneInfo Chatham = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Chatham");
    private static readonly TimeZoneInfo Havana = TimeZoneInfo.FindSystemTimeZoneById("America/Havana");
    private static readonly TimeZoneInfo Santiago = TimeZoneInfo.FindSystemTimeZoneById("America/Santiago");
    private static readonly TimeZoneInfo Tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

    private sealed record OverlayVisit(string Process, int OffsetSeconds, int DurationMs, bool InSaved, bool InPending, bool DuplicatedInPending);

    private enum LiveKind { None, StillOpen, FinalizedAlreadyInSaved, FinalizedAlreadyInPending, FinalizedUnrepresented }

    private sealed record OverlayScenario(OverlayVisit[] Visits, LiveKind Live, string LiveProcess, int LiveDurationMs)
    {
        public override string ToString() =>
            $"Visits={Visits.Length}, Live={Live} ({LiveProcess}, {LiveDurationMs}ms)";
    }

    [TestMethod]
    public void ReportOverlays_SavedPendingAndLive_CountEveryDistinctVisitExactlyOnce()
    {
        var processes = new[] { "fixture-editor", "fixture-browser", "fixture-notes", "Idle / Away", "svchost" };

        PropertyCheck.ForAll(
            generate: rng =>
            {
                int count = rng.NextInt(1, 10);
                var visits = new OverlayVisit[count];
                int offset = 0;
                for (int i = 0; i < count; i++)
                {
                    int durationMs = rng.EdgeOrRange(500, 120_000, [500, 2000, 3000, 4999, 5000, 10_000, 60_000], 0.5);
                    bool inSaved = rng.NextBool(0.6);
                    bool inPending = !inSaved || rng.NextBool(0.5);
                    visits[i] = new OverlayVisit(rng.Pick(processes), offset, durationMs, inSaved, inPending, inPending && rng.NextBool(0.3));
                    offset += Math.Max(1, durationMs / 1000) + 5;
                }

                var live = rng.Pick<LiveKind>(Enum.GetValues<LiveKind>());
                int liveMs = rng.EdgeOrRange(1000, 30_000, [2000, 4999, 5000, 12_000], 0.5);
                return new OverlayScenario(visits, live, rng.Pick(processes), liveMs);
            },
            shrink: s => PropertyShrink.Array(s.Visits, minLength: 1).Select(v => s with { Visits = v }),
            property: scenario =>
            {
                string dbPath = CreateTrialDbPath();
                try
                {
                    var day = new DateTime(2026, 5, 20);
                    var baseTime = new DateTimeOffset(day.AddHours(9), TimeSpan.Zero);
                    var savedSlices = new List<UsageSlice>();
                    var pendingSlices = new List<UsageSlice>();
                    var expectedDistinct = new Dictionary<StoredUsageSliceKey, UsageSlice>();

                    using var db = OpenDatabaseAt(dbPath);
                    foreach (var v in scenario.Visits)
                    {
                        var start = baseTime.AddSeconds(v.OffsetSeconds);
                        var dur = TimeSpan.FromMilliseconds(v.DurationMs);
                        Assert.IsTrue(UsageSlice.TryCreate(v.Process, v.Process, "Doc", start, start + dur, dur, out var slice));
                        Assert.IsNotNull(slice);

                        if (v.InSaved)
                        {
                            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice));
                            savedSlices.Add(slice);
                            expectedDistinct[slice.StorageKey] = slice;
                        }
                        if (v.InPending)
                        {
                            pendingSlices.Add(slice);
                            if (v.DuplicatedInPending) pendingSlices.Add(slice);
                            expectedDistinct.TryAdd(slice.StorageKey, slice);
                        }
                    }

                    UsageSlice? liveTarget = scenario.Live switch
                    {
                        LiveKind.FinalizedAlreadyInSaved when savedSlices.Count > 0 => savedSlices[0],
                        LiveKind.FinalizedAlreadyInPending when pendingSlices.Count > 0 => pendingSlices[0],
                        LiveKind.FinalizedUnrepresented => MakeSlice(scenario.LiveProcess, baseTime.AddHours(5), scenario.LiveDurationMs),
                        _ => null,
                    };

                    UsageReportSnapshot MakeSnapshot(UsageReportEvidence evidence)
                    {
                        UsageReportSnapshot.LiveVisit? liveVisit = scenario.Live switch
                        {
                            LiveKind.None => null,
                            LiveKind.StillOpen => new UsageReportSnapshot.LiveVisit(
                                new AppUsageRecord
                                {
                                    ProcessName = scenario.LiveProcess,
                                    ApplicationName = scenario.LiveProcess,
                                    Date = day,
                                    StartTime = baseTime.AddHours(6).DateTime,
                                    IsFocused = true,
                                    _accumulatedDuration = TimeSpan.FromMilliseconds(scenario.LiveDurationMs)
                                },
                                new TaskCompletionSource<UsageSlice?>().Task),
                            _ when liveTarget != null => new UsageReportSnapshot.LiveVisit(
                                new AppUsageRecord
                                {
                                    ProcessName = liveTarget.ProcessName,
                                    ApplicationName = liveTarget.ApplicationName,
                                    Date = day,
                                    StartTime = liveTarget.StartTime.DateTime,
                                    IsFocused = true,
                                    _accumulatedDuration = liveTarget.Duration
                                },
                                Task.FromResult<UsageSlice?>(liveTarget)),
                            _ => null,
                        };
                        return new UsageReportSnapshot([.. pendingSlices], liveVisit, evidence);
                    }

                    var detailEvidence = new UsageReportEvidence();
                    var hourly = new List<AppUsageRecord>();
                    var detailRows = db.GetDetailRecordsWithLive(day, MakeSnapshot(detailEvidence), hourly, requireHistory: true)!;

                    var rangeEvidence = new UsageReportEvidence();
                    var rangeRows = db.GetDashboardRecordsWithLive(day, day, MakeSnapshot(rangeEvidence))!;

                    // Compute exact expected totals per reportable process from saved U pending U unrepresented live.
                    var expectedPerProcess = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    foreach (var slice in expectedDistinct.Values)
                    {
                        if (DashboardUsage.GetReportableProcessName(slice.ProcessName) is not { } reportable) continue;
                        expectedPerProcess[reportable] = expectedPerProcess.GetValueOrDefault(reportable) + slice.Duration.Ticks;
                    }

                    bool liveShouldAdd = scenario.Live == LiveKind.StillOpen
                        ? scenario.LiveDurationMs >= 5000 && DashboardUsage.GetReportableProcessName(scenario.LiveProcess) != null
                        : liveTarget != null && !expectedDistinct.ContainsKey(liveTarget.StorageKey) &&
                          liveTarget.Duration.TotalMilliseconds >= 5000 &&
                          DashboardUsage.GetReportableProcessName(liveTarget.ProcessName) != null;

                    if (liveShouldAdd)
                    {
                        var liveName = scenario.Live == LiveKind.StillOpen ? scenario.LiveProcess : liveTarget!.ProcessName;
                        var reportable = DashboardUsage.GetReportableProcessName(liveName)!;
                        long liveTicks = scenario.Live == LiveKind.StillOpen
                            ? TimeSpan.FromMilliseconds(scenario.LiveDurationMs).Ticks
                            : liveTarget!.Duration.Ticks;
                        expectedPerProcess[reportable] = expectedPerProcess.GetValueOrDefault(reportable) + liveTicks;
                    }

                    // Range report rows must sum to exact deduplicated eligible ticks (no double-counting saved/pending/live).
                    long expectedTotalTicks = expectedPerProcess.Values.Sum();
                    Assert.AreEqual(expectedTotalTicks, rangeRows.Sum(r => r.Duration.Ticks),
                        "GetDashboardRecordsWithLive double-counted or dropped a visit across saved/pending/live overlays.");

                    // Detail report groups BEFORE >=5s listing filter and sorts deterministically.
                    var expectedListed = expectedPerProcess
                        .Where(kv => kv.Value >= DashboardUsage.ShortestListedVisit.Ticks)
                        .OrderByDescending(kv => kv.Value)
                        .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                        .Select(kv => (kv.Key, kv.Value))
                        .ToArray();

                    CollectionAssert.AreEqual(expectedListed,
                        detailRows.Select(r => (r.ProcessName, r.Duration.Ticks)).ToArray(),
                        "GetDetailRecordsWithLive must group before filtering and match exact deduplicated totals.");
                }
                finally
                {
                    CleanupTrialDb(dbPath);
                }
            },
            trials: 90);
    }

    private enum LegacyRowKind
    {
        UnfinishedAutosave,
        FinishedLegacyFocused,
        LongVisitSupportedBySpan,
        LongVisitExceedingSpan
    }

    private sealed record LegacyRowSpec(LegacyRowKind Kind, int DurationHours, int DurationExtraMinutes, int SpanMinusDurationMinutes);

    [TestMethod]
    public void LegacyRows_AutosavesExcluded_FinishedFocusedIncluded_LongSpanCapEnforced()
    {
        PropertyCheck.ForAll(
            generate: rng =>
            {
                int count = rng.NextInt(1, 6);
                var rows = new LegacyRowSpec[count];
                for (int i = 0; i < count; i++)
                {
                    var kind = rng.Pick<LegacyRowKind>(Enum.GetValues<LegacyRowKind>());
                    int hours = kind is LegacyRowKind.LongVisitSupportedBySpan or LegacyRowKind.LongVisitExceedingSpan
                        ? rng.EdgeOrRange(17, 23, [17, 18, 20, 23], 0.5)
                        : rng.EdgeOrRange(0, 4, [0, 1, 2], 0.5);
                    int mins = rng.NextInt(1, 55);
                    int spanDelta = kind == LegacyRowKind.LongVisitExceedingSpan
                        ? -rng.EdgeOrRange(1, 600, [1, 30, 120, 600], 0.5)
                        : rng.EdgeOrRange(0, 30, [0, 1, 15], 0.5);
                    rows[i] = new LegacyRowSpec(kind, hours, mins, spanDelta);
                }
                return rows;
            },
            shrink: rows => PropertyShrink.Array(rows, minLength: 1),
            property: rows =>
            {
                string dbPath = CreateTrialDbPath();
                try
                {
                    var day = new DateTime(2026, 5, 20);
                    using (var init = OpenDatabaseAt(dbPath)) { }

                    using (var conn = new SqliteConnection($"Data Source={dbPath}"))
                    {
                        conn.Open();
                        for (int i = 0; i < rows.Length; i++)
                        {
                            var r = rows[i];
                            string proc = $"fixture-legacy-{i}";
                            var start = day.AddMinutes(i + 1);
                            var storedDuration = TimeSpan.FromHours(r.DurationHours) + TimeSpan.FromMinutes(r.DurationExtraMinutes);
                            var spanDuration = storedDuration + TimeSpan.FromMinutes(r.SpanMinusDurationMinutes);
                            if (spanDuration < TimeSpan.FromMinutes(1)) spanDuration = TimeSpan.FromMinutes(1);

                            using var cmd = conn.CreateCommand();
                            cmd.CommandText = """
                                INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused)
                                VALUES ($d, $p, $p, $s, $e, $ms, $f);
                                """;
                            cmd.Parameters.AddWithValue("$d", "2026-05-20");
                            cmd.Parameters.AddWithValue("$p", proc);
                            cmd.Parameters.AddWithValue("$s", start.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
                            cmd.Parameters.AddWithValue("$e", r.Kind == LegacyRowKind.UnfinishedAutosave
                                ? DBNull.Value
                                : (start + spanDuration).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
                            cmd.Parameters.AddWithValue("$ms", storedDuration.TotalMilliseconds);
                            cmd.Parameters.AddWithValue("$f", r.Kind is LegacyRowKind.UnfinishedAutosave or LegacyRowKind.FinishedLegacyFocused ? 1 : 0);
                            cmd.ExecuteNonQuery();
                        }
                    }

                    using var db = OpenDatabaseAt(dbPath);
                    var raw = db.GetRawRecordsForDateRange(day, day);
                    var detail = db.GetDetailRecordsWithLive(day, new([], null, null), requireHistory: true)!;
                    var calc = DashboardUsage.Calculate(raw, day, day, day.AddDays(1));

                    for (int i = 0; i < rows.Length; i++)
                    {
                        var r = rows[i];
                        string proc = $"fixture-legacy-{i}";
                        var rawRow = raw.Single(x => x.ProcessName == proc);
                        var storedDuration = TimeSpan.FromHours(r.DurationHours) + TimeSpan.FromMinutes(r.DurationExtraMinutes);

                        switch (r.Kind)
                        {
                            case LegacyRowKind.UnfinishedAutosave:
                                Assert.IsNull(rawRow.EndTime);
                                Assert.IsTrue(rawRow.IsFocused);
                                Assert.IsFalse(detail.Any(x => x.ProcessName == proc), "Unfinished autosave must be excluded from detail report.");
                                Assert.IsFalse(calc.Visits.Any(x => x.ProcessName == proc), "Unfinished autosave must be excluded from DashboardUsage.");
                                break;

                            case LegacyRowKind.FinishedLegacyFocused:
                                Assert.IsFalse(rawRow.IsFocused, "Saved row with end_time IS NOT NULL must be treated as finished even if is_focused=1.");
                                Assert.AreEqual(storedDuration, detail.Single(x => x.ProcessName == proc).Duration);
                                break;

                            case LegacyRowKind.LongVisitSupportedBySpan:
                                Assert.AreEqual(storedDuration, rawRow.Duration,
                                    "Long visit >16h supported by its recorded time span must preserve full duration.");
                                Assert.AreEqual(storedDuration, detail.Single(x => x.ProcessName == proc).Duration);
                                break;

                            case LegacyRowKind.LongVisitExceedingSpan:
                                Assert.AreEqual(AppUsageRecord.LegacyVisitLimit, rawRow.Duration,
                                    "Legacy row >16h exceeding its recorded span must cap at LegacyVisitLimit (16h).");
                                break;
                        }
                    }
                }
                finally
                {
                    CleanupTrialDb(dbPath);
                }
            },
            trials: 80);
    }

    private sealed record MixedTimestampRow(
        int DayOffset,
        int Hour,
        int Minute,
        int Second,
        int FractionalTicks,
        bool UseSpaceSeparator,
        int FractionalDigits,
        string OffsetSuffix,
        string Process);

    [TestMethod]
    public void RangeQuery_MixedTimestampSeparatorsPrecisionAndOffsets_OrdersStrictlyByRecordedStart()
    {
        var offsets = new[] { "", "Z", "-05:00", "+02:00", "-08:00" };
        var processes = new[] { "alpha", "beta", "gamma" };

        PropertyCheck.ForAll(
            generate: rng =>
            {
                int count = rng.NextInt(2, 12);
                var rows = new MixedTimestampRow[count];
                for (int i = 0; i < count; i++)
                {
                    int frac = rng.EdgeOrRange(0, 9_999_999, [0, 1, 500_000, 1_000_000, 9_999_999], 0.4);
                    rows[i] = new MixedTimestampRow(
                        DayOffset: rng.NextInt(0, 1),
                        Hour: rng.EdgeOrRange(0, 23, [0, 8, 12, 18, 23], 0.5),
                        Minute: rng.EdgeOrRange(0, 59, [0, 15, 30, 59], 0.5),
                        Second: rng.EdgeOrRange(0, 59, [0, 1, 30, 59], 0.5),
                        FractionalTicks: frac,
                        UseSpaceSeparator: rng.NextBool(),
                        FractionalDigits: rng.Pick<int>([0, 1, 3, 7]),
                        OffsetSuffix: rng.Pick(offsets),
                        Process: rng.Pick(processes));
                }
                return rows;
            },
            shrink: rows => PropertyShrink.Array(rows, minLength: 2),
            property: rows =>
            {
                string dbPath = CreateTrialDbPath();
                try
                {
                    var baseDay = new DateTime(2026, 5, 20);
                    using (var init = OpenDatabaseAt(dbPath)) { }

                    var expectedKeys = new List<(string Date, string WallSec, double Frac, string RawStart, string Process, int Id)>();
                    using (var conn = new SqliteConnection($"Data Source={dbPath}"))
                    {
                        conn.Open();
                        for (int i = 0; i < rows.Length; i++)
                        {
                            var r = rows[i];
                            var day = baseDay.AddDays(r.DayOffset);
                            var dateStr = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                            string sep = r.UseSpaceSeparator ? " " : "T";
                            string wallBase = $"{dateStr}{sep}{r.Hour:D2}:{r.Minute:D2}:{r.Second:D2}";
                            string fracText = r.FractionalDigits == 0
                                ? ""
                                : "." + r.FractionalTicks.ToString("D7", CultureInfo.InvariantCulture)[..r.FractionalDigits];
                            string startText = wallBase + fracText + r.OffsetSuffix;
                            var endDt = day.AddHours(r.Hour).AddMinutes(r.Minute).AddSeconds(r.Second + 10);
                            string endText = $"{endDt:yyyy-MM-dd}{sep}{endDt:HH:mm:ss}{fracText}{r.OffsetSuffix}";

                            using var cmd = conn.CreateCommand();
                            cmd.CommandText = """
                                INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused)
                                VALUES ($d, $p, $p, $s, $e, 10000, 0)
                                ON CONFLICT(date, process_name, start_time, end_time) WHERE end_time IS NOT NULL DO NOTHING;
                                SELECT last_insert_rowid();
                                """;
                            cmd.Parameters.AddWithValue("$d", dateStr);
                            cmd.Parameters.AddWithValue("$p", r.Process);
                            cmd.Parameters.AddWithValue("$s", startText);
                            cmd.Parameters.AddWithValue("$e", endText);
                            int inserted = cmd.ExecuteNonQuery();
                            if (inserted > 0)
                            {
                                using var idCmd = conn.CreateCommand();
                                idCmd.CommandText = "SELECT last_insert_rowid();";
                                int id = (int)(long)idCmd.ExecuteScalar()!;
                                string wallNorm = $"{dateStr} {r.Hour:D2}:{r.Minute:D2}:{r.Second:D2}";
                                double fracVal = fracText.Length > 0
                                    ? double.Parse("0" + fracText, CultureInfo.InvariantCulture)
                                    : 0.0;
                                expectedKeys.Add((dateStr, wallNorm, fracVal, startText, r.Process, id));
                            }
                        }
                    }

                    using var db = OpenDatabaseAt(dbPath);
                    var loaded = db.GetRawRecordsForDateRange(baseDay, baseDay.AddDays(1));
                    var expectedOrder = expectedKeys
                        .OrderBy(k => k.Date, StringComparer.Ordinal)
                        .ThenBy(k => k.WallSec, StringComparer.Ordinal)
                        .ThenBy(k => k.Frac)
                        .ThenBy(k => k.RawStart, StringComparer.Ordinal)
                        .ThenBy(k => k.Process, StringComparer.Ordinal)
                        .ThenBy(k => k.Id)
                        .Select(k => k.Id)
                        .ToArray();

                    CollectionAssert.AreEqual(expectedOrder, loaded.Select(r => r.Id).ToArray(),
                        "Mixed separator/precision/offset timestamps must sort by exact recorded start time.");
                }
                finally
                {
                    CleanupTrialDb(dbPath);
                }
            },
            trials: 80);
    }

    private sealed record IntervalCase((int StartSec, int EndSec)[] Intervals, ulong ShuffleSeed);

    [TestMethod]
    public void UsageIntervalsMerge_IsSortedDisjointIdempotentPermutationInvariantAndExact()
    {
        var day = new DateTime(2026, 5, 20);

        PropertyCheck.ForAll(
            generate: rng =>
            {
                int count = rng.NextInt(0, 18);
                var items = new (int StartSec, int EndSec)[count];
                for (int i = 0; i < count; i++)
                {
                    int s = rng.EdgeOrRange(0, 3599, [0, 1, 600, 1800, 3598, 3599], 0.35);
                    int e = rng.EdgeOrRange(s, 3600, [s, Math.Min(3600, s + 1), Math.Min(3600, s + 60), 3600], 0.35);
                    items[i] = (s, e);
                }
                return new IntervalCase(items, rng.NextUInt64());
            },
            shrink: c => PropertyShrink.Array(c.Intervals, minLength: 0).Select(x => c with { Intervals = x }),
            property: testCase =>
            {
                var input = testCase.Intervals.Select(x => (day.AddSeconds(x.StartSec), day.AddSeconds(x.EndSec))).ToList();
                var merged = UsageIntervals.Merge(input);

                // Sorted, strictly disjoint, non-adjacent.
                for (int i = 0; i < merged.Count; i++)
                {
                    Assert.IsTrue(merged[i].End >= merged[i].Start);
                    if (i > 0)
                        Assert.IsTrue(merged[i].Start > merged[i - 1].End, "Merged intervals must be strictly disjoint and non-adjacent.");
                }

                // Idempotence.
                CollectionAssert.AreEqual(merged, UsageIntervals.Merge(merged));

                // Permutation invariance under a deterministic random shuffle.
                var shuffled = input.ToList();
                new PropertyRandom(testCase.ShuffleSeed).Shuffle(shuffled);
                CollectionAssert.AreEqual(merged, UsageIntervals.Merge(shuffled));

                // Exact point coverage at every boundary and midpoint.
                var probes = new HashSet<DateTime>();
                foreach (var (s, e) in input)
                {
                    probes.Add(s);
                    probes.Add(e);
                    if (e > s) probes.Add(s + TimeSpan.FromTicks((e - s).Ticks / 2));
                }
                foreach (var p in probes)
                {
                    bool inInput = input.Any(iv => p >= iv.Item1 && p <= iv.Item2);
                    bool inMerged = merged.Any(iv => p >= iv.Start && p <= iv.End);
                    Assert.AreEqual(inInput, inMerged, $"Point coverage mismatch at {p:HH:mm:ss.fff}.");
                }

                // Duration bounds.
                long inputSum = input.Sum(iv => (iv.Item2 - iv.Item1).Ticks);
                long mergedSum = merged.Sum(iv => (iv.End - iv.Start).Ticks);
                Assert.IsLessThanOrEqualTo(inputSum, mergedSum);
                if (input.Count > 0)
                    Assert.IsGreaterThanOrEqualTo(input.Max(iv => (iv.Item2 - iv.Item1).Ticks), mergedSum);
            },
            trials: 250);
    }

    private sealed record DstDayScenario(TimeZoneInfo Zone, DateTime LocalDay, (int OffsetMinutes, int DurationMinutes)[] Visits)
    {
        public override string ToString() =>
            $"Zone={Zone.Id}, Day={LocalDay:yyyy-MM-dd}, Visits=[{string.Join(", ", Visits.Select(v => $"{v.OffsetMinutes}m+{v.DurationMinutes}m"))}]";
    }

    [TestMethod]
    public void UsageIntervalsHourlyHours_ConservesElapsedTimeAcrossDstAndPreservesGaps()
    {
        var dayConfigs = new (TimeZoneInfo Zone, DateTime Day)[]
        {
            (Eastern, new DateTime(2026, 3, 8)),   // 23-hour spring-forward day
            (Eastern, new DateTime(2026, 11, 1)),  // 25-hour fall-back day
            (Eastern, new DateTime(2026, 6, 15)),  // 24-hour normal day
            (Berlin, new DateTime(2026, 3, 29)),   // EU spring-forward
            (Berlin, new DateTime(2026, 10, 25)),  // EU fall-back
            (Kolkata, new DateTime(2026, 5, 20)),  // +05:30 offset
            (Chatham, new DateTime(2026, 4, 5)),   // +13:45 -> +12:45 fall-back
        };

        PropertyCheck.ForAll(
            generate: rng =>
            {
                var (zone, localDay) = rng.Pick(dayConfigs);
                var dayStart = new DateTimeOffset(localDay, zone.GetUtcOffset(localDay));
                var nextDayStart = new DateTimeOffset(localDay.AddDays(1), zone.GetUtcOffset(localDay.AddDays(1)));
                int dayMinutes = (int)(nextDayStart - dayStart).TotalMinutes;

                int count = rng.NextInt(1, 8);
                var visits = new List<(int OffsetMin, int DurMin)>(count);
                int cursor = rng.EdgeOrRange(0, 120, [0, 30, 60, 110], 0.5);
                for (int i = 0; i < count && cursor < dayMinutes - 1; i++)
                {
                    int maxDur = Math.Min(180, dayMinutes - cursor);
                    int dur = rng.EdgeOrRange(1, maxDur, [1, 10, 20, 60, Math.Min(90, maxDur)], 0.5);
                    visits.Add((cursor, dur));
                    // Always leave a real gap (at least 1 minute) so visits are non-overlapping and gap preservation is checked!
                    int gap = rng.EdgeOrRange(1, 180, [1, 15, 60, 120], 0.4);
                    cursor += dur + gap;
                }
                return new DstDayScenario(zone, localDay, [.. visits]);
            },
            shrink: s => PropertyShrink.Array(s.Visits, minLength: 1).Select(v => s with { Visits = v }),
            property: scenario =>
            {
                var dayStart = new DateTimeOffset(scenario.LocalDay, scenario.Zone.GetUtcOffset(scenario.LocalDay));
                var records = new List<AppUsageRecord>(scenario.Visits.Length);
                double expectedTotalHours = 0;

                foreach (var (offsetMin, durMin) in scenario.Visits)
                {
                    var start = TimeZoneInfo.ConvertTime(dayStart.AddMinutes(offsetMin), scenario.Zone);
                    var end = TimeZoneInfo.ConvertTime(start.AddMinutes(durMin), scenario.Zone);
                    expectedTotalHours += durMin / 60.0;
                    records.Add(new AppUsageRecord
                    {
                        Id = records.Count + 1,
                        ProcessName = "fixture-editor",
                        Date = scenario.LocalDay,
                        StartTime = start.DateTime,
                        EndTime = end.DateTime,
                        CapturedInterval = (start, end),
                        _accumulatedDuration = TimeSpan.FromMinutes(durMin),
                    });
                }

                var bins = UsageIntervals.HourlyHours(records, scenario.Zone, scenario.LocalDay.AddDays(1));

                foreach (var (key, value) in bins)
                {
                    Assert.IsGreaterThan(0.0, value, $"Bin {key} must be strictly positive.");
                    Assert.IsLessThanOrEqualTo(1.0 + 1e-12, value, $"Bin {key} must never exceed 1 hour.");
                }

                double plottedTotalHours = bins.Values.Sum();
                Assert.AreEqual(expectedTotalHours, plottedTotalHours, 1e-9,
                    "Hourly chart bins for non-overlapping visits must conserve exact UTC elapsed hours without filling gaps or dropping DST time.");
            },
            trials: 250);
    }

    private sealed record CrossZoneDstScenario(
        TimeZoneInfo RecordZone,
        TimeZoneInfo ViewZone,
        DateTime LocalDay,
        (int OffsetMinutes, int DurationMinutes)[] Visits)
    {
        public override string ToString() =>
            $"Record={RecordZone.Id}, View={ViewZone.Id}, Day={LocalDay:yyyy-MM-dd}, Visits=[{string.Join(", ", Visits.Select(v => $"{v.OffsetMinutes}m+{v.DurationMinutes}m"))}]";
    }

    [TestMethod]
    public void UsageIntervalsHourlyHours_MidnightDstAndCrossTimeZoneViewing_ConservesElapsedTime()
    {
        var recordDays = new (TimeZoneInfo Zone, DateTime Day)[]
        {
            (Havana, new DateTime(2026, 3, 7)),     // midnight spring-forward boundary on Mar 8 00:00 -> 01:00
            (Havana, new DateTime(2026, 3, 8)),     // 23-hour day starting at 01:00
            (Havana, new DateTime(2026, 11, 1)),    // 25-hour day with repeated 00:00 hour
            (Santiago, new DateTime(2026, 9, 5)),   // midnight spring-forward boundary on Sep 6 00:00 -> 01:00
            (Eastern, new DateTime(2026, 12, 10)),  // standard day viewed across time zones
            (Kolkata, new DateTime(2026, 5, 20)),   // half-hour offset viewed across time zones
        };
        var viewZones = new[] { TimeZoneInfo.Utc, Eastern, Havana, Santiago, Kolkata, Tokyo };

        PropertyCheck.ForAll(
            generate: rng =>
            {
                var (recordZone, localDay) = rng.Pick(recordDays);
                var viewZone = rng.NextBool(0.4) ? recordZone : rng.Pick(viewZones);
                var dayStart = FirstInstantOfDay(localDay, recordZone);
                var nextDayStart = FirstInstantOfDay(localDay.AddDays(1), recordZone);
                int dayMinutes = (int)(nextDayStart - dayStart).TotalMinutes;
                int maxEndMinute = recordZone.Equals(viewZone) ? dayMinutes : Math.Min(dayMinutes, 24 * 60);

                var visits = new List<(int OffsetMin, int DurMin)>();
                int count = rng.NextInt(1, 6);
                int cursor = rng.EdgeOrRange(0, Math.Max(0, maxEndMinute - 15), [0, 30, maxEndMinute - 120, maxEndMinute - 15], 0.5);
                for (int i = 0; i < count && cursor < maxEndMinute - 1; i++)
                {
                    int remaining = maxEndMinute - cursor;
                    int maxDur = Math.Min(180, remaining);
                    bool touchDayEnd = i == count - 1 && remaining <= 120 && rng.NextBool(0.5);
                    int dur = touchDayEnd
                        ? remaining
                        : rng.EdgeOrRange(1, maxDur, [1, Math.Min(10, maxDur), Math.Min(30, maxDur), Math.Min(60, maxDur), maxDur], 0.5);
                    visits.Add((cursor, dur));
                    int gap = rng.EdgeOrRange(1, 180, [1, 15, 60], 0.4);
                    cursor += dur + gap;
                }
                if (visits.Count == 0)
                    visits.Add((Math.Max(0, maxEndMinute - 10), Math.Min(10, maxEndMinute)));
                return new CrossZoneDstScenario(recordZone, viewZone, localDay, [.. visits]);
            },
            shrink: s => PropertyShrink.Array(s.Visits, minLength: 1).Select(v => s with { Visits = v }),
            property: scenario =>
            {
                var dayStart = FirstInstantOfDay(scenario.LocalDay, scenario.RecordZone);
                var records = new List<AppUsageRecord>(scenario.Visits.Length);
                double expectedTotalHours = 0;

                foreach (var (offsetMin, durMin) in scenario.Visits)
                {
                    var start = TimeZoneInfo.ConvertTime(dayStart.AddMinutes(offsetMin), scenario.RecordZone);
                    var end = TimeZoneInfo.ConvertTime(start.AddMinutes(durMin), scenario.RecordZone);
                    expectedTotalHours += durMin / 60.0;
                    records.Add(new AppUsageRecord
                    {
                        Id = records.Count + 1,
                        ProcessName = "fixture-editor",
                        Date = scenario.LocalDay,
                        StartTime = start.DateTime,
                        EndTime = end.DateTime,
                        CapturedInterval = (start, end),
                        _accumulatedDuration = TimeSpan.FromMinutes(durMin),
                    });
                }

                var bins = UsageIntervals.HourlyHours(records, scenario.ViewZone, scenario.LocalDay.AddDays(2));
                foreach (var (key, value) in bins)
                {
                    Assert.IsGreaterThan(0.0, value, $"Bin {key} must be strictly positive.");
                    Assert.IsLessThanOrEqualTo(1.0 + 1e-12, value, $"Bin {key} must never exceed 1 hour.");
                }

                Assert.AreEqual(expectedTotalHours, bins.Values.Sum(), 1e-9,
                    "Hourly chart bins must conserve elapsed hours across midnight-DST boundaries and cross-timezone views.");

                var chartHours = ChartHelper.CalculateHourlyHours(records, scenario.ViewZone, scenario.LocalDay.AddDays(2), out var hasSlot);
                for (int idx = 0; idx < 48; idx++)
                {
                    var key = (idx >> 1, (idx & 1) == 1);
                    bool expectedPresent = bins.TryGetValue(key, out double expectedBin);
                    Assert.AreEqual(expectedPresent, hasSlot[idx], $"ChartHelper presence mismatch at slot {key}.");
                    Assert.AreEqual(expectedPresent ? expectedBin : 0.0, chartHours[idx], 1e-12, $"ChartHelper hours mismatch at slot {key}.");
                }
            },
            trials: 250);

        static DateTimeOffset FirstInstantOfDay(DateTime localDay, TimeZoneInfo zone)
        {
            var probe = new DateTimeOffset(localDay, TimeSpan.Zero).AddHours(-16);
            long lo = probe.UtcTicks;
            long hi = probe.AddHours(32).UtcTicks;
            while (hi - lo > 1)
            {
                long mid = lo + (hi - lo) / 2;
                if (TimeZoneInfo.ConvertTime(new DateTimeOffset(mid, TimeSpan.Zero), zone).Date < localDay.Date)
                    lo = mid;
                else
                    hi = mid;
            }
            return TimeZoneInfo.ConvertTime(new DateTimeOffset(hi, TimeSpan.Zero), zone);
        }
    }

    private sealed record DailyChartVisit(int DayOffset, int OffsetMinutes, int DurationMinutes, bool Captured);

    private sealed record DailyChartScenario(
        TimeZoneInfo SourceZone,
        TimeZoneInfo ViewerZone,
        DateTime RangeStart,
        int Days,
        DailyChartVisit[] Visits,
        ulong ShuffleSeed)
    {
        public override string ToString() =>
            $"Source={SourceZone.Id}, Viewer={ViewerZone.Id}, Start={RangeStart:yyyy-MM-dd}+{Days}d, Visits={Visits.Length}";
    }

    [TestMethod]
    public void ChartHelperDailyHours_ConservesUtcMergedHoursAcrossDstViewerZonesAndShuffles()
    {
        var rangeConfigs = new (TimeZoneInfo Zone, DateTime RangeStart, int Days)[]
        {
            (Eastern, new DateTime(2026, 3, 7), 3),   // includes US spring-forward
            (Eastern, new DateTime(2026, 10, 31), 3), // includes US fall-back
            (Eastern, new DateTime(2026, 6, 14), 3),  // normal summer days
            (Berlin, new DateTime(2026, 3, 28), 3),   // includes EU spring-forward
            (Berlin, new DateTime(2026, 10, 24), 3),  // includes EU fall-back
            (Kolkata, new DateTime(2026, 5, 19), 3),  // +05:30 fixed offset
            (Chatham, new DateTime(2026, 4, 4), 3),   // +13:45 -> +12:45 fall-back
        };
        var viewerZones = new[] { TimeZoneInfo.Utc, Eastern, Berlin, Kolkata, Chatham };

        PropertyCheck.ForAll(
            generate: rng =>
            {
                var (sourceZone, rangeStart, days) = rng.Pick(rangeConfigs);
                var viewerZone = rng.Pick(viewerZones);
                int count = rng.NextInt(1, 18);
                var visits = new DailyChartVisit[count];
                for (int i = 0; i < count; i++)
                {
                    int dayOffset = rng.NextInt(0, days - 1);
                    var localDay = rangeStart.AddDays(dayOffset);
                    var dayStart = new DateTimeOffset(localDay, sourceZone.GetUtcOffset(localDay));
                    var nextDayStart = new DateTimeOffset(localDay.AddDays(1), sourceZone.GetUtcOffset(localDay.AddDays(1)));
                    int dayMinutes = (int)(nextDayStart - dayStart).TotalMinutes;

                    // Concentrate samples around DST transition hours (0..240m) as well as across the full day.
                    int offsetMin = rng.EdgeOrRange(0, dayMinutes - 2, [0, 50, 60, 70, 90, 110, 120, 130, 170, 180, dayMinutes - 30], 0.5);
                    int maxDur = Math.Min(180, dayMinutes - offsetMin);
                    int durMin = rng.EdgeOrRange(1, maxDur, [1, 10, 20, 45, 60, Math.Min(120, maxDur)], 0.5);
                    bool captured = rng.NextBool(0.85);
                    visits[i] = new DailyChartVisit(dayOffset, offsetMin, durMin, captured);
                }
                return new DailyChartScenario(sourceZone, viewerZone, rangeStart, days, visits, rng.NextUInt64());
            },
            shrink: s => PropertyShrink.Array(s.Visits, minLength: 1).Select(v => s with { Visits = v }),
            property: scenario =>
            {
                var records = new List<AppUsageRecord>(scenario.Visits.Length);
                var expectedCaptured = Enumerable.Range(0, scenario.Days).Select(_ => new List<(long Start, long End)>()).ToArray();
                var expectedWall = Enumerable.Range(0, scenario.Days).Select(_ => new List<(long Start, long End)>()).ToArray();

                foreach (var v in scenario.Visits)
                {
                    var localDay = scenario.RangeStart.AddDays(v.DayOffset);
                    var dayStart = new DateTimeOffset(localDay, scenario.SourceZone.GetUtcOffset(localDay));
                    var start = TimeZoneInfo.ConvertTime(dayStart.AddMinutes(v.OffsetMinutes), scenario.SourceZone);
                    var end = TimeZoneInfo.ConvertTime(start.AddMinutes(v.DurationMinutes), scenario.SourceZone);
                    var dur = TimeSpan.FromMinutes(v.DurationMinutes);

                    if (v.Captured)
                    {
                        var viewedStart = TimeZoneInfo.ConvertTime(start, scenario.ViewerZone);
                        var viewedEnd = TimeZoneInfo.ConvertTime(end, scenario.ViewerZone);
                        records.Add(new AppUsageRecord
                        {
                            Id = records.Count + 1,
                            ProcessName = "fixture-editor",
                            Date = localDay,
                            StartTime = viewedStart.DateTime,
                            EndTime = viewedEnd.DateTime,
                            CapturedInterval = (start, end),
                            _accumulatedDuration = dur
                        });
                        expectedCaptured[v.DayOffset].Add((start.UtcTicks, end.UtcTicks));
                    }
                    else
                    {
                        records.Add(new AppUsageRecord
                        {
                            Id = records.Count + 1,
                            ProcessName = "fixture-editor",
                            Date = localDay,
                            StartTime = start.DateTime,
                            EndTime = end.DateTime,
                            CapturedInterval = null,
                            _accumulatedDuration = dur
                        });
                        expectedWall[v.DayOffset].Add((start.DateTime.Ticks, start.DateTime.Ticks + dur.Ticks));
                    }
                }

                var expected = new double[scenario.Days];
                for (int d = 0; d < scenario.Days; d++)
                {
                    long ticks = ReferenceMergeTicks(expectedCaptured[d]) + ReferenceMergeTicks(expectedWall[d]);
                    expected[d] = Math.Min(24.0, ticks / (double)TimeSpan.TicksPerHour);
                }

                var now = scenario.RangeStart.AddDays(scenario.Days + 1);
                var fromList = ChartHelper.CalculateDailyHours(records, scenario.RangeStart, scenario.Days, now);
                var fromArray = ChartHelper.CalculateDailyHours(records.ToArray(), scenario.RangeStart, scenario.Days, now);
                var fromEnumerable = ChartHelper.CalculateDailyHours(records.Select(r => r), scenario.RangeStart, scenario.Days, now);

                var shuffled = records.ToList();
                new PropertyRandom(scenario.ShuffleSeed).Shuffle(shuffled);
                var fromShuffled = ChartHelper.CalculateDailyHours(shuffled, scenario.RangeStart, scenario.Days, now);

                for (int d = 0; d < scenario.Days; d++)
                {
                    Assert.AreEqual(expected[d], fromList[d], 1e-12, $"Day {d} mismatch on List path.");
                    Assert.AreEqual(fromList[d], fromArray[d], 0.0, $"Day {d} mismatch on Array path.");
                    Assert.AreEqual(fromList[d], fromEnumerable[d], 0.0, $"Day {d} mismatch on IEnumerable path.");
                    Assert.AreEqual(fromList[d], fromShuffled[d], 1e-12, $"Day {d} permutation-invariance mismatch.");
                }
            },
            trials: 250);

        static long ReferenceMergeTicks(List<(long Start, long End)> intervals)
        {
            if (intervals.Count == 0) return 0;
            intervals.Sort((a, b) => a.Start.CompareTo(b.Start));
            long curS = intervals[0].Start;
            long curE = intervals[0].End;
            long total = 0;
            for (int i = 1; i < intervals.Count; i++)
            {
                if (intervals[i].Start <= curE)
                {
                    if (intervals[i].End > curE) curE = intervals[i].End;
                }
                else
                {
                    total += curE - curS;
                    curS = intervals[i].Start;
                    curE = intervals[i].End;
                }
            }
            return total + (curE - curS);
        }
    }

    private string CreateTrialDbPath() => Path.Combine(Path.GetDirectoryName(DatabasePath)!, $"prop-{Guid.NewGuid():N}.db");

    private static DatabaseService OpenDatabaseAt(string path)
    {
        var db = new DatabaseService(path);
        Assert.IsTrue(db.IsDatabaseInitialized(), $"Expected valid ledger at {path}.");
        return db;
    }

    private static void CleanupTrialDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var f = dbPath + suffix;
            if (File.Exists(f)) File.Delete(f);
        }
    }

    private static UsageSlice MakeSlice(string process, DateTimeOffset start, int durationMs)
    {
        var dur = TimeSpan.FromMilliseconds(durationMs);
        Assert.IsTrue(UsageSlice.TryCreate(process, process, "Doc", start, start + dur, dur, out var slice));
        Assert.IsNotNull(slice);
        return slice;
    }
}
