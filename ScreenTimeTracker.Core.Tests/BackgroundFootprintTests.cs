using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class BackgroundFootprintTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 14, 9, 0, 0, TimeSpan.FromHours(-5));

    [TestMethod]
    public void CheckActiveWindow_UnchangedHwndAndTitle_SkipsProcessAndVersionReads()
    {
        var elapsed = TimeSpan.Zero;
        int processReads = 0;
        int versionReads = 0;
        string activeTitle = "MainWindow.UI.cs - Screeny";

        using var tracker = new WindowTrackingService
        {
            ClockForTest = () => new(BaseTime + elapsed, elapsed, TimeZoneInfo.Utc),
            ReadLastInputForTest = () => (true, 0u),
            TickCountForTest = () => (int)elapsed.TotalMilliseconds,
            ForegroundWindowForTest = (IntPtr)101,
            ReadWindowOwnerForTest = _ => (ThreadId: 7u, ProcessId: 500u),
            ReadWindowTitleBufferForTest = (_, dst) =>
            {
                activeTitle.AsSpan().CopyTo(dst);
                return activeTitle.Length;
            },
            ReadProcessIdentityForTest = pid =>
            {
                processReads++;
                return (1000L, @"C:\Apps\Code.exe");
            },
            ReadDriveTypeForTest = _ => DriveType.Fixed,
            ReadVersionNamesForTest = _ =>
            {
                versionReads++;
                return ("Visual Studio Code", "Code");
            }
        };

        var finalized = new List<UsageSlice>();
        tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
        tracker.StartTracking();

        for (int i = 1; i <= 20; i++)
        {
            elapsed = TimeSpan.FromSeconds(i);
            tracker.CheckActiveWindowForTest();
        }

        Assert.AreEqual(1, processReads, "Steady-state unchanged HWND must not re-query process identity.");
        Assert.AreEqual(1, versionReads, "Steady-state unchanged HWND must not re-read executable version info.");
        Assert.IsEmpty(finalized);
        Assert.AreEqual("Code", tracker.CurrentRecord?.ProcessName);
        Assert.AreEqual("Visual Studio Code", tracker.CurrentRecord?.ApplicationName);
        Assert.AreEqual(TimeSpan.FromSeconds(20), tracker.CurrentRecord?.Duration);

        tracker.StopTracking();
        Assert.HasCount(1, finalized);
        Assert.AreEqual(TimeSpan.FromSeconds(20), finalized[0].Duration);
    }

    [TestMethod]
    public void CheckActiveWindow_TitleChangeOnSameHwnd_SplitsVisitWithoutRequeryingProcess()
    {
        var elapsed = TimeSpan.Zero;
        int processReads = 0;
        int versionReads = 0;
        string activeTitle = "Tab One";

        using var tracker = new WindowTrackingService
        {
            ClockForTest = () => new(BaseTime + elapsed, elapsed, TimeZoneInfo.Utc),
            ForegroundWindowForTest = (IntPtr)202,
            ReadWindowOwnerForTest = _ => (ThreadId: 9u, ProcessId: 600u),
            ReadWindowTitleBufferForTest = (_, dst) =>
            {
                activeTitle.AsSpan().CopyTo(dst);
                return activeTitle.Length;
            },
            ReadProcessIdentityForTest = _ =>
            {
                processReads++;
                return (2000L, @"C:\Apps\msedge.exe");
            },
            ReadDriveTypeForTest = _ => DriveType.Fixed,
            ReadVersionNamesForTest = _ =>
            {
                versionReads++;
                return ("Microsoft Edge", "Edge");
            }
        };

        var finalized = new List<UsageSlice>();
        tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
        tracker.StartTracking();

        elapsed = TimeSpan.FromSeconds(10);
        activeTitle = "Tab Two";
        tracker.CheckActiveWindowForTest();

        elapsed = TimeSpan.FromSeconds(25);
        tracker.StopTracking();

        Assert.AreEqual(1, processReads, "Title change on same active HWND/TID/PID should reuse cached process identity.");
        Assert.AreEqual(1, versionReads);
        Assert.HasCount(2, finalized);
        Assert.AreEqual("Tab One", finalized[0].WindowTitle);
        Assert.AreEqual(TimeSpan.FromSeconds(10), finalized[0].Duration);
        Assert.AreEqual("Tab Two", finalized[1].WindowTitle);
        Assert.AreEqual("Microsoft Edge", finalized[1].ApplicationName);
        Assert.AreEqual(TimeSpan.FromSeconds(15), finalized[1].Duration);
    }

    [TestMethod]
    public void CheckActiveWindow_SameHwndDifferentPid_InvalidatesFastPathAndResolvesNewProcess()
    {
        var elapsed = TimeSpan.Zero;
        (uint ThreadId, uint ProcessId) owner = (10u, 100u);
        string title = "Document";

        using var tracker = new WindowTrackingService
        {
            ClockForTest = () => new(BaseTime + elapsed, elapsed, TimeZoneInfo.Utc),
            ForegroundWindowForTest = (IntPtr)55,
            ReadWindowOwnerForTest = _ => owner,
            ReadWindowTitleForTest = _ => title,
            ReadProcessIdentityForTest = pid => pid == 100
                ? (1001L, @"C:\Apps\Code.exe")
                : (2002L, @"C:\Apps\notepad.exe"),
            ReadDriveTypeForTest = _ => DriveType.Fixed,
            ReadVersionNamesForTest = path => path.EndsWith("Code.exe", StringComparison.OrdinalIgnoreCase)
                ? ("Visual Studio Code", null)
                : ("Notepad", null)
        };

        var finalized = new List<UsageSlice>();
        tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
        tracker.StartTracking();

        elapsed = TimeSpan.FromSeconds(12);
        owner = (20u, 200u);
        tracker.CheckActiveWindowForTest();

        elapsed = TimeSpan.FromSeconds(20);
        tracker.StopTracking();

        Assert.HasCount(2, finalized);
        Assert.AreEqual("Code", finalized[0].ProcessName);
        Assert.AreEqual("Visual Studio Code", finalized[0].ApplicationName);
        Assert.AreEqual("notepad", finalized[1].ProcessName);
        Assert.AreEqual("Notepad", finalized[1].ApplicationName);
    }

    [TestMethod]
    public void CheckActiveWindow_RecycledPidWithNewCreationTime_InvalidatesPidCache()
    {
        var elapsed = TimeSpan.Zero;
        IntPtr currentHwnd = (IntPtr)1;
        var owners = new Dictionary<IntPtr, (uint ThreadId, uint ProcessId)>
        {
            [(IntPtr)1] = (11u, 500u),
            [(IntPtr)2] = (22u, 600u),
            [(IntPtr)3] = (33u, 500u)
        };
        var pidIdentities = new Dictionary<int, (long CreationTime, string? ExecutablePath)>
        {
            [500] = (1000L, @"C:\Apps\Code.exe"),
            [600] = (2000L, @"C:\Apps\msedge.exe")
        };
        int versionReads = 0;

        using var tracker = new WindowTrackingService
        {
            ClockForTest = () => new(BaseTime + elapsed, elapsed, TimeZoneInfo.Utc),
            ReadWindowOwnerForTest = h => owners[h],
            ReadWindowTitleForTest = h => $"Win-{h}",
            ReadProcessIdentityForTest = pid => pidIdentities[pid],
            ReadDriveTypeForTest = _ => DriveType.Fixed,
            ReadVersionNamesForTest = path =>
            {
                versionReads++;
                return path switch
                {
                    @"C:\Apps\Code.exe" => ("Visual Studio Code", null),
                    @"C:\Apps\msedge.exe" => ("Microsoft Edge", null),
                    @"C:\Apps\notepad.exe" => ("Notepad", null),
                    _ => (null, null)
                };
            }
        };

        var finalized = new List<UsageSlice>();
        tracker.UsageSliceFinalized += (_, slice) => finalized.Add(slice);
        tracker.ForegroundWindowForTest = currentHwnd;
        tracker.StartTracking();

        // Switch to Edge, then back to Code (hits PID cache, no extra version read)
        elapsed = TimeSpan.FromSeconds(5);
        tracker.ForegroundWindowForTest = (IntPtr)2;
        tracker.CheckActiveWindowForTest();

        elapsed = TimeSpan.FromSeconds(10);
        tracker.ForegroundWindowForTest = (IntPtr)1;
        tracker.CheckActiveWindowForTest();
        Assert.AreEqual(2, versionReads);

        // Switch away to Edge, then recycle PID 500 with a newer CreationTime and new exe
        elapsed = TimeSpan.FromSeconds(15);
        tracker.ForegroundWindowForTest = (IntPtr)2;
        tracker.CheckActiveWindowForTest();

        pidIdentities[500] = (9999L, @"C:\Apps\notepad.exe");
        elapsed = TimeSpan.FromSeconds(20);
        tracker.ForegroundWindowForTest = (IntPtr)3;
        tracker.CheckActiveWindowForTest();

        elapsed = TimeSpan.FromSeconds(30);
        tracker.StopTracking();

        Assert.AreEqual(3, versionReads, "Recycled PID with new creation time must invalidate cached identity.");
        Assert.HasCount(5, finalized);
        Assert.AreEqual("Code", finalized[0].ProcessName);
        Assert.AreEqual("msedge", finalized[1].ProcessName);
        Assert.AreEqual("Code", finalized[2].ProcessName);
        Assert.AreEqual("msedge", finalized[3].ProcessName);
        Assert.AreEqual("notepad", finalized[4].ProcessName);
        Assert.AreEqual("Notepad", finalized[4].ApplicationName);
    }

    [TestMethod]
    public void CheckActiveWindow_NewPidSameExecutable_ReusesExecutableMetadataCache()
    {
        var elapsed = TimeSpan.Zero;
        int versionReads = 0;
        uint activePid = 500;
        IntPtr activeHwnd = (IntPtr)1;

        using var tracker = new WindowTrackingService
        {
            ClockForTest = () => new(BaseTime + elapsed, elapsed, TimeZoneInfo.Utc),
            ReadWindowOwnerForTest = _ => (activePid, activePid),
            ReadWindowTitleForTest = _ => "Editor",
            ReadProcessIdentityForTest = pid => (pid * 100L, @"C:\Apps\Code.exe"),
            ReadDriveTypeForTest = _ => DriveType.Fixed,
            ReadVersionNamesForTest = _ =>
            {
                versionReads++;
                return ("Visual Studio Code", null);
            }
        };

        tracker.ForegroundWindowForTest = activeHwnd;
        tracker.StartTracking();

        elapsed = TimeSpan.FromSeconds(5);
        activeHwnd = (IntPtr)2;
        activePid = 501;
        tracker.ForegroundWindowForTest = activeHwnd;
        tracker.CheckActiveWindowForTest();

        Assert.AreEqual(1, versionReads, "New PID for the same executable path should reuse cached version metadata.");
        Assert.AreEqual("Visual Studio Code", tracker.CurrentRecord?.ApplicationName);
        tracker.StopTracking();
    }

    [TestMethod]
    public void CheckActiveWindow_ManyDistinctProcesses_BoundsPidAndExeCaches()
    {
        var elapsed = TimeSpan.Zero;
        int current = 1;

        using var tracker = new WindowTrackingService
        {
            ClockForTest = () => new(BaseTime + elapsed, elapsed, TimeZoneInfo.Utc),
            ReadWindowOwnerForTest = _ => ((uint)current, (uint)current),
            ReadWindowTitleForTest = _ => "Window",
            ReadProcessIdentityForTest = pid => (pid * 10L, $@"C:\Apps\App{pid}.exe"),
            ReadDriveTypeForTest = _ => DriveType.Fixed,
            ReadVersionNamesForTest = path => (Path.GetFileNameWithoutExtension(path), null)
        };

        tracker.ForegroundWindowForTest = (IntPtr)1;
        tracker.StartTracking();

        for (int i = 2; i <= 200; i++)
        {
            current = i;
            elapsed = TimeSpan.FromSeconds(i);
            tracker.ForegroundWindowForTest = (IntPtr)i;
            tracker.CheckActiveWindowForTest();
        }

        Assert.IsLessThanOrEqualTo(64, tracker.PidCacheCountForTest, "PID cache must remain bounded.");
        Assert.IsLessThanOrEqualTo(128, tracker.ExeCacheCountForTest, "Executable metadata cache must remain bounded.");
        tracker.StopTracking();
    }

    [TestMethod]
    public void CheckActiveWindow_NetworkDriveExecutable_SkipsVersionRead()
    {
        int versionReads = 0;
        using var tracker = new WindowTrackingService
        {
            ClockForTest = () => new(BaseTime, TimeSpan.Zero, TimeZoneInfo.Utc),
            ForegroundWindowForTest = (IntPtr)1,
            ReadWindowOwnerForTest = _ => (1u, 42u),
            ReadWindowTitleForTest = _ => "Remote",
            ReadProcessIdentityForTest = _ => (1000L, @"Z:\Share\RemoteTool (x64).exe"),
            ReadDriveTypeForTest = _ => DriveType.Network,
            ReadVersionNamesForTest = _ =>
            {
                versionReads++;
                return ("ShouldNotRead", null);
            }
        };

        tracker.StartTracking();
        Assert.AreEqual(0, versionReads);
        Assert.AreEqual("RemoteTool", tracker.CurrentRecord?.ProcessName);
        Assert.AreEqual("RemoteTool", tracker.CurrentRecord?.ApplicationName);
        tracker.StopTracking();
    }

    [TestMethod]
    public void ConvertTimeFast_AcrossDstTransitionsAndOddOffsets_MatchesTimeZoneInfoExactly()
    {
        var zones = new[]
        {
            TimeZoneInfo.Utc,
            TimeZoneInfo.FindSystemTimeZoneById("America/New_York"),
            TimeZoneInfo.FindSystemTimeZoneById("America/Havana"),
            TimeZoneInfo.FindSystemTimeZoneById("Pacific/Chatham"),
            TimeZoneInfo.FindSystemTimeZoneById("Australia/Lord_Howe"),
            TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"),
        };

        var anchors = new[]
        {
            new DateTimeOffset(2026, 3, 8, 4, 0, 0, TimeSpan.Zero),   // US/Havana spring forward
            new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero),  // US fall back
            new DateTimeOffset(2026, 4, 4, 13, 0, 0, TimeSpan.Zero),  // Southern hemisphere fall back
            new DateTimeOffset(2026, 10, 3, 13, 0, 0, TimeSpan.Zero), // Southern hemisphere spring forward
        };

        foreach (var zone in zones)
        {
            foreach (var anchor in anchors)
            {
                for (int mins = -120; mins <= 360; mins += 15)
                {
                    var sample = anchor.AddMinutes(mins);
                    var expected = TimeZoneInfo.ConvertTime(sample, zone);
                    var actual = WindowTrackingService.ConvertTimeFast(sample, zone);
                    Assert.AreEqual(expected.Ticks, actual.Ticks, $"Ticks mismatch for {zone.Id} at {sample:o}");
                    Assert.AreEqual(expected.Offset, actual.Offset, $"Offset mismatch for {zone.Id} at {sample:o}");
                }
            }
        }
    }

    [TestMethod]
    public void DashboardLiveUpdateGate_HiddenInTray_IgnoresAllUpdatesAndRecoversOnShow()
    {
        var today = new DateTime(2026, 12, 14);
        var yesterday = today.AddDays(-1);
        var gate = new DashboardLiveUpdateGate();
        gate.SetViewScope(today, null);

        // Hidden by default: zero wakeups, zero dirty marks
        Assert.IsFalse(gate.IsDashboardVisible);
        for (int i = 0; i < 100; i++)
        {
            var action = gate.ClassifyLiveUpdate(today, "Code", today, isFinalized: i % 10 == 0, out bool inc);
            Assert.AreEqual(LiveUpdateAction.Ignore, action);
            Assert.IsFalse(inc);
            Assert.IsFalse(gate.IsChartDirty);
        }

        // Show on Today (single-day): marks chart dirty without enqueueing UI dispatcher work
        Assert.IsTrue(gate.SetVisible(true));
        Assert.AreEqual(LiveUpdateAction.MarkChartDirty,
            gate.ClassifyLiveUpdate(today, "Code", today, isFinalized: false, out bool incOpen));
        Assert.IsFalse(incOpen);
        Assert.IsTrue(gate.IsChartDirty);

        // Finalized visit increments finalized revision while still avoiding UI enqueue on single-day
        Assert.AreEqual(LiveUpdateAction.MarkChartDirty,
            gate.ClassifyLiveUpdate(today, "Code", today, isFinalized: true, out bool incFinal));
        Assert.IsTrue(incFinal);

        // Ignored process is skipped without marking dirty
        gate.ClearChartDirty();
        Assert.AreEqual(LiveUpdateAction.Ignore,
            gate.ClassifyLiveUpdate(today, "dwm", today, isFinalized: false, out _));
        Assert.IsFalse(gate.IsChartDirty);

        // Past single day does not wake UI
        gate.SetViewScope(yesterday, null);
        Assert.AreEqual(LiveUpdateAction.Ignore,
            gate.ClassifyLiveUpdate(today, "Code", today, isFinalized: false, out _));

        // Date range including Today enqueues live row update
        gate.SetViewScope(yesterday, today);
        Assert.AreEqual(LiveUpdateAction.EnqueueLiveRow,
            gate.ClassifyLiveUpdate(today, "Code", today, isFinalized: false, out _));

        // Hide to tray again: clears dirty flag and suppresses all wakeups
        Assert.IsTrue(gate.SetVisible(false));
        Assert.IsFalse(gate.IsChartDirty);
        Assert.AreEqual(LiveUpdateAction.Ignore,
            gate.ClassifyLiveUpdate(today, "Code", today, isFinalized: true, out bool incHidden));
        Assert.IsFalse(incHidden);

        // Re-show recovers live updates cleanly
        Assert.IsTrue(gate.SetVisible(true));
        Assert.AreEqual(LiveUpdateAction.EnqueueLiveRow,
            gate.ClassifyLiveUpdate(today, "Code", today, isFinalized: false, out _));
    }

    [TestMethod]
    public void BoundedIconCache_ExceedsCapacity_EvictsLeastRecentlyUsedAndStaysBounded()
    {
        var cache = new BoundedIconCache<string>(capacity: 4);
        cache.Set("a", "icon-a");
        cache.Set("b", "icon-b");
        cache.Set("c", "icon-c");
        cache.Set("d", "icon-d");

        // Touch "a" so "b" becomes LRU
        Assert.IsTrue(cache.TryGet("a", out var hitA));
        Assert.AreEqual("icon-a", hitA);

        cache.Set("e", "icon-e");
        Assert.AreEqual(4, cache.Count);
        Assert.IsFalse(cache.TryGet("b", out _), "Least recently used entry must be evicted.");
        Assert.IsTrue(cache.TryGet("a", out _), "Recently touched entry must stay cached.");

        for (int i = 0; i < 200; i++)
            cache.Set($"app-{i}", $"icon-{i}");
        Assert.AreEqual(4, cache.Count, "Icon cache must never exceed configured capacity.");
    }

    [TestMethod]
    public void BoundedIconCache_NegativeCache_DeduplicatesMissesUntilTtlOrNewLiveTarget()
    {
        var cache = new BoundedIconCache<string>(capacity: 8, negativeCapacity: 4, negativeTtlMs: 30_000);
        long t = 1_000;

        cache.RecordMiss("oldapp", IntPtr.Zero, 0, t);
        Assert.IsTrue(cache.IsNegativelyCached("oldapp", IntPtr.Zero, 0, t + 10_000));

        // New live window/PID bypasses negative cache immediately
        Assert.IsFalse(cache.IsNegativelyCached("oldapp", (IntPtr)42, 700, t + 10_000));

        // Re-record miss for that live target, then verify TTL expiration
        cache.RecordMiss("oldapp", (IntPtr)42, 700, t + 10_000);
        Assert.IsTrue(cache.IsNegativelyCached("oldapp", (IntPtr)42, 700, t + 20_000));
        Assert.IsFalse(cache.IsNegativelyCached("oldapp", (IntPtr)42, 700, t + 40_000));

        cache.RecordMiss("samewindow", (IntPtr)42, 700, t);
        Assert.IsFalse(cache.IsNegativelyCached("samewindow", (IntPtr)42, 701, t + 1),
            "A new PID behind the same window must bypass the negative cache.");

        // Negative cache remains bounded
        for (int i = 0; i < 20; i++)
            cache.RecordMiss($"miss-{i}", IntPtr.Zero, 0, t + 50_000 + i);
        Assert.IsLessThanOrEqualTo(4, cache.NegativeCount);

        cache.PurgeExpiredMisses(t + 100_000);
        Assert.AreEqual(0, cache.NegativeCount);
    }

    [TestMethod]
    [DataRow(16, 16, null, null)]
    [DataRow(32, 32, null, null)]
    [DataRow(48, 48, null, null)]
    [DataRow(64, 64, null, null)]
    [DataRow(128, 128, 64, null)]
    [DataRow(256, 256, 64, null)]
    [DataRow(256, 128, 64, null)]
    [DataRow(128, 256, null, 64)]
    public void BoundedIconCache_CalculateDecodeDimensions_CapsLargeIconsAndNeverUpscalesSmall(
        int width, int height, int? expectedDecodeWidth, int? expectedDecodeHeight)
    {
        var (actualW, actualH) = BoundedIconCache<string>.CalculateDecodeDimensions(width, height);
        Assert.AreEqual(expectedDecodeWidth, actualW);
        Assert.AreEqual(expectedDecodeHeight, actualH);
    }
}
