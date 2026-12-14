namespace ScreenTimeTracker.Helpers;

internal sealed class HistoricalReportRefreshState
{
    private int _dirtyVersion;
    private int _cleanVersion;

    public bool IsDirty => _dirtyVersion != _cleanVersion;

    public int CaptureVersion() => _dirtyVersion;

    public bool RecordFinalizedSlice(
        DateTime sliceDate,
        DateTime selectedStart,
        DateTime selectedEnd,
        DateTime today,
        bool dashboardVisible,
        bool canRefreshAfterDrain)
    {
        if (!dashboardVisible) return false;

        var day = sliceDate.Date;
        if (day < selectedStart.Date || day > selectedEnd.Date || day == today.Date)
            return false;

        _dirtyVersion++;
        return canRefreshAfterDrain;
    }

    public void MarkClean(int refreshedVersion)
    {
        if (_dirtyVersion == refreshedVersion)
            _cleanVersion = refreshedVersion;
    }

    public void Reset() => _cleanVersion = _dirtyVersion;
}
