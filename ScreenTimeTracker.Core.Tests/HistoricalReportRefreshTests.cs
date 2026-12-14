using ScreenTimeTracker.Helpers;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public class HistoricalReportRefreshTests
{
    private static readonly DateTime Today = new(2026, 12, 14);
    private static readonly DateTime Yesterday = Today.AddDays(-1);
    private static readonly DateTime TwoDaysAgo = Today.AddDays(-2);

    [TestMethod]
    public void RecordFinalizedSlice_PausedForResetOrExit_MarksDirtyWithoutImmediateRefresh()
    {
        var state = new HistoricalReportRefreshState();

        bool shouldRefreshNow = state.RecordFinalizedSlice(
            sliceDate: Yesterday,
            selectedStart: Yesterday,
            selectedEnd: Yesterday,
            today: Today,
            dashboardVisible: true,
            canRefreshAfterDrain: false);

        Assert.IsFalse(shouldRefreshNow);
        Assert.IsTrue(state.IsDirty);

        int version = state.CaptureVersion();
        state.MarkClean(version);
        Assert.IsFalse(state.IsDirty);
    }

    [TestMethod]
    public void RecordFinalizedSlice_NormalYesterdayVisit_MarksDirtyAndRequestsImmediateRefresh()
    {
        var state = new HistoricalReportRefreshState();

        bool shouldRefreshNow = state.RecordFinalizedSlice(
            sliceDate: Yesterday,
            selectedStart: Yesterday,
            selectedEnd: Yesterday,
            today: Today,
            dashboardVisible: true,
            canRefreshAfterDrain: true);

        Assert.IsTrue(shouldRefreshNow);
        Assert.IsTrue(state.IsDirty);
    }

    [TestMethod]
    public void RecordFinalizedSlice_PriorDayInsideSelectedRange_MarksDirtyWhenPaused()
    {
        var state = new HistoricalReportRefreshState();

        bool shouldRefreshNow = state.RecordFinalizedSlice(
            sliceDate: Yesterday,
            selectedStart: Today.AddDays(-6),
            selectedEnd: Today,
            today: Today,
            dashboardVisible: true,
            canRefreshAfterDrain: false);

        Assert.IsFalse(shouldRefreshNow);
        Assert.IsTrue(state.IsDirty);
    }

    [TestMethod]
    public void RecordFinalizedSlice_TodayOutOfRangeOrHidden_DoesNotMarkDirty()
    {
        var state = new HistoricalReportRefreshState();

        Assert.IsFalse(state.RecordFinalizedSlice(Today, Yesterday, Today, Today, true, true));
        Assert.IsFalse(state.RecordFinalizedSlice(TwoDaysAgo, Yesterday, Yesterday, Today, true, true));
        Assert.IsFalse(state.RecordFinalizedSlice(Yesterday, TwoDaysAgo, TwoDaysAgo, Today, true, true));
        Assert.IsFalse(state.RecordFinalizedSlice(Yesterday, Yesterday, Yesterday, Today, false, true));
        Assert.IsFalse(state.IsDirty);
    }

    [TestMethod]
    public void MarkClean_NewerSliceFinalizesDuringInFlightRefresh_RemainsDirty()
    {
        var state = new HistoricalReportRefreshState();
        state.RecordFinalizedSlice(Yesterday, Yesterday, Yesterday, Today, true, false);
        int firstVersion = state.CaptureVersion();

        state.RecordFinalizedSlice(Yesterday, Yesterday, Yesterday, Today, true, false);
        state.MarkClean(firstVersion);

        Assert.IsTrue(state.IsDirty);

        int latestVersion = state.CaptureVersion();
        state.MarkClean(latestVersion);
        Assert.IsFalse(state.IsDirty);
    }

    [TestMethod]
    public void MarkClean_StaleCleanVersionFromChartOnlyRefresh_PreservesDirtyFlag()
    {
        var state = new HistoricalReportRefreshState();
        int preRefreshVersion = state.CaptureVersion();
        Assert.IsFalse(state.IsDirty);

        state.RecordFinalizedSlice(Yesterday, Yesterday, Yesterday, Today, true, false);
        state.MarkClean(preRefreshVersion);

        Assert.IsTrue(state.IsDirty);
    }

    [TestMethod]
    public void Reset_SuccessfulResetOrViewInvalidation_ClearsDirtyState()
    {
        var state = new HistoricalReportRefreshState();
        state.RecordFinalizedSlice(Yesterday, Yesterday, Yesterday, Today, true, false);
        Assert.IsTrue(state.IsDirty);

        state.Reset();
        Assert.IsFalse(state.IsDirty);
    }
}
