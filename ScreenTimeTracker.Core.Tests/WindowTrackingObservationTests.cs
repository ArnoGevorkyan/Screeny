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
    private (bool Success, uint Tick) _input;

    [TestInitialize]
    public void StartTracker()
    {
        _tracker = new WindowTrackingService
        {
            ClockForTest = () => new(_now, _now - Start),
            ReadLastInputForTest = () => _input
        };
        _tracker.UsageSliceFinalized += (_, slice) => _finalized.Add(slice);
        _tracker.StartTracking();
    }

    [TestCleanup]
    public void DisposeTracker() => _tracker.Dispose();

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

        Poll(301, 301);
        Poll(3600, 3600);
        _tracker.StopTracking();

        using var foreground = Process.GetCurrentProcess();
        if (!expectIdle)
        {
            AssertSlice(_finalized.Single(), foreground.ProcessName, 0, 3600);
        }
        else
        {
            Assert.HasCount(2, _finalized);
            AssertSlice(_finalized[0], foreground.ProcessName, 0, 301);
            AssertSlice(_finalized[1], Idle, 301, 3600);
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

    private void EnterIdle() => Poll(10, 301);

    private void Poll(int seconds, int? idleSeconds)
    {
        _now = Start.AddSeconds(seconds);
        _input = (idleSeconds.HasValue, unchecked((uint)(Environment.TickCount - (idleSeconds ?? 0) * 1000)));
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
