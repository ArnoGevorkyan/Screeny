using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;
using Windows.Media.Control;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class WindowTrackingObservationTests : LedgerFixture
{
    private const string Idle = "Idle / Away";
    private static readonly uint ProcessId = (uint)Environment.ProcessId;
    private readonly List<UsageSlice> _finalized = [];
    private WindowTrackingService _tracker = null!;
    private DateTimeOffset _now = Start;
    private int _tick;
    private (bool Success, uint Tick) _input;

    [TestInitialize]
    public void StartTracker()
    {
        _tracker = new WindowTrackingService
        {
            ClockForTest = () => new(_now, _now - Start),
            ReadLastInputForTest = () => _input,
            TickCountForTest = () => _tick
        };
        _tracker.UsageSliceFinalized += (_, slice) => _finalized.Add(slice);
        _tracker.StartTracking();
    }

    [TestCleanup]
    public void DisposeTracker() => _tracker.Dispose();

    [TestMethod]
    [DataRow(-120)]
    [DataRow(120)]
    public void Poll_IdleThresholdAfterClockChange_SplitsVisitAtLastInput(int clockChange)
    {
        var elapsed = TimeSpan.Zero;
        _tracker.ClockForTest = () => new(_now, elapsed);
        _tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Document");

        elapsed = TimeSpan.FromSeconds(308);
        Poll(308 + clockChange, 300);
        Assert.IsEmpty(_finalized);

        elapsed = TimeSpan.FromSeconds(309);
        Poll(309 + clockChange, 301);
        elapsed = TimeSpan.FromSeconds(320);
        _now = Start.AddSeconds(320 + clockChange);
        _tracker.StopTracking();

        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], "fixture-editor", 0, 8);
        AssertSlice(_finalized[1], Idle, 8, 320);
    }

    [TestMethod]
    public void Poll_LastInputBeforeCurrentVisit_KeepsPriorSliceAndOmitsEmptyVisit()
    {
        _tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Document");
        _now = Start.AddSeconds(5);
        _tracker.ProcessWindowChangeForTest((IntPtr)2, 0, "fixture-browser", "Document");

        Poll(301, 301);
        _now = Start.AddSeconds(320);
        _tracker.StopTracking();

        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], "fixture-editor", 0, 5);
        AssertSlice(_finalized[1], Idle, 5, 320);
    }

    [TestMethod]
    public void Poll_IdleAfterMidnight_DoesNotFinalizeNoInputMinutesAsAppTime()
    {
        var midnight = Start.Date.AddDays(1);
        var elapsed = TimeSpan.Zero;
        _now = midnight.AddSeconds(-30);
        _tracker.ClockForTest = () => new(_now, elapsed);
        _tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Document");
        var lastInput = _now.AddSeconds(10);

        elapsed = TimeSpan.FromSeconds(35);
        Poll((int)(midnight.AddSeconds(5) - Start).TotalSeconds, 25);
        Assert.IsEmpty(_finalized);

        elapsed = TimeSpan.FromSeconds(311);
        Poll((int)(midnight.AddSeconds(281) - Start).TotalSeconds, 301);
        _now = midnight.AddSeconds(290);
        elapsed = TimeSpan.FromSeconds(320);
        _tracker.StopTracking();

        Assert.HasCount(3, _finalized);
        Assert.AreEqual("fixture-editor", _finalized[0].ProcessName);
        Assert.AreEqual(lastInput, _finalized[0].EndTime);
        Assert.AreEqual(Idle, _finalized[1].ProcessName);
        Assert.AreEqual(lastInput, _finalized[1].StartTime);
        Assert.AreEqual((DateTimeOffset)midnight, _finalized[1].EndTime);
        Assert.AreEqual(Idle, _finalized[2].ProcessName);
        Assert.AreEqual((DateTimeOffset)midnight, _finalized[2].StartTime);
        Assert.AreEqual(_now, _finalized[2].EndTime);
    }

    [TestMethod]
    [DataRow(18)]
    [DataRow(309)]
    public void StopTracking_DisplayOff_EndsAppAtLastInputAndAwayAtDisplayOff(int offAt)
    {
        _tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Document");
        Poll(offAt, offAt - 8);
        _tracker.StopTracking(displayOff: true);

        Poll(offAt + 10, offAt + 2);
        _tracker.StopTracking(displayOff: true);

        Assert.IsFalse(_tracker.IsTracking);
        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], "fixture-editor", 0, 8);
        AssertSlice(_finalized[1], Idle, 8, offAt);
    }

    [TestMethod]
    [DataRow(false, 340)]
    [DataRow(true, 360)]
    public void Poll_PlaybackEnds_UsesLaterOfPlaybackAndLastInput(bool newerInput, int expectedCutoff)
    {
        bool playing = true;
        StartPlayerVisit(() => playing ? "Player" : null);
        var elapsed = TimeSpan.Zero;
        _tracker.ClockForTest = () => new(_now, elapsed);

        elapsed = TimeSpan.FromSeconds(310);
        Poll(310, 302);
        elapsed = TimeSpan.FromSeconds(340);
        Poll(340, 332);
        playing = false;
        if (newerInput)
        {
            elapsed = TimeSpan.FromSeconds(360);
            Poll(360, 0);
        }

        int idleAt = newerInput ? 670 : 350;
        elapsed = TimeSpan.FromSeconds(idleAt);
        Poll(idleAt - 120, newerInput ? 310 : 342);
        elapsed = TimeSpan.FromSeconds(idleAt + 20);
        _now = Start.AddSeconds(idleAt - 100);
        _tracker.StopTracking();

        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], "fixture-player", 0, expectedCutoff);
        AssertSlice(_finalized[1], Idle, expectedCutoff, idleAt + 20);
    }

    [TestMethod]
    [DataRow(240.5, 240)]
    [DataRow(301.0, 300)]
    public void Poll_PlaybackEndsByIdleThreshold_KeepsLastConfirmedSample(double pausedAt, int expectedCutoff)
    {
        bool playing = true;
        StartPlayerVisit(() => playing ? "Player" : null);

        for (int ms = 500; ms <= 310_000; ms += 500)
        {
            playing = ms < pausedAt * 1000;
            _now = Start.AddMilliseconds(ms);
            _tick = ms;
            _input = (true, 0);
            _tracker.PollForTest();
        }
        _tracker.StopTracking();

        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], "fixture-player", 0, expectedCutoff);
        AssertSlice(_finalized[1], Idle, expectedCutoff, 310);
    }

    [TestMethod]
    public void Poll_EarlyPlaybackFinishesAfterNewerPoll_KeepsConfirmedSample()
    {
        bool playing = true;
        bool firstCheck = true;
        StartPlayerVisit(() =>
        {
            if (!playing) return null;
            if (firstCheck)
            {
                firstCheck = false;
                Poll(241, 241);
            }
            return "Player";
        });

        Poll(240, 240);
        playing = false;
        Poll(310, 310);
        _now = Start.AddSeconds(320);
        _tracker.StopTracking();

        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], "fixture-player", 0, 241);
        AssertSlice(_finalized[1], Idle, 241, 320);
    }

    [TestMethod]
    [DataRow("Player", 340)]
    [DataRow("BackgroundPlayer", 8)]
    public void StopTracking_DisplayOff_UsesOnlyConfirmedForegroundPlayback(string source, int expectedCutoff)
    {
        StartPlayerVisit(() => source);
        Poll(310, 302);
        Poll(340, 332);
        _now = Start.AddSeconds(350);
        _tick += 10_000;

        _tracker.StopTracking(displayOff: true);
        _tracker.StopTracking(displayOff: true);

        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], "fixture-player", 0, expectedCutoff);
        AssertSlice(_finalized[1], Idle, expectedCutoff, 350);
    }

    [TestMethod]
    public void Poll_ForegroundSwitchNotYetTracked_DoesNotCreditItsPlaybackToOldVisit()
    {
        StartPlayerVisit(() => "Player");
        _tracker.ForegroundWindowForTest = (IntPtr)2;
        Poll(340, 332);
        _now = Start.AddSeconds(350);
        _tracker.StopTracking();

        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], "fixture-player", 0, 8);
        AssertSlice(_finalized[1], Idle, 8, 350);
    }

    [TestMethod]
    public void Poll_InFlightPlayback_DoesNotExtendReopenedVisit()
    {
        StartPlayerVisit(() =>
        {
            _now = Start.AddSeconds(310);
            _tracker.ProcessWindowChangeForTest((IntPtr)2, 0, "fixture-editor", "Document");
            _now = Start.AddSeconds(320);
            _tracker.ProcessWindowChangeForTest((IntPtr)1, (int)ProcessId, "fixture-player", "Video");
            _now = Start.AddSeconds(340);
            return "Player";
        });
        Poll(340, 332);
        _now = Start.AddSeconds(350);
        _tick += 10_000;
        _tracker.StopTracking(displayOff: true);

        Assert.HasCount(3, _finalized);
        AssertSlice(_finalized[0], "fixture-player", 0, 310);
        AssertSlice(_finalized[1], "fixture-editor", 310, 320);
        AssertSlice(_finalized[2], Idle, 320, 350);
    }

    [TestMethod]
    public void Poll_PlaybackAcrossMidnight_FinalizesBothDaysBeforeAway()
    {
        int midnight = (int)(Start.Date.AddDays(1) - Start).TotalSeconds;
        _now = Start.AddSeconds(midnight - 330);
        bool playing = true;
        StartPlayerVisit(() => playing ? "Player" : null);
        Poll(midnight + 10, 332);
        playing = false;
        Poll(midnight + 20, 342);
        _now = Start.AddSeconds(midnight + 30);
        _tracker.StopTracking();

        Assert.HasCount(3, _finalized);
        AssertSlice(_finalized[0], "fixture-player", midnight - 330, midnight);
        AssertSlice(_finalized[1], "fixture-player", midnight, midnight + 10);
        AssertSlice(_finalized[2], Idle, midnight + 10, midnight + 30);
    }

    [TestMethod]
    public void Poll_FailedInputReadAfterMidnight_DefersMidnightSplitUntilConfirmedActivityOrIdle()
    {
        var midnight = Start.Date.AddDays(1);
        var elapsed = TimeSpan.Zero;
        _now = midnight.AddMinutes(-4);
        _tracker.ClockForTest = () => new(_now, elapsed);
        _tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Document");

        elapsed = TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(5);
        Poll((int)(midnight.AddSeconds(5) - Start).TotalSeconds, 245);
        Assert.IsEmpty(_finalized, "Valid poll without post-midnight input must defer midnight split.");

        elapsed = TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(6);
        Poll((int)(midnight.AddSeconds(6) - Start).TotalSeconds, null);
        Assert.IsEmpty(_finalized, "Failed input read after midnight with no playback must keep midnight split deferred.");

        elapsed = TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(5);
        Poll((int)(midnight.AddMinutes(1).AddSeconds(5) - Start).TotalSeconds, 305);
        _tracker.StopTracking();

        Assert.HasCount(2, _finalized);
        Assert.IsFalse(_finalized.Any(s => s.ProcessName == "fixture-editor"),
            "Pre-midnight away time must not be committed as active app usage.");
        Assert.AreEqual(Idle, _finalized[0].ProcessName);
        Assert.AreEqual((DateTimeOffset)midnight.AddMinutes(-4), _finalized[0].StartTime);
        Assert.AreEqual((DateTimeOffset)midnight, _finalized[0].EndTime);
        Assert.AreEqual(TimeSpan.FromMinutes(4), _finalized[0].Duration);
        Assert.AreEqual(Idle, _finalized[1].ProcessName);
        Assert.AreEqual((DateTimeOffset)midnight, _finalized[1].StartTime);
        Assert.AreEqual((DateTimeOffset)midnight.AddMinutes(1).AddSeconds(5), _finalized[1].EndTime);
        Assert.AreEqual(TimeSpan.FromSeconds(65), _finalized[1].Duration);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Poll_FailedInputReadAfterMidnightWithPlayback_SplitsOnlyWhenPlaybackPassedMidnight(bool playbackAfterMidnight)
    {
        int midnight = (int)(Start.Date.AddDays(1) - Start).TotalSeconds;
        _now = Start.AddSeconds(midnight - 60);
        bool playing = true;
        StartPlayerVisit(() => playing ? "Player" : null);

        if (playbackAfterMidnight)
        {
            Poll(midnight + 10, null);
            Assert.HasCount(1, _finalized);
            AssertSlice(_finalized[0], "fixture-player", midnight - 60, midnight);
        }
        else
        {
            Poll(midnight - 10, 50);
            playing = false;
            Poll(midnight + 10, null);
            Assert.IsEmpty(_finalized, "Pre-midnight playback alone must not confirm a post-midnight split when input read fails.");

            Poll(midnight + 255, 315);
            _tracker.StopTracking();

            Assert.HasCount(3, _finalized);
            AssertSlice(_finalized[0], "fixture-player", midnight - 60, midnight - 10);
            AssertSlice(_finalized[1], Idle, midnight - 10, midnight);
            AssertSlice(_finalized[2], Idle, midnight, midnight + 255);
        }
    }

    [TestMethod]
    public void Poll_FailedInputReadAfterMidnightWhileIdle_StillSplitsIdleAtMidnight()
    {
        int midnight = (int)(Start.Date.AddDays(1) - Start).TotalSeconds;
        _now = Start.AddSeconds(midnight - 320);
        _tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Document");
        Poll(midnight - 10, 310);
        Assert.IsEmpty(_finalized);

        Poll(midnight + 5, null);
        Assert.HasCount(1, _finalized);
        AssertSlice(_finalized[0], Idle, midnight - 320, midnight);
    }

    [TestMethod]
    public void ProcessWindowChange_SameWindowFailedInputAfterMidnight_DefersMidnightSplit()
    {
        int midnight = (int)(Start.Date.AddDays(1) - Start).TotalSeconds;
        _now = Start.AddSeconds(midnight - 120);
        _tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Document");

        _now = Start.AddSeconds(midnight + 5);
        _input = (false, 0u);
        _tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Document");
        Assert.IsEmpty(_finalized, "Same-window refresh with failed input read must not commit unconfirmed pre-midnight time.");

        Poll(midnight + 185, 305);
        _tracker.StopTracking();

        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], Idle, midnight - 120, midnight);
        AssertSlice(_finalized[1], Idle, midnight, midnight + 185);
    }

    [TestMethod]
    public void Poll_UnavailableInputDoesNotCloseIdle_KnownZeroClosesItOnce()
    {
        EnterIdle();
        Poll(15, null);
        Assert.HasCount(1, _tracker.GetRecords());
        Assert.AreEqual(Idle, _tracker.GetRecords().Single().ProcessName);
        Assert.IsEmpty(_finalized);
        Poll(20, 0);
        Poll(22, 0);
        AssertSlice(_finalized.Single(), Idle, 10, 20);
    }

    [TestMethod]
    [DataRow("OtherPlayer", true, "Player", null, true)]
    [DataRow("Player", false, "Player", null, true)]
    [DataRow("player", true, "Player", null, false)]
    [DataRow("Player", true, null, null, true)]
    [DataRow("/Other/Player.exe", true, null, "/Apps/Player.exe", true)]
    [DataRow("/apps/player.exe", true, null, "/Apps/Player.exe", false)]
    [DataRow("player.exe", true, null, "/Apps/Player.exe", false)]
    public void Poll_AwayWithMedia_OnlyPlayingForegroundAppKeepsItsVisit(
        string sourceAppId, bool playing, string? foregroundAppId, string? foregroundPath, bool expectIdle)
    {
        _tracker.StopTracking();
        _tracker.ForegroundWindowForTest = (IntPtr)1;
        _tracker.ReadWindowOwnerForTest = _ => (11u, ProcessId);
        _tracker.ReadMediaIdentityForTest = (_, _) => (foregroundAppId, foregroundPath);
        _tracker.RequestMediaManagerForTest = () => Task.FromResult(new GlobalSystemMediaTransportControlsSessionManager(
            new MediaSession("BackgroundPlayer", GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing),
            new MediaSession(sourceAppId, playing
                ? GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                : GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused)));
        _tracker.StartTracking();

        Poll(308, 301);
        Poll(3600, 3593);
        _tracker.StopTracking();

        using var foreground = Process.GetCurrentProcess();
        if (!expectIdle)
        {
            AssertSlice(_finalized.Single(), foreground.ProcessName, 0, 3600);
        }
        else
        {
            Assert.HasCount(2, _finalized);
            AssertSlice(_finalized[0], foreground.ProcessName, 0, 7);
            AssertSlice(_finalized[1], Idle, 7, 3600);
        }
    }

    [TestMethod]
    [DataRow(12u, false)]
    [DataRow(11u, true)]
    public void StartTracking_OwnerChangesDuringCapture_RejectsMixedVisit(uint secondThread, bool secondProcessChanges)
    {
        _tracker.StopTracking();
        _tracker.ForegroundWindowForTest = (IntPtr)1;
        var owners = new Queue<(uint, uint)>([(11, ProcessId),
            (secondThread, secondProcessChanges ? int.MaxValue : ProcessId)]);
        _tracker.ReadWindowOwnerForTest = _ => owners.Dequeue();
        _tracker.StartTracking();
        Assert.IsEmpty(owners);
        Assert.IsNull(_tracker.CurrentRecord);
    }

    [TestMethod]
    public async Task Poll_RejectedIdleReturn_RetriesWithoutBackfilling()
    {
        using var db = OpenDatabase();
        var writer = new UsageSliceWriter(db, (_, _, _) => { });
        _tracker.UsageSliceFinalized += (_, slice) => writer.Enqueue(slice);
        try
        {
            EnterIdle();
            _tracker.ForegroundWindowForTest = (IntPtr)1;
            bool ownerAvailable = false;
            int reads = 0;
            _tracker.ReadWindowOwnerForTest = _ =>
            {
                reads++;
                return ownerAvailable ? (11u, ProcessId) : (0u, 0u);
            };
            Poll(20, 0);
            AssertSlice(_finalized.Single(), Idle, 10, 20);
            Assert.IsNull(_tracker.CurrentRecord);
            ownerAvailable = true;
            var rejectedReads = reads;
            Poll(21, null);
            Assert.IsNull(_tracker.CurrentRecord);
            Assert.AreEqual(rejectedReads, reads);
            Poll(22, 0);
            Assert.AreEqual(Start.AddSeconds(22), _tracker.CurrentRecord?.StartTime);
            using var process = Process.GetCurrentProcess();
            var processName = process.ProcessName;
            Assert.AreEqual(processName, _tracker.CurrentRecord?.ProcessName);
            Assert.IsTrue(await writer.WaitForDrainAsync());
            Assert.HasCount(1, db.GetRawRecordsForDateRange(Start, Start));
            var acceptedReads = reads;
            Poll(23, 0);
            Assert.AreEqual(acceptedReads, reads);
            _now = Start.AddSeconds(25);
            _tracker.StopTracking();
            Assert.IsTrue(await writer.WaitForDrainAsync());
            using var reopened = OpenDatabase();
            var rows = reopened.GetRawRecordsForDateRange(Start, Start);
            Assert.HasCount(2, rows);
            var idle = rows.Single(row => row.ProcessName == Idle);
            var foreground = rows.Single(row => row.ProcessName == processName);
            Assert.AreEqual(Start.AddSeconds(10), idle.StartTime);
            Assert.AreEqual(Start.AddSeconds(20), idle.EndTime);
            Assert.AreEqual(Start.AddSeconds(22), foreground.StartTime);
            Assert.AreEqual(Start.AddSeconds(25), foreground.EndTime);
            Assert.IsTrue(rows.All(row => !row.IsFocused));
        }
        finally
        {
            writer.Stop();
        }
    }

    [TestMethod]
    public void Poll_RejectedStartupCapture_DoesNotRetry()
    {
        _tracker.StopTracking();
        _tracker.ForegroundWindowForTest = (IntPtr)1;
        int reads = 0;
        _tracker.ReadWindowOwnerForTest = _ =>
            ++reads == 1 ? (0u, 0u) : (11u, ProcessId);
        _tracker.StartTracking();
        Poll(22, 0);
        Assert.IsNull(_tracker.CurrentRecord);
        Assert.AreEqual(1, reads);
    }

    [TestMethod]
    public void Poll_AfterPauseAndRejectedStartup_DoesNotCarryIdleRetryForward()
    {
        EnterIdle();
        _tracker.ForegroundWindowForTest = (IntPtr)1;
        int reads = 0;
        _tracker.ReadWindowOwnerForTest = _ => { reads++; return (0, 0); };
        Poll(20, 0);
        _tracker.StopTracking();
        Poll(21, 0);
        Assert.AreEqual(1, reads);
        _tracker.StartTracking();
        Poll(22, 0);
        Assert.AreEqual(2, reads);
        Assert.IsNull(_tracker.CurrentRecord);
        AssertSlice(_finalized.Single(), Idle, 10, 20);
    }

    [TestMethod]
    public void Poll_ForegroundEventWhileRetryIsInFlight_KeepsAcceptedVisit()
    {
        EnterIdle();
        _tracker.ForegroundWindowForTest = (IntPtr)1;
        _tracker.ReadWindowOwnerForTest = _ => (0, 0);
        Poll(20, 0);
        int reads = 0;
        _tracker.ReadWindowOwnerForTest = _ =>
        {
            if (++reads == 2)
                _tracker.ProcessWindowChangeForTest((IntPtr)2, 0, "fixture-browser", "Fixture document");
            return (11, ProcessId);
        };
        Poll(22, 0);
        Assert.AreEqual("fixture-browser", _tracker.CurrentRecord?.ProcessName);
        Assert.AreEqual(Start.AddSeconds(22), _tracker.CurrentRecord?.StartTime);
        _now = Start.AddSeconds(25);
        _tracker.StopTracking();
        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], Idle, 10, 20);
        AssertSlice(_finalized[1], "fixture-browser", 22, 25);
    }

    private void StartPlayerVisit(Func<string?> playingSource)
    {
        _tracker.ForegroundWindowForTest = (IntPtr)1;
        _tracker.ReadWindowOwnerForTest = _ => (11u, ProcessId);
        _tracker.ReadMediaIdentityForTest = (_, _) => ("Player", null);
        _tracker.RequestMediaManagerForTest = () =>
        {
            var source = playingSource();
            return Task.FromResult(new GlobalSystemMediaTransportControlsSessionManager(
                new MediaSession(source ?? "Player", source != null
                    ? GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                    : GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused)));
        };
        _tracker.ProcessWindowChangeForTest((IntPtr)1, (int)ProcessId, "fixture-player", "Video");
    }

    private void EnterIdle() => Poll(10, 301);

    private void Poll(int seconds, int? idleSeconds)
    {
        _now = Start.AddSeconds(seconds);
        _tick = unchecked(seconds * 1000 - 300_000);
        _input = (idleSeconds.HasValue, unchecked((uint)(_tick - (idleSeconds ?? 0) * 1000)));
        _tracker.PollForTest();
    }

    private static void AssertSlice(UsageSlice slice, string process, int start, int end)
    {
        Assert.AreEqual(process, slice.ProcessName);
        Assert.AreEqual((DateTimeOffset)Start.AddSeconds(start), slice.StartTime);
        Assert.AreEqual((DateTimeOffset)Start.AddSeconds(end), slice.EndTime);
        Assert.AreEqual(TimeSpan.FromSeconds(end - start), slice.Duration);
    }
}
