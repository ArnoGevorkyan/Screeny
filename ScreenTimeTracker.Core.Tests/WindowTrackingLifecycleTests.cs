using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class WindowTrackingLifecycleTests
{
    private static readonly DateTime Start = new(2026, 5, 20, 9, 0, 0);
    private readonly List<UsageSlice> _finalized = new();
    private WindowTrackingService _tracker = null!;
    private DateTime _now = Start;

    [TestInitialize]
    public void StartTracker()
    {
        _tracker = new WindowTrackingService { ClockForTest = () => new(_now, _now - Start) };
        _tracker.UsageSliceFinalized += (_, slice) => _finalized.Add(slice);
        _tracker.StartTracking();
        Assert.IsEmpty(_tracker.GetRecords());
    }

    [TestCleanup]
    public void DisposeTracker() => _tracker.Dispose();

    [TestMethod]
    public void StopTracking_ResumeAndStopAgain_FinalizesEachActivePeriodOnce()
    {
        ObserveWindow(1, "fixture-editor");
        Assert.IsEmpty(_finalized);

        var suspended = Start.AddSeconds(8);
        _now = suspended;
        _tracker.StopTracking();
        _tracker.StopTracking();
        Assert.IsFalse(_tracker.IsTracking);
        Assert.HasCount(1, _finalized);

        var resumed = suspended.AddMinutes(30);
        _now = resumed;
        ObserveWindow(1, "fixture-editor");
        _tracker.ApplyIdleStateForTest(true);
        Assert.IsEmpty(_tracker.GetRecords());
        Assert.HasCount(1, _finalized);

        _tracker.StartTracking();
        Assert.IsTrue(_tracker.IsTracking);
        ObserveWindow(1, "fixture-editor");
        Assert.HasCount(1, _finalized);

        var exited = resumed.AddSeconds(6);
        _now = exited;
        _tracker.StopTracking();
        _tracker.StopTracking();
        Assert.IsEmpty(_tracker.GetRecords());
        _tracker.Dispose();

        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], "fixture-editor", Start, suspended);
        AssertSlice(_finalized[1], "fixture-editor", resumed, exited);
    }

    [TestMethod]
    public void ProcessWindowChange_RepeatedWindowThenSwitch_FinalizesOnlyThePreviousVisit()
    {
        ObserveWindow(1, "fixture-editor");
        _now = Start.AddSeconds(2);
        ObserveWindow(1, "fixture-editor");
        Assert.IsEmpty(_finalized);

        var switched = Start.AddSeconds(5);
        _now = switched;
        ObserveWindow(2, "fixture-browser");
        Assert.HasCount(1, _finalized);
        Assert.AreEqual("fixture-browser", _tracker.CurrentRecord?.ProcessName);
        Assert.IsNull(_tracker.CurrentRecord?.EndTime);

        _now = switched.AddSeconds(3);
        _tracker.StopTracking();

        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], "fixture-editor", Start, switched);
        AssertSlice(_finalized[1], "fixture-browser", switched, _now);
    }

    [TestMethod]
    [DataRow(-120)]
    [DataRow(120)]
    [DataRow(90_000)]
    public void ProcessWindowChange_AfterClockStep_PublishesRealElapsedUsage(int clockStepSeconds)
    {
        var elapsed = TimeSpan.Zero;
        _tracker.ClockForTest = () => new(_now, elapsed);
        ObserveWindow(1, "fixture-editor");
        _now = Start.AddSeconds(4);
        elapsed = TimeSpan.FromSeconds(4);
        ObserveWindow(1, "fixture-editor");

        _now = Start.AddSeconds(6 + clockStepSeconds);
        elapsed = TimeSpan.FromSeconds(6);
        ObserveWindow(1, "fixture-editor");
        Assert.AreEqual(elapsed, _tracker.CurrentRecord?.Duration);
        Assert.IsEmpty(_finalized);

        var switched = Start.AddSeconds(7 + clockStepSeconds);
        _now = switched;
        elapsed = TimeSpan.FromSeconds(7);
        ObserveWindow(2, "fixture-browser");

        Assert.HasCount(1, _finalized);
        AssertSlice(_finalized[0], "fixture-editor", Start, Start.AddSeconds(7));

        _now = switched.AddSeconds(4);
        elapsed = TimeSpan.FromSeconds(11);
        _tracker.StopTracking();

        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[1], "fixture-browser", switched, _now);
    }

    [TestMethod]
    public void ProcessWindowChange_WhenClocksDifferByMilliseconds_AdjacentVisitsShareABoundary()
    {
        var elapsed = TimeSpan.Zero;
        _tracker.ClockForTest = () => new(_now, elapsed);
        ObserveWindow(1, "fixture-editor");

        _now = Start.AddMilliseconds(6995);
        elapsed = TimeSpan.FromSeconds(7);
        ObserveWindow(2, "fixture-browser");

        _now = _now.AddSeconds(4);
        elapsed += TimeSpan.FromSeconds(4);
        _tracker.StopTracking();

        Assert.HasCount(2, _finalized);
        AssertSlice(_finalized[0], "fixture-editor", Start, Start.AddSeconds(7));
        AssertSlice(_finalized[1], "fixture-browser", Start.AddSeconds(7), Start.AddSeconds(11));
    }

    [TestMethod]
    public void ApplyIdleState_IdleThenActive_FinalizesIdleWithoutCountingForegroundWhileIdle()
    {
        ObserveWindow(1, "fixture-editor");
        var idleSince = Start.AddSeconds(301);
        _now = idleSince;
        _tracker.ApplyIdleStateForTest(true);
        Assert.HasCount(1, _finalized);

        _now = idleSince.AddSeconds(5);
        ObserveWindow(2, "fixture-browser");
        _tracker.ApplyIdleStateForTest(true);
        Assert.HasCount(1, _finalized);
        Assert.AreEqual("Idle / Away", _tracker.GetRecords().Single().ProcessName);

        var awake = idleSince.AddSeconds(20);
        _now = awake;
        Assert.IsTrue(_tracker.ApplyIdleStateForTest(false));
        Assert.IsEmpty(_tracker.GetRecords());
        ObserveWindow(2, "fixture-browser");
        Assert.HasCount(2, _finalized);

        _now = awake.AddSeconds(3);
        _tracker.StopTracking();

        Assert.HasCount(3, _finalized);
        AssertSlice(_finalized[0], "fixture-editor", Start, idleSince);
        AssertSlice(_finalized[1], "Idle / Away", idleSince, awake);
        AssertSlice(_finalized[2], "fixture-browser", awake, _now);
    }

    [TestMethod]
    public void StopTracking_WhileIdle_FinalizesIdleOnceAndClearsIt()
    {
        _tracker.ApplyIdleStateForTest(true);
        Assert.IsEmpty(_finalized);

        _now = Start.AddSeconds(10);
        _tracker.StopTracking();
        _tracker.StopTracking();

        Assert.IsEmpty(_tracker.GetRecords());
        Assert.HasCount(1, _finalized);
        AssertSlice(_finalized[0], "Idle / Away", Start, _now);
    }

    [TestMethod]
    public void Dispose_WhileIdleWithoutStopTracking_ClearsIdleLiveState()
    {
        ObserveWindow(1, "fixture-editor");
        _now = Start.AddSeconds(301);
        _tracker.ApplyIdleStateForTest(true);
        Assert.AreEqual(AppUsageRecord.IdleProcessName, _tracker.GetRecords().Single().ProcessName);
        Assert.IsNotNull(_tracker.CaptureLiveVisit(Start.Date));

        _tracker.Dispose();

        Assert.IsFalse(_tracker.IsTracking);
        Assert.IsEmpty(_tracker.GetRecords());
        Assert.IsNull(_tracker.CaptureLiveVisit(Start.Date));
        Assert.HasCount(1, _finalized);
    }

    [TestMethod]
    public void StopTracking_AfterLongUnobservedGap_StopsAtLastObservation()
    {
        ObserveWindow(1, "fixture-editor");
        var lastObserved = Start.AddSeconds(7);
        _now = lastObserved;
        ObserveWindow(1, "fixture-editor");

        _now = lastObserved.AddHours(25);
        _tracker.StopTracking();

        Assert.HasCount(1, _finalized);
        AssertSlice(_finalized[0], "fixture-editor", Start, lastObserved);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public void StopTracking_AtOrBeforeVisitStart_DoesNotPublishSlice(int elapsedSeconds)
    {
        ObserveWindow(1, "fixture-editor");
        _now = Start.AddSeconds(elapsedSeconds);
        _tracker.StopTracking();

        Assert.IsEmpty(_finalized);
        Assert.IsEmpty(_tracker.GetRecords());
    }

    [TestMethod]
    public void StopTracking_AfterTimeZoneChange_EmitsEndedUsageRecordUpdatedWithoutDuplicateSlice()
    {
        var est = TimeZoneInfo.CreateCustomTimeZone("Test-05", TimeSpan.FromHours(-5), "Test-05", "Test-05");
        var edt = TimeZoneInfo.CreateCustomTimeZone("Test-04", TimeSpan.FromHours(-4), "Test-04", "Test-04");
        var zone = est;
        var wall = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.FromHours(-5));
        var monotonic = TimeSpan.Zero;
        _tracker.ClockForTest = () => new(wall, monotonic, zone);

        var updates = new List<AppUsageRecord>();
        _tracker.UsageRecordUpdated += (_, record) => updates.Add(record);

        ObserveWindow(1, "fixture-editor");
        updates.Clear();

        monotonic = TimeSpan.FromSeconds(15);
        zone = edt;
        wall = TimeZoneInfo.ConvertTime(wall + monotonic, edt);
        _tracker.StopTracking();

        Assert.HasCount(1, _finalized);
        Assert.AreEqual(TimeSpan.FromSeconds(15), _finalized[0].Duration);
        Assert.HasCount(1, updates);
        Assert.AreEqual("fixture-editor", updates[0].ProcessName);
        Assert.AreEqual(new DateTime(2026, 12, 10, 10, 0, 0), updates[0].StartTime);
        Assert.AreEqual(new DateTime(2026, 12, 10, 10, 0, 15), updates[0].EndTime);
        Assert.AreEqual(TimeSpan.FromSeconds(15), updates[0].Duration);
        Assert.IsFalse(updates[0].IsFocused);
        Assert.AreEqual(_finalized[0], updates[0].FinalizedForReport);
    }

    [TestMethod]
    public void StopTracking_AtExactMidnight_EmitsEndedUsageRecordUpdatedWithoutDuplicateSlice()
    {
        var wall = new DateTimeOffset(2026, 12, 10, 23, 59, 45, TimeSpan.Zero);
        var monotonic = TimeSpan.Zero;
        _tracker.ClockForTest = () => new(wall, monotonic, TimeZoneInfo.Utc);

        var updates = new List<AppUsageRecord>();
        _tracker.UsageRecordUpdated += (_, record) => updates.Add(record);

        ObserveWindow(1, "fixture-editor");
        updates.Clear();

        monotonic = TimeSpan.FromSeconds(15);
        wall = wall + monotonic;
        _tracker.StopTracking();

        Assert.HasCount(1, _finalized);
        Assert.AreEqual(TimeSpan.FromSeconds(15), _finalized[0].Duration);
        Assert.HasCount(1, updates);
        Assert.AreEqual("fixture-editor", updates[0].ProcessName);
        Assert.AreEqual(new DateTime(2026, 12, 10, 23, 59, 45), updates[0].StartTime);
        Assert.AreEqual(new DateTime(2026, 12, 11, 0, 0, 0), updates[0].EndTime);
        Assert.AreEqual(new DateTime(2026, 12, 10), updates[0].Date);
        Assert.AreEqual(TimeSpan.FromSeconds(15), updates[0].Duration);
        Assert.IsFalse(updates[0].IsFocused);
        Assert.AreEqual(_finalized[0], updates[0].FinalizedForReport);
    }

    [TestMethod]
    public void StopTracking_AtExactMidnightWithTimeZoneChange_EmitsEndedUsageRecordUpdatedForFinalizedDay()
    {
        var est = TimeZoneInfo.CreateCustomTimeZone("Test-05", TimeSpan.FromHours(-5), "Test-05", "Test-05");
        var edt = TimeZoneInfo.CreateCustomTimeZone("Test-04", TimeSpan.FromHours(-4), "Test-04", "Test-04");
        var zone = est;
        var wall = new DateTimeOffset(2026, 12, 10, 23, 59, 45, TimeSpan.FromHours(-5));
        var monotonic = TimeSpan.Zero;
        _tracker.ClockForTest = () => new(wall, monotonic, zone);

        var updates = new List<AppUsageRecord>();
        _tracker.UsageRecordUpdated += (_, record) => updates.Add(record);

        ObserveWindow(1, "fixture-editor");
        updates.Clear();

        monotonic = TimeSpan.FromSeconds(15);
        zone = edt;
        wall = TimeZoneInfo.ConvertTime(wall + monotonic, edt);
        _tracker.StopTracking();

        Assert.HasCount(1, _finalized);
        Assert.AreEqual(TimeSpan.FromSeconds(15), _finalized[0].Duration);
        Assert.HasCount(1, updates);
        Assert.AreEqual(new DateTime(2026, 12, 10, 23, 59, 45), updates[0].StartTime);
        Assert.AreEqual(new DateTime(2026, 12, 11, 0, 0, 0), updates[0].EndTime);
        Assert.AreEqual(TimeSpan.FromSeconds(15), updates[0].Duration);
        Assert.IsFalse(updates[0].IsFocused);
        Assert.AreEqual(_finalized[0], updates[0].FinalizedForReport);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(7)]
    public void StopTracking_AfterUnobservedGap_EmitsEndedUsageRecordUpdated(int observedSeconds)
    {
        var updates = new List<AppUsageRecord>();
        _tracker.UsageRecordUpdated += (_, record) => updates.Add(record);

        ObserveWindow(1, "fixture-editor");
        if (observedSeconds > 0)
        {
            _now = Start.AddSeconds(observedSeconds);
            ObserveWindow(1, "fixture-editor");
        }
        updates.Clear();

        _now = Start.AddSeconds(observedSeconds).AddHours(25);
        _tracker.StopTracking();

        Assert.HasCount(1, updates);
        Assert.AreEqual(Start, updates[0].StartTime);
        Assert.AreEqual(Start.AddSeconds(observedSeconds), updates[0].EndTime);
        Assert.AreEqual(TimeSpan.FromSeconds(observedSeconds), updates[0].Duration);
        Assert.IsFalse(updates[0].IsFocused);
        if (observedSeconds > 0)
        {
            Assert.HasCount(1, _finalized);
            Assert.AreEqual(_finalized[0], updates[0].FinalizedForReport);
        }
        else
        {
            Assert.IsEmpty(_finalized);
            Assert.IsNull(updates[0].FinalizedForReport);
        }
    }

    private void ObserveWindow(int handle, string processName) =>
        _tracker.ProcessWindowChangeForTest((IntPtr)handle, 0, processName, "Fixture document");

    private static void AssertSlice(UsageSlice slice, string processName, DateTime start, DateTime end)
    {
        Assert.AreEqual(processName, slice.ProcessName);
        Assert.AreEqual(start, slice.StartTime);
        Assert.AreEqual(end, slice.EndTime);
        Assert.AreEqual(start.Date, slice.Date);
        Assert.AreEqual(end - start, slice.Duration);
        Assert.IsTrue(slice.Duration > TimeSpan.Zero && slice.Duration <= TimeSpan.FromHours(24));
    }
}
