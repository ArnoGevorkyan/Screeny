using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;
using Windows.Media.Control;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class TrackingIdleAndMediaPropertyTests
{
    private const string Idle = "Idle / Away";
    private static readonly uint CurrentPid = (uint)Environment.ProcessId;
    private static readonly DateTimeOffset BaseStart = new(2026, 5, 20, 9, 0, 0, TimeSpan.Zero);

    private sealed record IdleCutoffScenario(
        int StartHour,
        int StartMinute,
        int StartSecond,
        int ElapsedSeconds,
        int InputAgeSeconds,
        int WallClockJumpSeconds,
        int TickBase,
        bool DisplayOffInsteadOfIdle)
    {
        public override string ToString() =>
            $"Start={StartHour:D2}:{StartMinute:D2}:{StartSecond:D2}, Elapsed={ElapsedSeconds}s, InputAge={InputAgeSeconds}s, Jump={WallClockJumpSeconds}s, TickBase={TickBase}, DisplayOff={DisplayOffInsteadOfIdle}";
    }

    [TestMethod]
    public void IdleAndDisplayOff_PartitionElapsedTimeAtLastConfirmedInput_EvenAcrossMidnightAndClockJumps()
    {
        PropertyCheck.ForAll(
            generate: rng =>
            {
                bool nearMidnight = rng.NextBool(0.35);
                int hour = nearMidnight ? 23 : rng.NextInt(0, 22);
                int minute = nearMidnight ? rng.EdgeOrRange(55, 59, [58, 59], 0.5) : rng.NextInt(0, 59);
                int second = nearMidnight ? rng.EdgeOrRange(0, 59, [0, 30, 55, 59], 0.5) : rng.NextInt(0, 59);

                bool displayOff = rng.NextBool(0.45);
                int inputAge = displayOff
                    ? rng.EdgeOrRange(0, 600, [0, 1, 5, 60, 300, 301, 450], 0.4)
                    : rng.EdgeOrRange(0, 600, [0, 1, 299, 300, 301, 302, 400, 600], 0.5);
                int elapsed = rng.EdgeOrRange(1, 900, [1, 5, 30, 299, 300, 301, 305, 350, 600], 0.4);
                int wallJump = rng.EdgeOrRange(-3600, 3600, [0, -120, 120, -3600, 3600], 0.5);
                int tickBase = rng.EdgeOrRange(0, int.MaxValue, [0, 1000, int.MaxValue - 500_000, int.MaxValue - 50_000, unchecked((int)0xFFFFF000)], 0.35);

                return new IdleCutoffScenario(hour, minute, second, elapsed, inputAge, wallJump, tickBase, displayOff);
            },
            shrink: s => ShrinkIdleCutoff(s),
            property: scenario =>
            {
                var start = new DateTimeOffset(2026, 5, 20, scenario.StartHour, scenario.StartMinute, scenario.StartSecond, TimeSpan.Zero);
                var monotonic = TimeSpan.Zero;
                var wall = start;
                int tick = scenario.TickBase;
                (bool Success, uint Tick) input = (true, unchecked((uint)tick));
                var finalized = new List<UsageSlice>();

                using var tracker = new WindowTrackingService
                {
                    ClockForTest = () => new(wall, monotonic, TimeZoneInfo.Utc),
                    TickCountForTest = () => tick,
                    ReadLastInputForTest = () => input,
                    RequestMediaManagerForTest = () => Task.FromResult(new GlobalSystemMediaTransportControlsSessionManager()),
                };
                tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
                tracker.StartTracking();
                tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Doc");

                var eventTime = TimeSpan.FromSeconds(scenario.ElapsedSeconds);
                monotonic = eventTime;
                wall = start + eventTime + TimeSpan.FromSeconds(scenario.WallClockJumpSeconds);
                tick = unchecked(scenario.TickBase + scenario.ElapsedSeconds * 1000);
                input = (true, unchecked((uint)(tick - scenario.InputAgeSeconds * 1000)));

                if (scenario.DisplayOffInsteadOfIdle)
                {
                    tracker.StopTracking(displayOff: true);

                    long expectedAppSeconds = Math.Clamp(scenario.ElapsedSeconds - scenario.InputAgeSeconds, 0, scenario.ElapsedSeconds);
                    long expectedIdleSeconds = scenario.ElapsedSeconds - expectedAppSeconds;

                    AssertPartition(finalized, start, eventTime, TimeSpan.FromSeconds(expectedAppSeconds), TimeSpan.FromSeconds(expectedIdleSeconds));
                }
                else
                {
                    tracker.PollForTest();

                    var tail = TimeSpan.FromSeconds(15);
                    monotonic = eventTime + tail;
                    wall = start + monotonic + TimeSpan.FromSeconds(scenario.WallClockJumpSeconds);
                    tracker.StopTracking();

                    var totalElapsed = eventTime + tail;
                    if (scenario.InputAgeSeconds >= 301)
                    {
                        long expectedAppSeconds = Math.Clamp(scenario.ElapsedSeconds - scenario.InputAgeSeconds, 0, scenario.ElapsedSeconds);
                        var expectedApp = TimeSpan.FromSeconds(expectedAppSeconds);
                        var expectedIdle = totalElapsed - expectedApp;
                        AssertPartition(finalized, start, totalElapsed, expectedApp, expectedIdle);
                    }
                    else
                    {
                        AssertPartition(finalized, start, totalElapsed, totalElapsed, TimeSpan.Zero);
                    }
                }
            },
            trials: 200);
    }

    private enum IdentityMatchKind
    {
        AppIdExact,
        AppIdDifferentCase,
        DesktopFullPath,
        DesktopFileName,
        OtherAppOnly,
        PausedForegroundOnly,
        NoSessions
    }

    private sealed record MediaScenario(
        IdentityMatchKind MatchKind,
        int LastInputAtSeconds,
        int MediaStopAtSeconds,
        int PollStepSeconds,
        int TriggerAtSeconds,
        bool DisplayOffTrigger,
        bool IncludeBackgroundNoiseSession)
    {
        public override string ToString() =>
            $"Match={MatchKind}, LastInput={LastInputAtSeconds}s, MediaStop={MediaStopAtSeconds}s, PollStep={PollStepSeconds}s, Trigger={TriggerAtSeconds}s, DisplayOff={DisplayOffTrigger}, BgNoise={IncludeBackgroundNoiseSession}";
    }

    [TestMethod]
    public void MediaPlayback_OnlyMatchingPlayingForegroundAppExtendsCutoff_ShortAndLongClips()
    {
        PropertyCheck.ForAll(
            generate: rng =>
            {
                var matchKind = rng.Pick<IdentityMatchKind>(Enum.GetValues<IdentityMatchKind>());
                bool displayOff = rng.NextBool(0.35);
                int lastInputAt = rng.EdgeOrRange(0, 60, [0, 1, 5, 10, 30, 60], 0.45);
                // Covers both short clips (<301s, PR #110) and long clips (>301s, PR #107).
                int mediaStopAt = rng.EdgeOrRange(0, 500, [0, 4, 5, 6, 15, 60, 180, 295, 305, 420], 0.45);
                int pollStep = rng.EdgeOrRange(1, 20, [1, 2, 5, 10], 0.5);
                int triggerAt = displayOff
                    ? Math.Max(lastInputAt + 1, Math.Max(mediaStopAt, rng.EdgeOrRange(10, 400, [10, 30, 120, 320], 0.4)))
                    : Math.Max(lastInputAt + 301, mediaStopAt + rng.EdgeOrRange(1, 310, [1, 5, 60, 301], 0.4));

                return new MediaScenario(matchKind, lastInputAt, mediaStopAt, pollStep, triggerAt, displayOff, rng.NextBool());
            },
            shrink: s => ShrinkMediaScenario(s),
            property: scenario =>
            {
                var monotonic = TimeSpan.Zero;
                var wall = BaseStart;
                int tick = 0;
                (bool Success, uint Tick) input = (true, 0);
                var foregroundWindow = (IntPtr)1;
                MediaSession[] currentSessions = [];

                var (appId, exePath, matchingSessionSource) = scenario.MatchKind switch
                {
                    IdentityMatchKind.AppIdExact => ("Fixture.MediaPlayer", (string?)null, "Fixture.MediaPlayer"),
                    IdentityMatchKind.AppIdDifferentCase => ("Fixture.MediaPlayer", (string?)null, "fixture.mediaplayer"),
                    IdentityMatchKind.DesktopFullPath => ((string?)null, "/Apps/FixturePlayer.exe", "/apps/fixtureplayer.exe"),
                    IdentityMatchKind.DesktopFileName => ((string?)null, "/Apps/FixturePlayer.exe", "fixtureplayer.exe"),
                    _ => ("Fixture.MediaPlayer", (string?)null, "Fixture.OtherApp"),
                };

                bool foregroundShouldMatch = scenario.MatchKind is
                    IdentityMatchKind.AppIdExact or
                    IdentityMatchKind.AppIdDifferentCase or
                    IdentityMatchKind.DesktopFullPath or
                    IdentityMatchKind.DesktopFileName;

                var finalized = new List<UsageSlice>();
                using var tracker = new WindowTrackingService
                {
                    ClockForTest = () => new(wall, monotonic, TimeZoneInfo.Utc),
                    TickCountForTest = () => tick,
                    ReadLastInputForTest = () => input,
                    ForegroundWindowForTest = foregroundWindow,
                    ReadWindowOwnerForTest = handle => handle == foregroundWindow ? (100u, CurrentPid) : (0u, 0u),
                    ReadMediaIdentityForTest = (_, _) => (appId, exePath),
                    RequestMediaManagerForTest = () => Task.FromResult(new GlobalSystemMediaTransportControlsSessionManager(currentSessions)),
                };
                tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
                tracker.StartTracking();
                tracker.ProcessWindowChangeForTest(foregroundWindow, (int)CurrentPid, "fixture-player", "Video");

                TimeSpan? expectedLastConfirmedPlayback = null;
                TimeSpan? lastEarlyCheckAt = null;
                bool becameIdle = false;

                for (int t = scenario.PollStepSeconds; t <= scenario.TriggerAtSeconds; t += scenario.PollStepSeconds)
                {
                    bool isTriggerStep = t + scenario.PollStepSeconds > scenario.TriggerAtSeconds;
                    int effectiveT = isTriggerStep ? scenario.TriggerAtSeconds : t;
                    SetClockAndSessions(effectiveT);

                    if (scenario.DisplayOffTrigger && isTriggerStep)
                    {
                        tracker.StopTracking(displayOff: true);
                        break;
                    }

                    int inputAgeSec = Math.Max(0, effectiveT - scenario.LastInputAtSeconds);
                    bool wouldCheckMedia = inputAgeSec >= 301 ||
                        (inputAgeSec >= 5 && (lastEarlyCheckAt == null || TimeSpan.FromSeconds(effectiveT) - lastEarlyCheckAt >= TimeSpan.FromSeconds(5)));

                    if (inputAgeSec < 301 && inputAgeSec >= 5 &&
                        (lastEarlyCheckAt == null || TimeSpan.FromSeconds(effectiveT) - lastEarlyCheckAt >= TimeSpan.FromSeconds(5)))
                    {
                        lastEarlyCheckAt = TimeSpan.FromSeconds(effectiveT);
                    }

                    bool isForegroundPlayingNow = foregroundShouldMatch && effectiveT <= scenario.MediaStopAtSeconds;
                    if (!becameIdle && wouldCheckMedia && isForegroundPlayingNow)
                    {
                        expectedLastConfirmedPlayback = TimeSpan.FromSeconds(effectiveT);
                    }
                    else if (!becameIdle && inputAgeSec >= 301)
                    {
                        becameIdle = true;
                    }

                    tracker.PollForTest();
                    if (becameIdle) break;
                }

                if (scenario.DisplayOffTrigger)
                {
                    if (tracker.IsTracking)
                    {
                        SetClockAndSessions(scenario.TriggerAtSeconds);
                        tracker.StopTracking(displayOff: true);
                    }
                }
                else
                {
                    var stopTime = TimeSpan.FromSeconds(scenario.TriggerAtSeconds + 10);
                    monotonic = stopTime;
                    wall = BaseStart + stopTime;
                    tracker.StopTracking();
                }

                var totalElapsed = monotonic;
                var expectedCutoff = TimeSpan.FromSeconds(scenario.LastInputAtSeconds);
                if (expectedLastConfirmedPlayback is { } playbackAt && playbackAt > expectedCutoff)
                    expectedCutoff = playbackAt;
                if (expectedCutoff > totalElapsed) expectedCutoff = totalElapsed;

                if (scenario.DisplayOffTrigger || becameIdle)
                {
                    AssertPartition(finalized, BaseStart, totalElapsed, expectedCutoff, totalElapsed - expectedCutoff);
                }
                else
                {
                    AssertPartition(finalized, BaseStart, totalElapsed, totalElapsed, TimeSpan.Zero);
                }

                void SetClockAndSessions(int second)
                {
                    monotonic = TimeSpan.FromSeconds(second);
                    wall = BaseStart + monotonic;
                    tick = second * 1000;
                    int effectiveLastInput = Math.Min(second, scenario.LastInputAtSeconds);
                    input = (true, (uint)(effectiveLastInput * 1000));

                    var list = new List<MediaSession>();
                    if (scenario.IncludeBackgroundNoiseSession)
                        list.Add(new MediaSession("Background.MusicPlayer", GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing));

                    if (second <= scenario.MediaStopAtSeconds)
                    {
                        if (foregroundShouldMatch)
                            list.Add(new MediaSession(matchingSessionSource, GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing));
                        else if (scenario.MatchKind == IdentityMatchKind.PausedForegroundOnly)
                            list.Add(new MediaSession("Fixture.MediaPlayer", GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused));
                        else if (scenario.MatchKind == IdentityMatchKind.OtherAppOnly)
                            list.Add(new MediaSession("Fixture.OtherApp", GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing));
                    }

                    currentSessions = [.. list];
                }
            },
            trials: 250);
    }

    private sealed record SwitchAndMidnightMediaScenario(
        int FirstAppSecondsBeforeSwitch,
        bool AppOneStaysPlayingInBackground,
        int SecondAppSecondsBeforeIdle,
        bool CrossMidnightWithPlayback)
    {
        public override string ToString() =>
            $"First={FirstAppSecondsBeforeSwitch}s, BgPlaying={AppOneStaysPlayingInBackground}, Second={SecondAppSecondsBeforeIdle}s, CrossMidnight={CrossMidnightWithPlayback}";
    }

    [TestMethod]
    public void MediaPlayback_AcrossMidnightAndWindowSwitches_NeverCreditsWrongAppOrDropsMidnightSplit()
    {
        PropertyCheck.ForAll(
            generate: rng => new SwitchAndMidnightMediaScenario(
                FirstAppSecondsBeforeSwitch: rng.EdgeOrRange(10, 120, [10, 20, 60], 0.4),
                AppOneStaysPlayingInBackground: rng.NextBool(),
                SecondAppSecondsBeforeIdle: rng.EdgeOrRange(305, 420, [305, 310, 360], 0.4),
                CrossMidnightWithPlayback: rng.NextBool()),
            property: scenario =>
            {
                var start = scenario.CrossMidnightWithPlayback
                    ? new DateTimeOffset(2026, 5, 20, 23, 59, 30, TimeSpan.Zero)
                    : BaseStart;
                var monotonic = TimeSpan.Zero;
                var wall = start;
                int tick = 0;
                (bool Success, uint Tick) input = (true, 0);
                var fgWindow = (IntPtr)1;
                MediaSession[] sessions = [];

                var finalized = new List<UsageSlice>();
                using var tracker = new WindowTrackingService
                {
                    ClockForTest = () => new(wall, monotonic, TimeZoneInfo.Utc),
                    TickCountForTest = () => tick,
                    ReadLastInputForTest = () => input,
                    ForegroundWindowForTest = fgWindow,
                    ReadWindowOwnerForTest = h => (100u, CurrentPid),
                    ReadMediaIdentityForTest = (h, _) => h == (IntPtr)1 ? ("App.One", null) : ("App.Two", null),
                    RequestMediaManagerForTest = () => Task.FromResult(new GlobalSystemMediaTransportControlsSessionManager(sessions)),
                };
                tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
                tracker.StartTracking();
                tracker.ProcessWindowChangeForTest((IntPtr)1, (int)CurrentPid, "fixture-one", "One");

                // Confirm playback on App.One, potentially crossing midnight.
                int firstDur = scenario.CrossMidnightWithPlayback ? Math.Max(45, scenario.FirstAppSecondsBeforeSwitch) : scenario.FirstAppSecondsBeforeSwitch;
                sessions = [new MediaSession("App.One", GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)];
                monotonic = TimeSpan.FromSeconds(firstDur);
                wall = start + monotonic;
                tick = firstDur * 1000;
                input = (true, 0); // No input since t=0, only App.One playback!
                tracker.PollForTest();

                if (scenario.CrossMidnightWithPlayback)
                {
                    // Confirmed playback past midnight must finalize the pre-midnight slice for App.One.
                    Assert.IsTrue(finalized.Any(s => s.ProcessName == "fixture-one" && s.Date == start.Date),
                        "Confirmed foreground playback crossing midnight must finalize the previous day's slice.");
                }

                // Switch to App.Two while App.One either stays playing in the background or pauses.
                fgWindow = (IntPtr)2;
                if (!scenario.AppOneStaysPlayingInBackground)
                    sessions = [new MediaSession("App.One", GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused)];
                tracker.ProcessWindowChangeForTest((IntPtr)2, (int)CurrentPid, "fixture-two", "Two");

                // Advance past idle threshold with NO input since t=0 and NO playback by App.Two.
                int idlePollAt = firstDur + scenario.SecondAppSecondsBeforeIdle;
                monotonic = TimeSpan.FromSeconds(idlePollAt);
                wall = start + monotonic;
                tick = idlePollAt * 1000;
                input = (true, 0);
                tracker.PollForTest();

                // Stop 10 seconds later.
                monotonic = TimeSpan.FromSeconds(idlePollAt + 10);
                wall = start + monotonic;
                tracker.StopTracking();

                // App.Two had zero input and zero foreground playback after switching, so it must NOT inherit App.One's playback!
                var appOneTotal = TimeSpan.FromTicks(finalized.Where(s => s.ProcessName == "fixture-one").Sum(s => s.Duration.Ticks));
                var appTwoTotal = TimeSpan.FromTicks(finalized.Where(s => s.ProcessName == "fixture-two").Sum(s => s.Duration.Ticks));
                var idleTotal = TimeSpan.FromTicks(finalized.Where(s => s.ProcessName == Idle).Sum(s => s.Duration.Ticks));

                Assert.AreEqual(TimeSpan.FromSeconds(firstDur), appOneTotal, "App.One must keep its exact pre-switch active time.");
                Assert.AreEqual(TimeSpan.Zero, appTwoTotal, "App.Two must not inherit App.One's background playback credit.");
                Assert.AreEqual(TimeSpan.FromSeconds(scenario.SecondAppSecondsBeforeIdle + 10), idleTotal,
                    "Post-switch time without App.Two input or playback must be accounted as Idle / Away.");
                Assert.AreEqual(monotonic, appOneTotal + appTwoTotal + idleTotal);
            },
            trials: 150);
    }

    private enum ObsEventKind
    {
        FailedInputRead,
        IdlePoll,
        ActivePoll,
        OwnerRaceOnIdleExit,
        PauseAndResume,
    }

    private sealed record ObsStep(ObsEventKind Kind, int DeltaSeconds);

    [TestMethod]
    public void ObservationRacesFailedInputsAndPause_NeverFlipIdleOrBackfillRejectedCaptures()
    {
        PropertyCheck.ForAll(
            generate: rng =>
            {
                int count = rng.NextInt(2, 12);
                var steps = new ObsStep[count];
                for (int i = 0; i < count; i++)
                {
                    var kind = rng.Pick<ObsEventKind>(Enum.GetValues<ObsEventKind>());
                    int delta = rng.EdgeOrRange(1, 400, [1, 5, 30, 301, 350], 0.4);
                    steps[i] = new ObsStep(kind, delta);
                }
                return steps;
            },
            shrink: steps => PropertyShrink.Array(steps, minLength: 1),
            format: steps => string.Join("; ", steps.Select(s => $"{s.Kind}+{s.DeltaSeconds}s")),
            property: steps =>
            {
                var monotonic = TimeSpan.Zero;
                var wall = BaseStart;
                int tick = 0;
                (bool Success, uint Tick) input = (true, 0);
                var fgWindow = (IntPtr)1;
                bool causeOwnerRace = false;
                int ownerReads = 0;

                var finalized = new List<UsageSlice>();
                using var tracker = new WindowTrackingService
                {
                    ClockForTest = () => new(wall, monotonic, TimeZoneInfo.Utc),
                    TickCountForTest = () => tick,
                    ReadLastInputForTest = () => input,
                    ForegroundWindowForTest = fgWindow,
                    ReadWindowOwnerForTest = handle =>
                    {
                        if (handle != fgWindow) return (0u, 0u);
                        ownerReads++;
                        if (causeOwnerRace && ownerReads % 2 == 0)
                            return (999u, CurrentPid + 1); // Owner changed mid-capture!
                        return (100u, CurrentPid);
                    },
                    RequestMediaManagerForTest = () => Task.FromResult(new GlobalSystemMediaTransportControlsSessionManager()),
                };
                tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
                tracker.StartTracking();

                bool expectedIdle = false;
                foreach (var step in steps)
                {
                    monotonic += TimeSpan.FromSeconds(step.DeltaSeconds);
                    wall = BaseStart + monotonic;
                    tick = (int)monotonic.TotalMilliseconds;

                    switch (step.Kind)
                    {
                        case ObsEventKind.FailedInputRead:
                            input = (false, 0);
                            causeOwnerRace = false;
                            tracker.PollForTest();
                            bool nowIdle = tracker.GetRecords().Any(r => r.IsIdle);
                            Assert.AreEqual(expectedIdle, nowIdle,
                                "Failed input read (Success=false) must never transition idle state.");
                            break;

                        case ObsEventKind.IdlePoll:
                            input = (true, unchecked((uint)(tick - 305_000)));
                            causeOwnerRace = false;
                            tracker.PollForTest();
                            expectedIdle = true;
                            Assert.IsTrue(tracker.GetRecords().Any(r => r.IsIdle),
                                "Idle poll with inputAge >= 301s must enter Idle / Away.");
                            break;

                        case ObsEventKind.ActivePoll:
                            input = (true, unchecked((uint)tick));
                            causeOwnerRace = false;
                            ownerReads = 0;
                            var captureTime = BaseStart + monotonic;
                            tracker.PollForTest();
                            if (expectedIdle)
                            {
                                expectedIdle = false;
                                var current = tracker.CurrentRecord;
                                Assert.IsNotNull(current, "Valid active poll after idle must open a foreground record.");
                                Assert.AreEqual(captureTime.DateTime, current.StartTime,
                                    "Resumed foreground visit must start at capture time without backfilling rejected gaps.");
                            }
                            break;

                        case ObsEventKind.OwnerRaceOnIdleExit:
                            input = (true, unchecked((uint)tick));
                            causeOwnerRace = true;
                            ownerReads = 0;
                            bool wasIdle = expectedIdle;
                            tracker.PollForTest();
                            if (wasIdle)
                            {
                                expectedIdle = false;
                                Assert.IsNull(tracker.CurrentRecord,
                                    "Mid-capture owner race must reject the capture instead of saving under a mixed owner.");
                            }
                            break;

                        case ObsEventKind.PauseAndResume:
                            causeOwnerRace = false;
                            tracker.StopTracking();
                            int countAfterFirstStop = finalized.Count;
                            tracker.StopTracking();
                            Assert.HasCount(countAfterFirstStop, finalized, "Second StopTracking must be a no-op.");
                            expectedIdle = false;
                            tracker.StartTracking();
                            break;
                    }
                }

                tracker.StopTracking();

                foreach (var slice in finalized)
                {
                    Assert.IsTrue(slice.EndTime > slice.StartTime);
                    Assert.IsTrue(slice.Duration > TimeSpan.Zero);
                    Assert.IsTrue(slice.Duration <= UsageSlice.MaximumDuration);
                    Assert.AreEqual(slice.StartTime.Date, slice.Date);
                }
            },
            trials: 200);
    }

    private enum PostMidnightResolution
    {
        Idle,
        DisplayOff,
        ActiveInputThenStop,
        DirectStop
    }

    private sealed record FailedInputMidnightScenario(
        int PreMidnightSeconds,
        int LastInputOffsetSeconds,
        int[] FailedPollAfterMidnightSeconds,
        int? PlaybackAtSeconds,
        PostMidnightResolution Resolution)
    {
        public override string ToString() =>
            $"Pre={PreMidnightSeconds}s, LastIn={LastInputOffsetSeconds}s, FailedAt=[{string.Join(",", FailedPollAfterMidnightSeconds)}], Playback={PlaybackAtSeconds?.ToString() ?? "none"}, Res={Resolution}";
    }

    [TestMethod]
    public void FailedInputReadsAfterMidnight_NeverCommitUnconfirmedAwayTimeAsActive()
    {
        PropertyCheck.ForAll(
            generate: rng =>
            {
                int preMidnight = rng.EdgeOrRange(10, 295, [10, 30, 120, 240, 295], 0.45);
                int lastInput = rng.EdgeOrRange(0, preMidnight - 1, [0, 1, preMidnight / 2, preMidnight - 1], 0.45);
                int failCount = rng.NextInt(1, 4);
                var failOffsets = new int[failCount];
                int cur = 0;
                for (int i = 0; i < failCount; i++)
                {
                    cur += rng.EdgeOrRange(1, 60, [1, 5, 10, 30], 0.5);
                    failOffsets[i] = cur;
                }
                int? playbackAt = rng.NextInt(0, 2) switch
                {
                    0 => null,
                    1 => rng.EdgeOrRange(Math.Min(lastInput + 5, preMidnight - 1), preMidnight - 1, [preMidnight - 1, Math.Max(5, preMidnight - 10)], 0.5),
                    _ => preMidnight + failOffsets[0],
                };
                var resolution = rng.Pick<PostMidnightResolution>(Enum.GetValues<PostMidnightResolution>());
                return new FailedInputMidnightScenario(preMidnight, lastInput, failOffsets, playbackAt, resolution);
            },
            property: scenario =>
            {
                var midnight = new DateTimeOffset(2026, 5, 21, 0, 0, 0, TimeSpan.Zero);
                var start = midnight.AddSeconds(-scenario.PreMidnightSeconds);
                var monotonic = TimeSpan.Zero;
                var wall = start;
                int tick = 1_000_000;
                (bool Success, uint Tick) input = (true, (uint)tick);
                var fgWindow = (IntPtr)1;
                MediaSession[] sessions = [];

                var finalized = new List<UsageSlice>();
                using var tracker = new WindowTrackingService
                {
                    ClockForTest = () => new(wall, monotonic, TimeZoneInfo.Utc),
                    TickCountForTest = () => tick,
                    ReadLastInputForTest = () => input,
                    ForegroundWindowForTest = fgWindow,
                    ReadWindowOwnerForTest = h => h == fgWindow ? (100u, CurrentPid) : (0u, 0u),
                    ReadMediaIdentityForTest = (_, _) => ("App.Player", null),
                    RequestMediaManagerForTest = () => Task.FromResult(new GlobalSystemMediaTransportControlsSessionManager(sessions)),
                };
                tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
                tracker.StartTracking();
                tracker.ProcessWindowChangeForTest(fgWindow, (int)CurrentPid, "fixture-player", "Video");

                int confirmedThrough = scenario.LastInputOffsetSeconds;
                if (scenario.PlaybackAtSeconds is { } pb && pb < scenario.PreMidnightSeconds && pb - scenario.LastInputOffsetSeconds >= 5)
                {
                    monotonic = TimeSpan.FromSeconds(pb);
                    wall = start + monotonic;
                    tick = 1_000_000 + pb * 1000;
                    input = (true, (uint)(1_000_000 + scenario.LastInputOffsetSeconds * 1000));
                    sessions = [new MediaSession("App.Player", GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)];
                    tracker.PollForTest();
                    confirmedThrough = Math.Max(confirmedThrough, pb);
                    sessions = [];
                }

                bool playbackPassedMidnight = false;
                foreach (int afterMid in scenario.FailedPollAfterMidnightSeconds)
                {
                    int sec = scenario.PreMidnightSeconds + afterMid;
                    monotonic = TimeSpan.FromSeconds(sec);
                    wall = start + monotonic;
                    tick = 1_000_000 + sec * 1000;
                    input = (false, 0u);
                    bool playingNow = scenario.PlaybackAtSeconds == sec;
                    sessions = playingNow
                        ? [new MediaSession("App.Player", GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)]
                        : [];

                    tracker.PollForTest();

                    if (playingNow)
                    {
                        playbackPassedMidnight = true;
                        confirmedThrough = Math.Max(confirmedThrough, sec);
                        Assert.IsNotEmpty(finalized,
                            "Confirmed post-midnight foreground playback must still split the completed pre-midnight day.");
                    }
                    else if (!playbackPassedMidnight)
                    {
                        Assert.IsEmpty(finalized,
                            "Failed input read after midnight without post-midnight playback must defer midnight split.");
                    }
                }

                sessions = [];
                int lastFailedSec = scenario.PreMidnightSeconds + scenario.FailedPollAfterMidnightSeconds[^1];
                switch (scenario.Resolution)
                {
                    case PostMidnightResolution.Idle:
                    {
                        int idleSec = Math.Max(lastFailedSec + 1, scenario.LastInputOffsetSeconds + 305);
                        monotonic = TimeSpan.FromSeconds(idleSec);
                        wall = start + monotonic;
                        tick = 1_000_000 + idleSec * 1000;
                        input = (true, (uint)(1_000_000 + scenario.LastInputOffsetSeconds * 1000));
                        tracker.PollForTest();

                        monotonic = TimeSpan.FromSeconds(idleSec + 10);
                        wall = start + monotonic;
                        tracker.StopTracking();

                        var expectedApp = TimeSpan.FromSeconds(confirmedThrough);
                        AssertPartition(finalized, start, monotonic, expectedApp, monotonic - expectedApp);
                        break;
                    }
                    case PostMidnightResolution.DisplayOff:
                    {
                        int offSec = lastFailedSec + 5;
                        monotonic = TimeSpan.FromSeconds(offSec);
                        wall = start + monotonic;
                        tick = 1_000_000 + offSec * 1000;
                        input = (true, (uint)(1_000_000 + scenario.LastInputOffsetSeconds * 1000));
                        tracker.StopTracking(displayOff: true);

                        var expectedApp = TimeSpan.FromSeconds(confirmedThrough);
                        AssertPartition(finalized, start, monotonic, expectedApp, monotonic - expectedApp);
                        break;
                    }
                    case PostMidnightResolution.ActiveInputThenStop:
                    {
                        int activeSec = lastFailedSec + 5;
                        monotonic = TimeSpan.FromSeconds(activeSec);
                        wall = start + monotonic;
                        tick = 1_000_000 + activeSec * 1000;
                        input = (true, (uint)tick);
                        tracker.PollForTest();
                        Assert.IsTrue(finalized.Any(s => s.Date == start.Date && s.ProcessName == "fixture-player"),
                            "Confirmed post-midnight input must commit the deferred pre-midnight slice.");

                        monotonic = TimeSpan.FromSeconds(activeSec + 10);
                        wall = start + monotonic;
                        tracker.StopTracking();
                        AssertPartition(finalized, start, monotonic, monotonic, TimeSpan.Zero);
                        break;
                    }
                    case PostMidnightResolution.DirectStop:
                    {
                        monotonic = TimeSpan.FromSeconds(lastFailedSec + 5);
                        wall = start + monotonic;
                        tracker.StopTracking();
                        AssertPartition(finalized, start, monotonic, monotonic, TimeSpan.Zero);
                        break;
                    }
                }
            },
            trials: 200);
    }

    private static void AssertPartition(
        List<UsageSlice> finalized,
        DateTimeOffset start,
        TimeSpan totalElapsed,
        TimeSpan expectedApp,
        TimeSpan expectedIdle)
    {
        var actualApp = TimeSpan.FromTicks(finalized.Where(s => s.ProcessName != Idle).Sum(s => s.Duration.Ticks));
        var actualIdle = TimeSpan.FromTicks(finalized.Where(s => s.ProcessName == Idle).Sum(s => s.Duration.Ticks));

        Assert.AreEqual(expectedApp, actualApp, $"Active app time mismatch (expected {expectedApp}, actual {actualApp}).");
        Assert.AreEqual(expectedIdle, actualIdle, $"Idle / Away time mismatch (expected {expectedIdle}, actual {actualIdle}).");
        Assert.AreEqual(totalElapsed, actualApp + actualIdle, "Active + Away must conserve exact elapsed time.");

        if (finalized.Count > 0)
        {
            Assert.AreEqual(start, finalized[0].StartTime);
            Assert.AreEqual(start + totalElapsed, finalized[^1].EndTime);
            for (int i = 1; i < finalized.Count; i++)
            {
                Assert.AreEqual(finalized[i - 1].EndTime, finalized[i].StartTime,
                    "Adjacent active/away/midnight slices must share exact boundaries with no gap or overlap.");
            }
        }
    }

    private static IEnumerable<IdleCutoffScenario> ShrinkIdleCutoff(IdleCutoffScenario s)
    {
        foreach (var j in PropertyShrink.Int(s.WallClockJumpSeconds, 0))
            yield return s with { WallClockJumpSeconds = j };
        foreach (var e in PropertyShrink.Int(s.ElapsedSeconds, 1))
            if (e >= 1) yield return s with { ElapsedSeconds = e };
        foreach (var a in PropertyShrink.Int(s.InputAgeSeconds, 0))
            if (a >= 0) yield return s with { InputAgeSeconds = a };
    }

    private static IEnumerable<MediaScenario> ShrinkMediaScenario(MediaScenario s)
    {
        if (s.IncludeBackgroundNoiseSession)
            yield return s with { IncludeBackgroundNoiseSession = false };
        foreach (var stop in PropertyShrink.Int(s.MediaStopAtSeconds, 0))
            if (stop >= 0) yield return s with { MediaStopAtSeconds = stop };
        foreach (var inp in PropertyShrink.Int(s.LastInputAtSeconds, 0))
            if (inp >= 0) yield return s with { LastInputAtSeconds = inp };
    }
}
