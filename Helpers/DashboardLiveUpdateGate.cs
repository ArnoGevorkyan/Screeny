using ScreenTimeTracker.Models;

namespace ScreenTimeTracker.Helpers;

internal enum LiveUpdateAction
{
    Ignore,
    MarkChartDirty,
    EnqueueLiveRow
}

internal sealed class DashboardLiveUpdateGate
{
    private sealed record ViewScope(DateTime Start, DateTime End, bool IsDateRange);

    private volatile bool _dashboardVisible;
    private volatile bool _isChartDirty;
    private volatile ViewScope _scope;

    public DashboardLiveUpdateGate()
    {
        var today = DateTime.Today;
        _scope = new ViewScope(today, today, IsDateRange: false);
    }

    public bool IsDashboardVisible => _dashboardVisible;
    public bool IsChartDirty => _isChartDirty;

    public bool SetVisible(bool visible)
    {
        if (_dashboardVisible == visible) return false;
        _dashboardVisible = visible;
        _isChartDirty = false;
        return true;
    }

    public void SetViewScope(DateTime start, DateTime? end)
    {
        var startDay = start.Date;
        var endDay = (end ?? start).Date;
        _scope = new ViewScope(startDay, endDay, end.HasValue);
    }

    public void ClearChartDirty() => _isChartDirty = false;

    public void MarkChartDirty() => _isChartDirty = true;

    public LiveUpdateAction ClassifyLiveUpdate(
        DateTime recordDate,
        string processName,
        DateTime today,
        bool isFinalized,
        out bool incrementFinalizedRevision)
    {
        incrementFinalizedRevision = false;
        if (!_dashboardVisible) return LiveUpdateAction.Ignore;

        if (isFinalized) incrementFinalizedRevision = true;
        if (ProcessFilter.ShouldIgnoreProcess(processName)) return LiveUpdateAction.Ignore;

        var scope = _scope;
        var day = recordDate.Date;
        if (today < scope.Start || today > scope.End || day < scope.Start || day > scope.End)
            return LiveUpdateAction.Ignore;

        if (!scope.IsDateRange)
        {
            _isChartDirty = true;
            return LiveUpdateAction.MarkChartDirty;
        }

        return LiveUpdateAction.EnqueueLiveRow;
    }
}
