using ScreenTimeTracker.Helpers;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public class ReportRefreshPlanTests
{
    [TestMethod]
    public void Create_FirstRangeLoad_ReadsRowsWithoutTheLiveVisit()
    {
        var plan = Plan(firstLoad: true, reportLoaded: false, isRange: true, showAppTotals: false, rangeVisitsLoaded: false);

        Assert.IsTrue(plan.Rows);
        Assert.IsTrue(plan.ReadRangeRows);
        Assert.IsFalse(plan.IncludeLive);
    }

    [TestMethod]
    public void Create_ShownAgainAfterTray_RereadsRowsWithTheLiveVisit()
    {
        var plan = Plan(firstLoad: false, reportLoaded: false, isRange: true, showAppTotals: true);

        Assert.IsTrue(plan.Rows);
        Assert.IsTrue(plan.IncludeLive);
        Assert.IsTrue(plan.UseEvidence);
        Assert.IsFalse(plan.ReadRangeRows);
    }

    [TestMethod]
    public void Create_DirtyHistoricalDay_ReadsRowsAndReconciles()
    {
        var plan = Plan(historyDirty: true);

        Assert.IsTrue(plan.Rows);
        Assert.IsTrue(plan.Reconcile);
        Assert.IsTrue(plan.UseEvidence);
    }

    [TestMethod]
    public void Create_CleanHistoricalDayChartTick_ReadsOnlyTheReport()
    {
        var plan = Plan();

        Assert.AreEqual(new ReportRefreshPlan(false, false, true, false, false), plan);
    }

    [TestMethod]
    public void Create_IndividualVisitsNotLoaded_ReadsRangeRowsOnce()
    {
        Assert.IsTrue(Plan(isRange: true, showAppTotals: false, rangeVisitsLoaded: false).ReadRangeRows);
        Assert.IsFalse(Plan(isRange: true, showAppTotals: false, rangeVisitsLoaded: true).ReadRangeRows);
    }

    [TestMethod]
    public void Create_RefusedSliceInLoadedIndividualVisits_ReconcilesRangeRowsWithoutForcingThem()
    {
        var plan = Plan(isRange: true, showAppTotals: false, rangeVisitsLoaded: true, hasRefused: true);

        Assert.IsFalse(plan.Rows);
        Assert.IsTrue(plan.Reconcile);
        Assert.IsTrue(plan.ReadRangeRows);
    }

    [TestMethod]
    public void Create_EveryInput_MatchesTheRefreshPathItReplaces()
    {
        for (int bits = 0; bits < 1 << 9; bits++)
        {
            bool Bit(int index) => (bits & (1 << index)) != 0;
            bool firstLoad = Bit(0), reportLoaded = Bit(1), isRange = Bit(2), showAppTotals = isRange && Bit(3);
            bool rangeVisitsLoaded = Bit(4), todayOnly = !isRange && Bit(5), historyDirty = Bit(6);
            bool hasRefused = Bit(7), hasUnconfirmed = Bit(8);
            if (firstLoad && reportLoaded) continue;

            var plan = ReportRefreshPlan.Create(firstLoad, reportLoaded, isRange, showAppTotals, rangeVisitsLoaded,
                todayOnly, historyDirty, hasRefused, hasUnconfirmed);
            bool individualVisits = isRange && !showAppTotals;
            string input = $"bits={bits}";

            if (!reportLoaded)
            {
                Assert.IsTrue(plan.Rows, input);
                Assert.IsTrue(plan.UseEvidence, input);
                Assert.AreEqual(individualVisits, plan.ReadRangeRows, input);
                Assert.AreEqual(!(firstLoad && isRange), plan.IncludeLive, input);
            }
            else if (individualVisits && !rangeVisitsLoaded)
            {
                Assert.IsTrue(plan.Rows, input);
                Assert.IsTrue(plan.ReadRangeRows, input);
                Assert.IsTrue(plan.IncludeLive, input);
            }
            else
            {
                bool refreshRows = todayOnly || historyDirty;
                bool reconcile = historyDirty || hasRefused;
                var chartRefresh = new ReportRefreshPlan(
                    refreshRows,
                    reconcile,
                    IncludeLive: true,
                    ReadRangeRows: individualVisits && (refreshRows || reconcile),
                    UseEvidence: refreshRows || reconcile || hasUnconfirmed || showAppTotals);
                Assert.AreEqual(chartRefresh, plan, input);
            }
        }
    }

    private static ReportRefreshPlan Plan(
        bool firstLoad = false, bool reportLoaded = true, bool isRange = false, bool showAppTotals = false,
        bool rangeVisitsLoaded = true, bool todayOnly = false, bool historyDirty = false, bool hasRefused = false,
        bool hasUnconfirmed = false) =>
        ReportRefreshPlan.Create(firstLoad, reportLoaded, isRange, showAppTotals, rangeVisitsLoaded,
            todayOnly, historyDirty, hasRefused, hasUnconfirmed);
}
