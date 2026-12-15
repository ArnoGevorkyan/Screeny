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
    private volatile ViewScope _scope = new(DateTime.Today, DateTime.Today, false);

    public bool IsDashboardVisible => _dashboardVisible;
    public bool IsChartDirty => _isChartDirty;

    public bool SetVisible(bool visible)
    {
        if (_dashboardVisible == visible) return false;
        _dashboardVisible = visible;
        _isChartDirty = false;
        return true;
    }

    public void SetViewScope(DateTime start, DateTime? end) =>
        _scope = new(start.Date, (end ?? start).Date, end.HasValue);

    public void ClearChartDirty() => _isChartDirty = false;
    public void MarkChartDirty() => _isChartDirty = true;

    public LiveUpdateAction ClassifyLiveUpdate(
        DateTime recordDate, string processName, DateTime today, bool isFinalized, out bool incrementFinalizedRevision)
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

internal sealed class HistoricalReportRefreshState
{
    private int _dirtyVersion;
    private int _cleanVersion;

    public bool IsDirty => _dirtyVersion != _cleanVersion;
    public int CaptureVersion() => _dirtyVersion;
    public void Reset() => _cleanVersion = _dirtyVersion;

    public bool RecordFinalizedSlice(
        DateTime sliceDate, DateTime selectedStart, DateTime selectedEnd, DateTime today,
        bool dashboardVisible, bool canRefreshAfterDrain)
    {
        var day = sliceDate.Date;
        if (!dashboardVisible || day < selectedStart.Date || day > selectedEnd.Date || day == today.Date)
            return false;

        _dirtyVersion++;
        return canRefreshAfterDrain;
    }

    public void MarkClean(int refreshedVersion)
    {
        if (_dirtyVersion == refreshedVersion)
            _cleanVersion = refreshedVersion;
    }
}

internal readonly record struct ReportRefreshPlan(bool Rows, bool Reconcile, bool IncludeLive, bool ReadRangeRows, bool UseEvidence)
{
    public static ReportRefreshPlan Create(
        bool firstLoad, bool reportLoaded, bool isRange, bool showAppTotals, bool rangeVisitsLoaded,
        bool todayOnly, bool historyDirty, bool hasRefused, bool hasUnconfirmed)
    {
        bool individualVisits = isRange && !showAppTotals;
        bool rows = !reportLoaded || todayOnly || historyDirty || (individualVisits && !rangeVisitsLoaded);
        bool reconcile = historyDirty || hasRefused;
        return new(
            rows,
            reconcile,
            IncludeLive: !(firstLoad && isRange),
            ReadRangeRows: individualVisits && (rows || reconcile),
            UseEvidence: rows || reconcile || hasUnconfirmed || (isRange && showAppTotals));
    }
}

internal readonly record struct CaptionColor(byte A, byte R, byte G, byte B);

internal readonly record struct TitleBarCaptionPalette(
    CaptionColor? Foreground,
    CaptionColor? HoverForeground,
    CaptionColor? HoverBackground,
    CaptionColor? PressedForeground,
    CaptionColor? PressedBackground,
    CaptionColor? InactiveForeground)
{
    public static TitleBarCaptionPalette SystemDefault { get; } = default;

    public static TitleBarCaptionPalette Light { get; } = new(
        Foreground: new CaptionColor(0xFF, 0x00, 0x00, 0x00),
        HoverForeground: new CaptionColor(0xFF, 0x00, 0x00, 0x00),
        HoverBackground: new CaptionColor(0x09, 0x00, 0x00, 0x00),
        PressedForeground: new CaptionColor(0x9B, 0x00, 0x00, 0x00),
        PressedBackground: new CaptionColor(0x06, 0x00, 0x00, 0x00),
        InactiveForeground: new CaptionColor(0x9B, 0x00, 0x00, 0x00));

    public static TitleBarCaptionPalette Dark { get; } = new(
        Foreground: new CaptionColor(0xFF, 0xFF, 0xFF, 0xFF),
        HoverForeground: new CaptionColor(0xFF, 0xFF, 0xFF, 0xFF),
        HoverBackground: new CaptionColor(0x0F, 0xFF, 0xFF, 0xFF),
        PressedForeground: new CaptionColor(0xC5, 0xFF, 0xFF, 0xFF),
        PressedBackground: new CaptionColor(0x0A, 0xFF, 0xFF, 0xFF),
        InactiveForeground: new CaptionColor(0x9B, 0xFF, 0xFF, 0xFF));

    public static TitleBarCaptionPalette ForTheme(bool isDark, bool highContrast) =>
        highContrast ? SystemDefault : isDark ? Dark : Light;
}
