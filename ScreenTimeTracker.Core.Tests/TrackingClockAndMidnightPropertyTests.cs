using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class TrackingClockAndMidnightPropertyTests
{
    private static readonly TimeZoneInfo[] TestZones =
    [
        TimeZoneInfo.Utc,
        TimeZoneInfo.FindSystemTimeZoneById("America/New_York"),
        TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"),
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"),
        TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo"),
        TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"),
        TimeZoneInfo.FindSystemTimeZoneById("Pacific/Chatham"),
    ];

    private static readonly DateTime[] AnchorDates =
    [
        new(2024, 2, 28, 22, 0, 0), // Leap year crossing Feb 28 -> Feb 29 -> Mar 1
        new(2024, 2, 29, 23, 30, 0),
        new(2025, 12, 31, 22, 30, 0), // Year boundary
        new(2026, 3, 7, 23, 0, 0), // US spring-forward weekend
        new(2026, 3, 8, 1, 30, 0), // Just before US spring-forward 02:00 -> 03:00
        new(2026, 10, 31, 23, 0, 0), // US fall-back weekend
        new(2026, 11, 1, 0, 30, 0), // Just before US fall-back 02:00 -> 01:00
        new(2026, 6, 15, 12, 0, 0), // Ordinary midday
    ];

    private sealed record ClockStep(int AppIndex, int AdvanceMs, int WallJumpMs, bool SwitchWindow);

    private sealed record ClockSequence(DateTimeOffset BaseWall, TimeZoneInfo Zone, ClockStep[] Steps)
    {
        public override string ToString() =>
            $"Zone={Zone.Id}, Base={BaseWall:o}, Steps=[{string.Join("; ", Steps.Select(s => $"app{s.AppIndex} +{s.AdvanceMs}ms jump={s.WallJumpMs}ms sw={s.SwitchWindow}"))}]";
    }

    [TestMethod]
    public void WindowSwitches_ArbitraryWallClockJumps_ConserveMonotonicTimeAndSnapSmallSkew()
    {
        var apps = new[] { "fixture-editor", "fixture-browser", "fixture-terminal", "fixture-notes" };

        PropertyCheck.ForAll(
            generate: rng =>
            {
                var zone = rng.Pick(TestZones);
                var localBase = rng.Pick(AnchorDates).AddMinutes(rng.NextInt(0, 120));
                var baseWall = ToZoneOffset(localBase, zone);
                int count = rng.NextInt(1, 14);
                var steps = new ClockStep[count];
                for (int i = 0; i < count; i++)
                {
                    int advanceMs = rng.EdgeOrRange(1, 900_000, [1, 10, 500, 1000, 5000, 60_000, 300_000], 0.35);
                    int wallJumpMs = rng.EdgeOrRange(-7_200_000, 7_200_000,
                        [0, -1, -500, -1000, -1001, -120_000, 1, 500, 1000, 120_000, -3_600_000, 3_600_000], 0.5);
                    steps[i] = new ClockStep(rng.NextInt(0, apps.Length - 1), advanceMs, wallJumpMs, rng.NextBool(0.65));
                }
                return new ClockSequence(baseWall, zone, steps);
            },
            shrink: seq => ShrinkClockSequence(seq),
            property: seq =>
            {
                var wall = seq.BaseWall;
                var monotonic = TimeSpan.Zero;
                var finalized = new List<UsageSlice>();
                var switchBoundaryChecks = new List<(DateTimeOffset PrevEnd, DateTimeOffset RawWall, int SliceIndexAfter)>();

                using var tracker = new WindowTrackingService
                {
                    ClockForTest = () => new(wall, monotonic, seq.Zone)
                };
                tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
                tracker.StartTracking();

                int currentApp = seq.Steps[0].AppIndex;
                tracker.ProcessWindowChangeForTest((IntPtr)(currentApp + 1), 0, apps[currentApp], $"Doc {currentApp}");
                var segmentStartMonotonic = monotonic;

                foreach (var step in seq.Steps)
                {
                    var advance = TimeSpan.FromMilliseconds(step.AdvanceMs);
                    monotonic += advance;
                    wall = TimeZoneInfo.ConvertTime(wall + advance + TimeSpan.FromMilliseconds(step.WallJumpMs), seq.Zone);

                    if (step.SwitchWindow && step.AppIndex != currentApp)
                    {
                        int beforeCount = finalized.Count;
                        var rawWallAtSwitch = wall;
                        currentApp = step.AppIndex;
                        tracker.ProcessWindowChangeForTest((IntPtr)(currentApp + 1), 0, apps[currentApp], $"Doc {currentApp}");
                        segmentStartMonotonic = monotonic;

                        if (finalized.Count > beforeCount)
                        {
                            switchBoundaryChecks.Add((finalized[^1].EndTime, rawWallAtSwitch, finalized.Count));
                        }
                    }
                    else
                    {
                        tracker.UpdateFocusedRecordForTest();
                        var live = tracker.CurrentRecord;
                        Assert.IsNotNull(live);
                        Assert.IsGreaterThanOrEqualTo(TimeSpan.Zero, live.Duration);
                        Assert.IsLessThanOrEqualTo(monotonic - segmentStartMonotonic, live.Duration,
                            "Live duration must never exceed monotonic elapsed time even after forward wall-clock jump.");
                    }
                }

                tracker.StopTracking();
                int countAfterStop = finalized.Count;
                tracker.StopTracking();
                Assert.HasCount(countAfterStop, finalized, "Repeated StopTracking must not duplicate slices.");

                long totalSavedTicks = 0;
                foreach (var slice in finalized)
                {
                    Assert.IsTrue(slice.EndTime > slice.StartTime, $"Invalid slice bounds: {slice.StartTime:o} -> {slice.EndTime:o}");
                    Assert.IsTrue(slice.Duration > TimeSpan.Zero, "Finalized slice must have positive duration.");
                    Assert.IsTrue(slice.Duration <= UsageSlice.MaximumDuration, "Finalized slice exceeded 24h bound.");
                    Assert.AreEqual(slice.StartTime.Date, slice.Date, "Slice Date must equal local StartTime.Date.");
                    Assert.AreEqual(slice.EndTime - slice.StartTime, slice.Duration,
                        "Slice duration must equal exact UTC elapsed time between StartTime and EndTime.");
                    totalSavedTicks += slice.Duration.Ticks;
                }

                Assert.AreEqual(monotonic.Ticks, totalSavedTicks,
                    "Total finalized duration must conserve exact monotonic elapsed time across wall-clock jumps.");

                foreach (var (prevEnd, rawWall, nextSliceIndex) in switchBoundaryChecks)
                {
                    if (nextSliceIndex < finalized.Count)
                    {
                        var skew = prevEnd - rawWall;
                        if (skew > TimeSpan.Zero && skew <= TimeSpan.FromSeconds(1))
                        {
                            Assert.AreEqual(prevEnd, finalized[nextSliceIndex].StartTime,
                                "Backward wall-clock skew within 1 second in the same zone must snap to previous visit end.");
                        }
                    }
                }
            },
            trials: 200);
    }

    private sealed record MultiDayVisit(
        DateTimeOffset StartWall,
        TimeZoneInfo Zone,
        int[] TickAdvanceSeconds,
        bool IdleVisit)
    {
        public override string ToString() =>
            $"Zone={Zone.Id}, Start={StartWall:o}, Idle={IdleVisit}, Ticks=[{string.Join(",", TickAdvanceSeconds)}]";
    }

    [TestMethod]
    public void LongVisits_AcrossMidnightsLeapDaysAndDst_SplitAtLocalMidnightAndConserveElapsedTime()
    {
        PropertyCheck.ForAll(
            generate: rng =>
            {
                var zone = rng.Pick(TestZones);
                var localBase = rng.Pick(AnchorDates).AddMinutes(rng.NextInt(-30, 180));
                var startWall = ToZoneOffset(localBase, zone);
                int tickCount = rng.NextInt(1, 10);
                var ticks = new int[tickCount];
                for (int i = 0; i < tickCount; i++)
                {
                    // Each tick <= 23h so it never trips MaximumUnobservedInterval (24h).
                    ticks[i] = rng.EdgeOrRange(1, 82_800, [1, 59, 60, 600, 1200, 3600, 7200, 28_800, 64_800, 82_800], 0.4);
                }
                return new MultiDayVisit(startWall, zone, ticks, rng.NextBool(0.25));
            },
            shrink: v => ShrinkMultiDayVisit(v),
            property: visit =>
            {
                var monotonic = TimeSpan.Zero;
                var wall = visit.StartWall;
                var finalized = new List<UsageSlice>();

                using var tracker = new WindowTrackingService
                {
                    ClockForTest = () => new(wall, monotonic, visit.Zone)
                };
                tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
                tracker.StartTracking();

                if (visit.IdleVisit)
                    tracker.ApplyIdleStateForTest(true);
                else
                    tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Fixture doc");

                for (int i = 0; i < visit.TickAdvanceSeconds.Length; i++)
                {
                    var delta = TimeSpan.FromSeconds(visit.TickAdvanceSeconds[i]);
                    monotonic += delta;
                    wall = TimeZoneInfo.ConvertTime(visit.StartWall + monotonic, visit.Zone);
                    if (i < visit.TickAdvanceSeconds.Length - 1)
                    {
                        if (visit.IdleVisit)
                            tracker.ApplyIdleStateForTest(true);
                        else
                            tracker.UpdateFocusedRecordForTest();
                    }
                }

                tracker.StopTracking();

                Assert.IsNotEmpty(finalized, "Positive multi-day visit must produce at least one finalized slice.");
                Assert.AreEqual(visit.StartWall, finalized[0].StartTime);
                Assert.AreEqual(visit.StartWall + monotonic, finalized[^1].EndTime);

                long totalTicks = 0;
                long expectedTotalTicks = 0;
                for (int i = 0; i < finalized.Count; i++)
                {
                    var slice = finalized[i];
                    var elapsedSpan = slice.EndTime - slice.StartTime;
                    var expectedDuration = elapsedSpan > UsageSlice.MaximumDuration ? UsageSlice.MaximumDuration : elapsedSpan;
                    Assert.AreEqual(visit.IdleVisit ? AppUsageRecord.IdleProcessName : "fixture-editor", slice.ProcessName);
                    Assert.AreEqual(slice.StartTime.Date, slice.Date);
                    Assert.AreEqual(expectedDuration, slice.Duration);
                    Assert.IsTrue(slice.Duration > TimeSpan.Zero && slice.Duration <= UsageSlice.MaximumDuration);
                    expectedTotalTicks += expectedDuration.Ticks;

                    bool withinSingleLocalDay = slice.EndTime.Date == slice.StartTime.Date ||
                        (slice.EndTime.TimeOfDay == TimeSpan.Zero && slice.EndTime.Date == slice.StartTime.Date.AddDays(1));
                    Assert.IsTrue(withinSingleLocalDay,
                        $"Slice {slice.StartTime:o} -> {slice.EndTime:o} crossed a local midnight without splitting.");

                    if (i > 0)
                    {
                        Assert.AreEqual(finalized[i - 1].EndTime, slice.StartTime,
                            "Midnight split slices must chain contiguously in UTC.");
                        Assert.AreEqual(TimeSpan.Zero, slice.StartTime.TimeOfDay,
                            "Post-split slice must begin at local 00:00:00.");
                        Assert.AreEqual(finalized[i - 1].Date.AddDays(1), slice.Date,
                            "Adjacent split slices must advance by exactly one local calendar day.");
                    }

                    totalTicks += slice.Duration.Ticks;
                }

                Assert.AreEqual(expectedTotalTicks, totalTicks,
                    "Total duration across midnight/DST splits must conserve elapsed UTC time up to the 24h per-slice cap.");
                if (finalized.All(s => s.EndTime - s.StartTime <= UsageSlice.MaximumDuration))
                {
                    Assert.AreEqual(monotonic.Ticks, totalTicks,
                        "When every local day slice spans <= 24h, total finalized duration must equal exact monotonic elapsed time.");
                }
            },
            trials: 200);
    }

    private sealed record ZoneSwitchScenario(
        DateTimeOffset StartWall,
        TimeZoneInfo FirstZone,
        TimeZoneInfo SecondZone,
        int FirstDurationSeconds,
        int SecondDurationSeconds,
        bool LiveTickOnSwitch)
    {
        public override string ToString() =>
            $"Start={StartWall:o}, {FirstZone.Id} ({FirstDurationSeconds}s) -> {SecondZone.Id} ({SecondDurationSeconds}s), LiveTick={LiveTickOnSwitch}";
    }

    [TestMethod]
    public void TimeZoneChange_ClosesPreviousVisitInOriginalZoneAndConservesElapsedTime()
    {
        PropertyCheck.ForAll(
            generate: rng =>
            {
                var firstZone = rng.Pick(TestZones);
                var secondZone = rng.Pick(TestZones);
                while (secondZone.Equals(firstZone))
                    secondZone = rng.Pick(TestZones);

                var localBase = rng.Pick(AnchorDates).AddMinutes(rng.NextInt(0, 120));
                var startWall = ToZoneOffset(localBase, firstZone);
                int firstSec = rng.EdgeOrRange(1, 21_600, [1, 30, 600, 3600, 7200], 0.3);
                int secondSec = rng.EdgeOrRange(1, 21_600, [1, 30, 600, 3600, 7200], 0.3);
                return new ZoneSwitchScenario(startWall, firstZone, secondZone, firstSec, secondSec, rng.NextBool());
            },
            shrink: s =>
            {
                var list = new List<ZoneSwitchScenario>();
                foreach (var f in PropertyShrink.Int(s.FirstDurationSeconds, 1))
                    if (f >= 1) list.Add(s with { FirstDurationSeconds = f });
                foreach (var sec in PropertyShrink.Int(s.SecondDurationSeconds, 1))
                    if (sec >= 1) list.Add(s with { SecondDurationSeconds = sec });
                return list;
            },
            property: scenario =>
            {
                var zone = scenario.FirstZone;
                var monotonic = TimeSpan.Zero;
                var wall = scenario.StartWall;
                var finalized = new List<UsageSlice>();

                using var tracker = new WindowTrackingService
                {
                    ClockForTest = () => new(wall, monotonic, zone)
                };
                tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
                tracker.StartTracking();
                tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Doc");

                var firstSpan = TimeSpan.FromSeconds(scenario.FirstDurationSeconds);
                monotonic += firstSpan;
                zone = scenario.SecondZone;
                wall = TimeZoneInfo.ConvertTime(scenario.StartWall + monotonic, zone);

                if (scenario.LiveTickOnSwitch)
                {
                    tracker.UpdateFocusedRecordForTest();
                    var firstBatchCount = finalized.Count;
                    Assert.IsGreaterThan(0, firstBatchCount, "Zone switch on live tick must finalize the segment in the original zone.");
                    Assert.AreEqual(firstSpan, TimeSpan.FromTicks(finalized.Sum(s => s.Duration.Ticks)),
                        "Pre-switch slices must sum to exact elapsed time before the zone change.");
                    Assert.AreEqual(scenario.FirstZone.GetUtcOffset(scenario.StartWall), finalized[0].StartTime.Offset);

                    var secondSpan = TimeSpan.FromSeconds(scenario.SecondDurationSeconds);
                    monotonic += secondSpan;
                    wall = TimeZoneInfo.ConvertTime(scenario.StartWall + monotonic, zone);
                    tracker.StopTracking();

                    var postSwitch = finalized.Skip(firstBatchCount).ToList();
                    Assert.IsNotEmpty(postSwitch);
                    Assert.AreEqual(scenario.SecondZone.GetUtcOffset(scenario.StartWall + firstSpan), postSwitch[0].StartTime.Offset);
                    Assert.AreEqual(firstSpan + secondSpan, TimeSpan.FromTicks(finalized.Sum(s => s.Duration.Ticks)));
                }
                else
                {
                    tracker.StopTracking();
                    Assert.IsNotEmpty(finalized);
                    Assert.AreEqual(firstSpan, TimeSpan.FromTicks(finalized.Sum(s => s.Duration.Ticks)),
                        "Zone switch on StopTracking must close the visit once in its original zone without double-counting.");
                    Assert.AreEqual(scenario.FirstZone.GetUtcOffset(scenario.StartWall), finalized[0].StartTime.Offset);
                }
            },
            trials: 150);
    }

    private sealed record BoundaryGapScenario(int ObservedSeconds, int GapSeconds, bool StopAtOrBeforeStart);

    [TestMethod]
    public void UnobservedGapsAndNonPositiveStops_RespectMaximumBoundsAndEmitNoInvalidSlices()
    {
        PropertyCheck.ForAll(
            generate: rng =>
            {
                bool nonPositive = rng.NextBool(0.35);
                if (nonPositive)
                {
                    int delta = rng.EdgeOrRange(-3600, 0, [0, -1, -60, -3600], 0.5);
                    return new BoundaryGapScenario(0, delta, true);
                }

                int observed = rng.EdgeOrRange(0, 7200, [0, 1, 10, 600, 3600], 0.4);
                int gap = rng.EdgeOrRange(86_401, 259_200, [86_401, 86_402, 90_000, 172_800], 0.4);
                return new BoundaryGapScenario(observed, gap, false);
            },
            property: scenario =>
            {
                var start = new DateTimeOffset(2026, 5, 20, 9, 0, 0, TimeSpan.Zero);
                var monotonic = TimeSpan.Zero;
                var wall = start;
                var finalized = new List<UsageSlice>();

                using var tracker = new WindowTrackingService
                {
                    ClockForTest = () => new(wall, monotonic, TimeZoneInfo.Utc)
                };
                tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
                tracker.StartTracking();
                tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Doc");

                if (scenario.StopAtOrBeforeStart)
                {
                    monotonic = TimeSpan.FromSeconds(scenario.GapSeconds);
                    wall = start + monotonic;
                    tracker.StopTracking();
                    Assert.IsEmpty(finalized, "Stopping at or before visit start must not emit any slice.");
                    return;
                }

                if (scenario.ObservedSeconds > 0)
                {
                    monotonic = TimeSpan.FromSeconds(scenario.ObservedSeconds);
                    wall = start + monotonic;
                    tracker.UpdateFocusedRecordForTest();
                }

                monotonic += TimeSpan.FromSeconds(scenario.GapSeconds);
                wall = start + monotonic;
                tracker.StopTracking();

                if (scenario.ObservedSeconds == 0)
                {
                    Assert.IsEmpty(finalized, "An unobserved >24h gap with zero prior observed duration must emit no slice.");
                }
                else
                {
                    Assert.AreEqual(TimeSpan.FromSeconds(scenario.ObservedSeconds),
                        TimeSpan.FromTicks(finalized.Sum(s => s.Duration.Ticks)),
                        "An unobserved >24h gap must stop counting at the last observation.");
                }
            },
            trials: 150);
    }

    private enum FinalizeBoundaryKind
    {
        ExactMidnight,
        TwoMidnightsExact,
        SameDayPositive,
        ZeroDuration,
        CrossesMidnightMidDay
    }

    private enum CloseTrigger
    {
        StopTracking,
        SwitchWindow,
        StopWhileIdle,
        ExitIdle
    }

    private sealed record FinalizeNotificationScenario(
        DateTimeOffset StartWall,
        TimeZoneInfo FirstZone,
        TimeZoneInfo SecondZone,
        bool ChangeZone,
        bool UnobservedGap,
        int ObservedSeconds,
        FinalizeBoundaryKind BoundaryKind,
        CloseTrigger Trigger)
    {
        public override string ToString() =>
            $"Start={StartWall:o}, {FirstZone.Id}->{(ChangeZone ? SecondZone.Id : FirstZone.Id)}, Gap={UnobservedGap} (obs={ObservedSeconds}s), Kind={BoundaryKind}, Trigger={Trigger}";
    }

    [TestMethod]
    public void FinalizeRecord_OnZoneChangeExactMidnightOrGap_AlwaysNotifiesEndedRecordWithoutDuplicateSlices()
    {
        PropertyCheck.ForAll(
            generate: rng =>
            {
                var firstZone = rng.Pick(TestZones);
                var secondZone = rng.Pick(TestZones);
                while (secondZone.Equals(firstZone))
                    secondZone = rng.Pick(TestZones);

                var kind = rng.Pick<FinalizeBoundaryKind>(Enum.GetValues<FinalizeBoundaryKind>());
                bool changeZone = rng.NextBool(0.5);
                bool gap = rng.NextBool(0.3);
                int observed = rng.EdgeOrRange(0, 3600, [0, 1, 15, 600], 0.5);
                var trigger = rng.Pick<CloseTrigger>(Enum.GetValues<CloseTrigger>());

                var baseDay = rng.Pick(AnchorDates).Date;
                var localStart = kind is FinalizeBoundaryKind.ExactMidnight or FinalizeBoundaryKind.TwoMidnightsExact or FinalizeBoundaryKind.CrossesMidnightMidDay
                    ? baseDay.AddHours(23).AddMinutes(rng.NextInt(40, 59)).AddSeconds(rng.NextInt(0, 59))
                    : baseDay.AddHours(rng.NextInt(1, 20)).AddMinutes(rng.NextInt(0, 59));
                var startWall = ToZoneOffset(localStart, firstZone);
                return new FinalizeNotificationScenario(startWall, firstZone, secondZone, changeZone, gap, observed, kind, trigger);
            },
            property: scenario =>
            {
                var zone = scenario.FirstZone;
                var monotonic = TimeSpan.Zero;
                var wall = scenario.StartWall;
                var finalized = new List<UsageSlice>();
                var updates = new List<AppUsageRecord>();

                using var tracker = new WindowTrackingService
                {
                    ClockForTest = () => new(wall, monotonic, zone)
                };
                tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
                tracker.UsageRecordUpdated += (_, record) => updates.Add(record);
                tracker.StartTracking();

                bool isIdleVisit = scenario.Trigger is CloseTrigger.StopWhileIdle or CloseTrigger.ExitIdle;
                string expectedProcess = isIdleVisit ? AppUsageRecord.IdleProcessName : "fixture-editor";
                if (isIdleVisit)
                    tracker.ApplyIdleStateForTest(true);
                else
                    tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Doc");

                TimeSpan expectedTotal;
                if (scenario.UnobservedGap)
                {
                    if (scenario.ObservedSeconds > 0)
                    {
                        monotonic = TimeSpan.FromSeconds(scenario.ObservedSeconds);
                        wall = TimeZoneInfo.ConvertTime(scenario.StartWall + monotonic, zone);
                        if (isIdleVisit)
                            tracker.ApplyIdleStateForTest(true);
                        else
                            tracker.UpdateFocusedRecordForTest();
                    }
                    expectedTotal = TimeSpan.FromSeconds(scenario.ObservedSeconds);
                    monotonic += TimeSpan.FromHours(25);
                }
                else
                {
                    expectedTotal = scenario.BoundaryKind switch
                    {
                        FinalizeBoundaryKind.ZeroDuration => TimeSpan.Zero,
                        FinalizeBoundaryKind.SameDayPositive => TimeSpan.FromSeconds(15),
                        FinalizeBoundaryKind.ExactMidnight =>
                            ToZoneOffset(scenario.StartWall.Date.AddDays(1), scenario.FirstZone) - scenario.StartWall,
                        FinalizeBoundaryKind.TwoMidnightsExact =>
                            ToZoneOffset(scenario.StartWall.Date.AddDays(2), scenario.FirstZone) - scenario.StartWall,
                        FinalizeBoundaryKind.CrossesMidnightMidDay =>
                            (ToZoneOffset(scenario.StartWall.Date.AddDays(1), scenario.FirstZone) - scenario.StartWall) + TimeSpan.FromSeconds(30),
                        _ => TimeSpan.FromSeconds(15),
                    };
                    if (expectedTotal > TimeSpan.FromHours(24))
                    {
                        monotonic = TimeSpan.FromHours(12);
                        wall = TimeZoneInfo.ConvertTime(scenario.StartWall + monotonic, zone);
                        if (isIdleVisit)
                            tracker.ApplyIdleStateForTest(true);
                        else
                            tracker.UpdateFocusedRecordForTest();
                    }
                    monotonic = expectedTotal;
                }

                if (scenario.ChangeZone)
                    zone = scenario.SecondZone;
                wall = TimeZoneInfo.ConvertTime(scenario.StartWall + monotonic, zone);

                int slicesBeforeClose = finalized.Count;
                updates.Clear();

                switch (scenario.Trigger)
                {
                    case CloseTrigger.StopTracking:
                    case CloseTrigger.StopWhileIdle:
                        tracker.StopTracking();
                        break;
                    case CloseTrigger.SwitchWindow:
                        tracker.ProcessWindowChangeForTest((IntPtr)2, 0, "fixture-browser", "Browser");
                        break;
                    case CloseTrigger.ExitIdle:
                        tracker.ApplyIdleStateForTest(false);
                        break;
                }

                var endedUpdates = updates.Where(u => u.EndTime.HasValue && !u.IsFocused).ToList();
                Assert.HasCount(1, endedUpdates, "Every FinalizeRecord must emit exactly one ended UsageRecordUpdated notification.");
                var ended = endedUpdates[0];
                Assert.AreEqual(expectedProcess, ended.ProcessName);
                Assert.IsFalse(ended.IsFocused);
                Assert.IsNotNull(ended.EndTime);

                if (scenario.Trigger == CloseTrigger.SwitchWindow)
                {
                    Assert.HasCount(2, updates, "Window switch should emit ended update for old visit and open update for new visit.");
                    Assert.IsTrue(updates[1].IsFocused && !updates[1].EndTime.HasValue && updates[1].ProcessName == "fixture-browser");
                }
                else
                {
                    Assert.HasCount(1, updates, "Closing without opening a new visit must emit exactly one ended update.");
                }

                var newSlices = finalized.Skip(slicesBeforeClose).ToList();
                if (newSlices.Count > 0)
                {
                    var lastSlice = newSlices[^1];
                    Assert.AreEqual(lastSlice, ended.FinalizedForReport,
                        "Ended notification must carry the last finalized slice for report reconciliation.");
                    Assert.AreEqual(lastSlice.StartTime.DateTime, ended.StartTime);
                    Assert.AreEqual(lastSlice.EndTime.DateTime, ended.EndTime);
                    Assert.AreEqual(lastSlice.Date, ended.Date);
                    Assert.AreEqual(lastSlice.Duration, ended.Duration);
                }
                else
                {
                    Assert.IsNull(ended.FinalizedForReport);
                    Assert.AreEqual(TimeSpan.Zero, ended.Duration);
                }

                // Verify total finalized time across the visit conserves elapsed time without duplicate writes.
                long actualTicks = 0;
                foreach (var slice in finalized)
                {
                    var span = slice.EndTime - slice.StartTime;
                    Assert.AreEqual(span > UsageSlice.MaximumDuration ? UsageSlice.MaximumDuration : span, slice.Duration);
                    actualTicks += slice.Duration.Ticks;
                }
                if (finalized.All(s => s.EndTime - s.StartTime <= UsageSlice.MaximumDuration))
                {
                    Assert.AreEqual(expectedTotal.Ticks, actualTicks,
                        "Finalized slices must conserve exact expected elapsed time without duplicates.");
                }
            },
            trials: 200);
    }

    private static DateTimeOffset ToZoneOffset(DateTime localTime, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
            unspecified = unspecified.AddHours(1);
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }

    private static IEnumerable<ClockSequence> ShrinkClockSequence(ClockSequence seq)
    {
        foreach (var steps in PropertyShrink.Array(seq.Steps, ShrinkStep, minLength: 1))
            yield return seq with { Steps = steps };
    }

    private static IEnumerable<ClockStep> ShrinkStep(ClockStep step)
    {
        foreach (var jump in PropertyShrink.Int(step.WallJumpMs, 0))
            yield return step with { WallJumpMs = jump };
        foreach (var adv in PropertyShrink.Int(step.AdvanceMs, 1))
            if (adv >= 1) yield return step with { AdvanceMs = adv };
    }

    private static IEnumerable<MultiDayVisit> ShrinkMultiDayVisit(MultiDayVisit v)
    {
        foreach (var ticks in PropertyShrink.Array(v.TickAdvanceSeconds, s => PropertyShrink.Int(s, 1).Where(x => x >= 1), minLength: 1))
            yield return v with { TickAdvanceSeconds = ticks };
    }
}
