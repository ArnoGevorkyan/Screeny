using System.Collections.ObjectModel;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.UI.Dispatching;
using Microsoft.UI.System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using SkiaSharp;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace ScreenTimeTracker;

public sealed partial class MainWindow
{
    private enum HistoryState { Loading, Ready, Failed }

    private volatile int _usageViewRevision;
    private int _finalizedReportRevision;
    private int _chartRevision;
    private bool _chartRefreshPending;
    private bool _chartRefreshRequested;
    private readonly DashboardLiveUpdateGate _liveGate = new();
    private readonly HistoricalReportRefreshState _historicalReport = new();
    private bool _liveUpdatesSubscribed;
    private bool _hasShownHistory;
    private bool _reconcilingReport;
    private readonly HashSet<StoredUsageSliceKey> _unconfirmedReportSlices = [];
    private readonly HashSet<StoredUsageSliceKey> _terminalReportSlices = [];
    private (string Process, DateTime Start)? _listedOpenVisit;
    private DateTime _dateLabelsDay;
    private (DateTime Start, DateTime End, DashboardReport Report)? _loadedDashboardReport;
    private bool _rangeVisitsLoaded;
    private int _rangeVisitsRequestId;
    private readonly UISettings _chartColors = new();
    private ThemeSettings? _windowTheme;

    private int InvalidateUsageView()
    {
        _loadedDashboardReport = null;
        _rangeVisitsLoaded = false;
        _rangeVisitsRequestId++;
        _hasShownHistory = false;
        _liveGate.ClearChartDirty();
        _historicalReport.Reset();
        _unconfirmedReportSlices.Clear();
        _terminalReportSlices.Clear();
        _listedOpenVisit = null;
        return ++_usageViewRevision;
    }

    private void SetLiveUpdatesSubscribed(bool subscribed)
    {
        if (_liveUpdatesSubscribed == subscribed) return;
        if (subscribed)
            _trackingService.UsageRecordUpdated += TrackingService_UsageRecordUpdated;
        else
            _trackingService.UsageRecordUpdated -= TrackingService_UsageRecordUpdated;
        _liveUpdatesSubscribed = subscribed;
    }

    private bool IsCurrentUsageView(int revision) => !_disposed && _usageViewRevision == revision;

    private bool IsDashboardVisible => AppWindow.IsVisible && AppWindow.Presenter is not
        OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    private bool CanRefreshHistory => IsDashboardVisible && !_isReloading && HistoryDashboard.Visibility == Visibility.Visible;

    private bool CanRefreshAfterDrain => !_exitCommitted &&
        (_trackingPauseReasons & (TrackingPauseReason.Resetting | TrackingPauseReason.Exiting)) == 0;

    private Visibility EmptyListVisibility(int count) => count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args) => UpdateDashboardVisibility();

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        sender.Hide();
        UpdateDashboardVisibility();
    }

    private void Window_Closed(object sender, WindowEventArgs args) => Dispose();

    private void UpdateDashboardVisibility()
    {
        if (!_startupInitialized || _disposed || _exitCommitted) return;
        bool visible = IsDashboardVisible;
        if (!_liveGate.SetVisible(visible)) return;
        SetLiveUpdatesSubscribed(visible);
        ++_usageViewRevision;
        _chartRefreshRequested = false;
        _historicalReport.Reset();
        UpdateDashboardTimer();
        if (!visible)
        {
            TrimHiddenDashboardMemory();
            return;
        }

        RefreshPeriodCaptionsForNewDay();
        if (_isReloading || CanRefreshHistory)
            _ = LoadCurrentSelectionAsync(restoring: !_isReloading);
    }

    private void TrimHiddenDashboardMemory()
    {
        _loadedDashboardReport = null;
        _rangeVisitsLoaded = false;
        _rangeVisitsRequestId++;
        _unconfirmedReportSlices.Clear();
        _terminalReportSlices.Clear();
        _listedOpenVisit = null;
        if (_viewModel.IsDateRangeSelected && _viewModel.ShowAppTotals)
            _viewModel.Records.Clear();
        IconLoader.Instance.TrimTransientCaches();
    }

    private void UpdateUsageChart(DashboardReport? report = null)
    {
        var (start, end) = GetCurrentViewDateRange();
        if (report != null)
        {
            _chartRevision++;
            _loadedDashboardReport = (start, end, report);
        }
        if (!IsDashboardVisible) return;

        var activeReport = _loadedDashboardReport is { } loaded && loaded.Start == start && loaded.End == end
            ? loaded.Report
            : DashboardReport.Empty;

        ChartHelper.UpdateUsageChart(
            UsageChartLive,
            activeReport,
            _viewModel.SelectedDate,
            _viewModel.SelectedEndDate);
        RefreshChartLabelPaint();

        var total = TimeFormatter.FormatTimeSpan(activeReport.Summary.Total);
        ChartTimeValue.Text = total;
        UpdateSummaryTab(activeReport, total);
        if (_viewModel.IsDateRangeSelected)
            DailyAverage.Text = TimeFormatter.FormatTimeSpan(activeReport.Summary.DailyAverage);
    }

    private void InitializeWindowTheme()
    {
        if (_windowTheme is not null) return;
        _windowTheme = ThemeSettings.CreateForWindowId(AppWindow.Id);
        _windowTheme.Changed += WindowTheme_Changed;
        RefreshWindowTheme();
    }

    private void DisposeWindowTheme()
    {
        if (_windowTheme is not { } theme) return;
        theme.Changed -= WindowTheme_Changed;
        _windowTheme = null;
    }

    private void WindowTheme_Changed(ThemeSettings sender, object args) =>
        DispatcherQueue.TryEnqueue(RefreshWindowTheme);

    private void Window_ActualThemeChanged(FrameworkElement sender, object args) =>
        RefreshWindowTheme();

    private void RefreshWindowTheme()
    {
        RefreshTitleBarColors();
        RefreshChartLabelPaint();
    }

    private void RefreshTitleBarColors()
    {
        if (_disposed || _exitCommitted || Content is not FrameworkElement root) return;
        var titleBar = AppWindow.TitleBar;
        var palette = TitleBarCaptionPalette.ForTheme(
            isDark: root.ActualTheme == ElementTheme.Dark,
            highContrast: _windowTheme?.HighContrast == true);

        titleBar.ButtonForegroundColor = ToWinUiColor(palette.Foreground);
        titleBar.ButtonHoverForegroundColor = ToWinUiColor(palette.HoverForeground);
        titleBar.ButtonHoverBackgroundColor = ToWinUiColor(palette.HoverBackground);
        titleBar.ButtonPressedForegroundColor = ToWinUiColor(palette.PressedForeground);
        titleBar.ButtonPressedBackgroundColor = ToWinUiColor(palette.PressedBackground);
        titleBar.ButtonInactiveForegroundColor = ToWinUiColor(palette.InactiveForeground);
    }

    private static Color? ToWinUiColor(CaptionColor? color) =>
        color is { } value ? Color.FromArgb(value.A, value.R, value.G, value.B) : null;

    private void Chart_Loaded(object sender, RoutedEventArgs args) => RefreshChartLabelPaint();

    private void RefreshChartLabelPaint()
    {
        if (_disposed || _exitCommitted || UsageChartLive is not { IsLoaded: true, XAxes: { } xAxes, YAxes: { } yAxes }) return;
        var ink = UsageChartLive.ActualTheme == ElementTheme.Dark ? SKColors.White : SKColors.Black;
        if (_windowTheme?.HighContrast == true)
        {
            var color = _chartColors.UIElementColor(UIElementType.WindowText);
            ink = new SKColor(color.R, color.G, color.B);
        }

        foreach (var axis in xAxes)
        {
            if (axis.LabelsPaint is not SolidColorPaint paint || paint.Color != ink)
                axis.LabelsPaint = new SolidColorPaint(ink);
        }
        foreach (var axis in yAxes)
        {
            if (axis.LabelsPaint is not SolidColorPaint paint || paint.Color != ink)
                axis.LabelsPaint = new SolidColorPaint(ink);
        }
    }

    private void CleanupSystemProcesses()
    {
        foreach (var rec in _viewModel.Records.Where(DashboardUsage.IsShortIgnoredRow).ToList())
            _viewModel.Records.Remove(rec);
    }

    private void ShowHistory(HistoryState state)
    {
        _isReloading = state == HistoryState.Loading;
        if (state == HistoryState.Ready) _hasShownHistory = true;
        HistoryDashboard.Visibility = state == HistoryState.Ready ? Visibility.Visible : Visibility.Collapsed;
        HistoryStatusPanel.Visibility = state == HistoryState.Ready ? Visibility.Collapsed : Visibility.Visible;
        LoadingIndicator.IsActive = _isReloading;
        LoadingIndicator.Visibility = _isReloading ? Visibility.Visible : Visibility.Collapsed;
        HistoryStatus.Text = state switch
        {
            HistoryState.Loading => "Loading history…",
            HistoryState.Failed when _viewModel.PersistenceHealth == PersistenceHealthStatus.DamagedHistory
                => "Screeny kept your damaged history file. Quit Screeny before moving the file or restoring a backup.",
            HistoryState.Failed => "Couldn’t load history. Choose the date again to retry.",
            _ => string.Empty
        };
        if (state == HistoryState.Failed)
            FrameworkElementAutomationPeer.CreatePeerForElement(HistoryStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void UpdatePeriodCaptions()
    {
        var today = DateTime.Today;
        _dateLabelsDay = today;
        var start = _viewModel.SelectedDate.Date;
        var end = _viewModel.SelectedEndDate?.Date;
        var dates = DatePickerPopup.FormatPeriod(start, end);

        DatePickerButton.Content = DatePickerPopup.GetPresetLabel(start, end, today, _datePickerPopup.CommittedPreset) ?? dates;
        SummaryTitle.Text = end.HasValue ? "Screen Time Summary" : "Daily Screen Time Summary";
        DateDisplay.Text = dates;
        ViewModePanel.Visibility = end.HasValue || start == today || start == today.AddDays(-1)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void RefreshPeriodCaptionsForNewDay()
    {
        if (_dateLabelsDay == DateTime.Today) return;
        UpdatePeriodCaptions();
        if (_viewModel.IsDateRangeSelected && CanRefreshHistory && _loadedDashboardReport != null)
            UpdateUsageChart();
    }

    private (DateTime Start, DateTime End) GetCurrentViewDateRange() =>
        _viewModel.SelectedEndDate is { } end
            ? (_viewModel.SelectedDate.Date, end.Date)
            : (_viewModel.SelectedDate.Date, _viewModel.SelectedDate.Date);

    private void UpdateSummaryTab(DashboardReport report, string total)
    {
        try
        {
            TotalScreenTime.Text = total;
            bool showIdle = report.Summary.IdleTotal.TotalSeconds >= 5;
            IdleRow.Visibility = showIdle ? Visibility.Visible : Visibility.Collapsed;
            if (showIdle) IdleTimeValue.Text = TimeFormatter.FormatTimeSpan(report.Summary.IdleTotal);

            if (_viewModel.ShowAppTotals)
                UpdateAppTotals(_viewModel.RankedApps, report.ListedApps);

            var mostUsed = report.MostUsed;
            if (mostUsed.Record is { } mostUsedApp)
            {
                MostUsedApp.Text = mostUsedApp.DisplayName;
                MostUsedAppTime.Text = TimeFormatter.FormatTimeSpan(mostUsed.Duration);

                if (MostUsedIconHost.DataContext is AppUsageRecord displayed &&
                    string.Equals(ApplicationNameNormalizer.NormalizeProcessName(displayed.ProcessName),
                        mostUsed.ProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    displayed.LoadAppIconIfNeeded(mostUsedApp);
                }
                else
                {
                    mostUsedApp.LoadAppIconIfNeeded();
                    MostUsedIconHost.DataContext = mostUsedApp;
                }
            }
            else
            {
                MostUsedApp.Text = "None";
                MostUsedAppTime.Text = TimeFormatter.FormatTimeSpan(TimeSpan.Zero);
                MostUsedIconHost.DataContext = null;
            }
        }
        catch (Exception ex)
        {
            App.LogException("Updating the usage summary failed", ex);
        }
    }

    private void UpdateDashboardTimer()
    {
        bool shouldRunUi = _liveGate.IsDashboardVisible;
        if (_updateTimer.IsEnabled != shouldRunUi)
        {
            if (shouldRunUi) _updateTimer.Start();
            else _updateTimer.Stop();
        }

        bool shouldRunMaintenance = !_disposed && !_exitCommitted && _trackingService.IsTracking;
        if (_maintenanceTimerEnabled != shouldRunMaintenance)
        {
            _maintenanceTimerEnabled = shouldRunMaintenance;
            if (shouldRunMaintenance)
                _maintenanceTimer.Change(DatabaseMaintenanceInterval, DatabaseMaintenanceInterval);
            else
                _maintenanceTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void StopMaintenanceTimer()
    {
        if (!_maintenanceTimerEnabled) return;
        _maintenanceTimerEnabled = false;
        _maintenanceTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private void MaintenanceTimer_Elapsed(object? state)
    {
        if (_disposed || _exitCommitted || !_trackingService.IsTracking) return;
        if (Interlocked.Exchange(ref _maintenanceRunning, 1) != 0) return;
        try
        {
            _databaseService.PerformDatabaseMaintenance();
        }
        catch (Exception ex)
        {
            if (!_disposed) App.LogException("Database maintenance failed", ex);
        }
        finally
        {
            Volatile.Write(ref _maintenanceRunning, 0);
        }
    }

    private async void UpdateTimer_Tick(object? sender, object e)
    {
        try
        {
            if (_disposed || !_liveGate.IsDashboardVisible) return;
            if (IsDashboardVisible) RefreshPeriodCaptionsForNewDay();
            if (!_trackingService.IsTracking) return;

            _tickCount++;
            if (CanRefreshHistory)
            {
                int chartRefreshInterval = _viewModel.IsDateRangeSelected ? 10 : 5;
                if (_tickCount % chartRefreshInterval == 0 && _liveGate.IsChartDirty) DoChartRefresh();
                if (_tickCount % 30 == 0) DoIconRetry();
                if (_tickCount % 300 == 0) await DoPeriodicDashboardRefreshAsync();
            }
        }
        catch (Exception ex)
        {
            App.LogException("Updating the dashboard timer failed", ex);
        }
    }

    private async Task DoPeriodicDashboardRefreshAsync()
    {
        if (!CanRefreshHistory) return;
        CleanupSystemProcesses();
        if (_viewModel.SelectedDate.Date == DateTime.Today && !_viewModel.IsDateRangeSelected)
        {
            ++_usageViewRevision;
            await LoadCurrentSelectionAsync(restoring: true);
        }
        else
        {
            UpdateUsageChart();
        }
    }

    private async Task LoadCurrentSelectionAsync(bool restoring)
    {
        var revision = _usageViewRevision;
        var chartRevision = _chartRevision;
        var (start, end) = GetCurrentViewDateRange();
        var isRange = _viewModel.IsDateRangeSelected;
        var hasPreviousView = restoring && _hasShownHistory;
        var includeLive = !isRange || restoring;
        var today = DateTime.Today;
        var readLive = includeLive && today >= start && today <= end;

        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var finalizedRevision = Volatile.Read(ref _finalizedReportRevision);
                var historicalVersion = _historicalReport.CaptureVersion();
                var showAppTotals = isRange && _viewModel.ShowAppTotals;
                var evidence = new UsageReportEvidence();
                var loaded = await Task.Run(() => ReadSelectedReport(
                    start, end, isRange, includeLive, evidence, readRangeRows: isRange && !showAppTotals))
                    ?? throw new InvalidOperationException("History storage is unavailable.");
                if (!IsCurrentUsageView(revision)) return;
                if (hasPreviousView && _chartRevision != chartRevision) return;
                if (readLive && Volatile.Read(ref _finalizedReportRevision) != finalizedRevision)
                {
                    _liveGate.MarkChartDirty();
                    if (hasPreviousView) return;
                    if (attempt == 0) continue;
                }

                if (!isRange)
                {
                    PublishDailyRows(loaded.Report.DetailRows!, evidence);
                }
                else if (loaded.RangeRows != null && !_viewModel.ShowAppTotals)
                {
                    PublishRangeRows(loaded.RangeRows, loaded.Report.PendingReportKeys, replaceTracking: true);
                    _rangeVisitsLoaded = true;
                    _rangeVisitsRequestId++;
                }
                else
                {
                    ResetReportSliceTracking(loaded.Report.PendingReportKeys, listedOpenVisit: null);
                    if (_viewModel.ShowAppTotals && _rangeVisitsLoaded)
                    {
                        _rangeVisitsLoaded = false;
                        _rangeVisitsRequestId++;
                        _viewModel.Records.Clear();
                    }
                }

                UpdateUsageChart(loaded.Report);
                ShowHistory(HistoryState.Ready);
                _historicalReport.MarkClean(historicalVersion);
                if (isRange && !_viewModel.ShowAppTotals && !_rangeVisitsLoaded)
                    _ = LoadRangeVisitsAsync();
                if (_historicalReport.IsDirty && CanRefreshAfterDrain) DoChartRefresh();
                return;
            }
        }
        catch (Exception ex)
        {
            App.LogException("Loading the selected usage report failed", ex);
            if (!IsCurrentUsageView(revision)) return;
            if (!hasPreviousView) ShowHistory(HistoryState.Failed);
            else if (_loadedDashboardReport is { Report.HasNoUsage: true }) UpdateUsageChart();
            else DoIconRetry();
        }
    }

    private (DashboardReport Report, List<AppUsageRecord>? RangeRows)? ReadSelectedReport(
        DateTime start, DateTime end, bool isRange, bool includeLive, UsageReportEvidence? evidence,
        bool readRangeRows = false, bool onlyListIfMissing = false)
    {
        var now = DateTime.Now;
        var snapshot = UsageReportSnapshot.Capture(_trackingService, _sliceWriter, start, end, includeLive, evidence);
        if (!isRange)
        {
            return _databaseService.GetDailyReportWithLive(
                start, snapshot, now, requireHistory: true, onlyListIfMissing: onlyListIfMissing, includeHourly: true) is { } daily
                ? (daily, null)
                : null;
        }

        var rowsLive = readRangeRows ? snapshot.Live?.Clone() : null;
        var report = _databaseService.GetRangeReportWithLive(start, end, snapshot, now);
        if (report == null) return null;

        List<AppUsageRecord>? rangeRows = null;
        if (readRangeRows && (!onlyListIfMissing || evidence?.HasMissing == true))
        {
            rangeRows = ReadRangeVisitRows(start, end, snapshot.Pending, rowsLive);
            if (rangeRows == null) return null;
        }

        return (report, rangeRows);
    }

    private List<AppUsageRecord>? ReadRangeVisitRows(
        DateTime start, DateTime end, UsageSlice[] pending, UsageReportSnapshot.LiveVisit? live,
        UsageReportEvidence? evidence = null)
    {
        var snapshot = new UsageReportSnapshot(pending, live, evidence);
        var records = _databaseService.GetDashboardRecordsWithLive(start, end, snapshot, includeAllStoredRows: true);
        if (records == null) return null;
        foreach (var record in records)
            ApplicationProcessingHelper.ProcessApplicationRecord(record);
        return records;
    }

    private void PublishDailyRows(List<AppUsageRecord> records, UsageReportEvidence evidence)
    {
        UpdateAppTotals(_viewModel.Records, records.Select(row => (row.ProcessName, row, row.Duration)));
        CleanupSystemProcesses();
        ResetReportSliceTracking(pendingKeys: null, evidence.ListedOpenVisit);
        foreach (var row in records)
        {
            if (row.PendingReportKeys is not { } keys) continue;
            _unconfirmedReportSlices.UnionWith(keys);
            row.PendingReportKeys = null;
        }
    }

    private void PublishRangeRows(
        List<AppUsageRecord> records, List<StoredUsageSliceKey>? reportPendingKeys, bool replaceTracking)
    {
        var displayed = _viewModel.Records;
        displayed.Clear();
        foreach (var record in records
            .Where(r => DashboardUsage.IsListed(r) && (r.Id == 0 || r.EndTime.HasValue))
            .OrderByDescending(r => r.Duration))
        {
            if (record.Id == 0 && record.IsFocused)
                record.EndTime = null;
            record.LoadAppIconIfNeeded();
            displayed.Add(record);
        }

        CleanupSystemProcesses();
        if (replaceTracking)
            ResetReportSliceTracking(reportPendingKeys, listedOpenVisit: null);
        else if (reportPendingKeys != null)
            _unconfirmedReportSlices.UnionWith(reportPendingKeys);

        foreach (var row in records)
        {
            if (row.PendingReportKeys is not { } keys) continue;
            if (DashboardUsage.GetReportableProcessName(row.ProcessName) != null)
                _unconfirmedReportSlices.UnionWith(keys);
            row.PendingReportKeys = null;
        }
    }

    private void ResetReportSliceTracking(
        List<StoredUsageSliceKey>? pendingKeys, (string Process, DateTime Start)? listedOpenVisit)
    {
        _unconfirmedReportSlices.Clear();
        _terminalReportSlices.Clear();
        _listedOpenVisit = listedOpenVisit;
        if (pendingKeys != null)
            _unconfirmedReportSlices.UnionWith(pendingKeys);
    }

    private void DoChartRefresh()
    {
        if (_disposed || !_liveGate.IsDashboardVisible || !CanRefreshHistory) return;

        _liveGate.ClearChartDirty();
        if (_chartRefreshPending)
        {
            _chartRefreshRequested = true;
            return;
        }

        _chartRefreshPending = true;
        _chartRefreshRequested = false;
        var revision = _usageViewRevision;
        var chartRevision = _chartRevision;
        var (start, end) = GetCurrentViewDateRange();
        var isRange = _viewModel.IsDateRangeSelected;

        bool IsStillCurrent() =>
            IsCurrentUsageView(revision) && CanRefreshHistory && !_chartRefreshRequested &&
            _chartRevision == chartRevision && GetCurrentViewDateRange() == (start, end) &&
            _viewModel.IsDateRangeSelected == isRange;

        if (DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                if (!IsStillCurrent()) return;

                var refused = _terminalReportSlices.ToArray();
                var refreshDay = !isRange && start == DateTime.Today;
                var historicalVersion = _historicalReport.CaptureVersion();
                var refreshHistory = _historicalReport.IsDirty;
                var refreshRows = refreshDay || refreshHistory;
                var reconcile = refreshHistory || refused.Length > 0;
                if (reconcile && !CanRefreshAfterDrain) return;

                var showAppTotals = isRange && _viewModel.ShowAppTotals;
                var readRangeRows = isRange && !showAppTotals && (refreshRows || reconcile);
                var evidence = refreshRows || reconcile || _unconfirmedReportSlices.Count > 0 || showAppTotals
                    ? new UsageReportEvidence(_unconfirmedReportSlices, refused) : null;
                var finalizedRevision = Volatile.Read(ref _finalizedReportRevision);
                _reconcilingReport = reconcile;

                var report = await Task.Run(() => _liveGate.IsDashboardVisible && IsCurrentUsageView(revision)
                    ? ReadSelectedReport(start, end, isRange, includeLive: true, evidence,
                        readRangeRows: readRangeRows, onlyListIfMissing: !refreshRows)
                    : null);

                if (!IsStillCurrent() || (reconcile && !CanRefreshAfterDrain) || report is not { } loaded)
                    return;

                if (isRange && showAppTotals != _viewModel.ShowAppTotals && (refreshRows || reconcile))
                {
                    _chartRefreshRequested = true;
                    return;
                }

                if (refreshDay && Volatile.Read(ref _finalizedReportRevision) != finalizedRevision)
                {
                    _chartRefreshRequested = true;
                    return;
                }
                _terminalReportSlices.ExceptWith(refused);
                if (!isRange && loaded.Report.DetailRows != null)
                {
                    PublishDailyRows(loaded.Report.DetailRows, evidence!);
                    _historicalReport.MarkClean(historicalVersion);
                }
                else if (isRange && loaded.RangeRows != null)
                {
                    PublishRangeRows(loaded.RangeRows, loaded.Report.PendingReportKeys, replaceTracking: true);
                    _rangeVisitsLoaded = true;
                    _rangeVisitsRequestId++;
                    _historicalReport.MarkClean(historicalVersion);
                }
                else if (isRange && showAppTotals && (refreshRows || evidence?.HasMissing == true))
                {
                    ResetReportSliceTracking(loaded.Report.PendingReportKeys, listedOpenVisit: null);
                    if (_rangeVisitsLoaded)
                    {
                        _rangeVisitsLoaded = false;
                        _rangeVisitsRequestId++;
                        _viewModel.Records.Clear();
                    }
                    _historicalReport.MarkClean(historicalVersion);
                }
                else
                {
                    if (evidence != null)
                        _unconfirmedReportSlices.ExceptWith(evidence.Committed);
                    if (loaded.Report.PendingReportKeys is { } pendingKeys)
                        _unconfirmedReportSlices.UnionWith(pendingKeys);
                }
                UpdateUsageChart(loaded.Report);
                if (_historicalReport.IsDirty && CanRefreshAfterDrain)
                    _chartRefreshRequested = true;
            }
            catch (Exception ex)
            {
                App.LogException("Refreshing the usage chart failed", ex);
            }
            finally
            {
                _reconcilingReport = false;
                _chartRefreshPending = false;
                if (_chartRefreshRequested && !_disposed)
                    DoChartRefresh();
            }
        }) != true)
            _chartRefreshPending = false;
    }

    private void RangeListMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_viewModel.IsDateRangeSelected || !CanRefreshHistory) return;
        bool ranked = ((ComboBox)sender).SelectedIndex == 0;
        if (ranked && _loadedDashboardReport is { } loaded && GetCurrentViewDateRange() == (loaded.Start, loaded.End))
            UpdateAppTotals(_viewModel.RankedApps, loaded.Report.ListedApps);
        _viewModel.ShowAppTotals = ranked;
        if (!ranked)
        {
            if (_rangeVisitsLoaded)
                DoIconRetry();
            else
                _ = LoadRangeVisitsAsync();
        }
    }

    private async Task LoadRangeVisitsAsync()
    {
        var revision = _usageViewRevision;
        var requestId = ++_rangeVisitsRequestId;
        var (start, end) = GetCurrentViewDateRange();
        var today = DateTime.Today;
        var readLive = today >= start && today <= end;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var finalizedRevision = Volatile.Read(ref _finalizedReportRevision);
                var evidence = new UsageReportEvidence();
                var rows = await Task.Run(() =>
                {
                    var snapshot = UsageReportSnapshot.Capture(_trackingService, _sliceWriter, start, end, includeLive: true, evidence);
                    return ReadRangeVisitRows(start, end, snapshot.Pending, snapshot.Live, snapshot.Evidence);
                });
                if (!IsCurrentUsageView(revision) || _rangeVisitsRequestId != requestId ||
                    !_viewModel.IsDateRangeSelected || _viewModel.ShowAppTotals || rows == null)
                    return;
                if (readLive && Volatile.Read(ref _finalizedReportRevision) != finalizedRevision && attempt == 0)
                    continue;

                PublishRangeRows(rows, reportPendingKeys: null, replaceTracking: false);
                _rangeVisitsLoaded = true;
                return;
            }
        }
        catch (Exception ex)
        {
            App.LogException("Loading individual range visits failed", ex);
        }
    }

    private static void UpdateAppTotals(ObservableCollection<AppUsageRecord> displayed,
        IEnumerable<(string ProcessName, AppUsageRecord Record, TimeSpan Duration)> apps)
    {
        var existing = displayed.ToDictionary(row => row.ProcessName, StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (var app in apps)
        {
            if (!existing.TryGetValue(app.ProcessName, out var row))
            {
                row = new AppUsageRecord
                {
                    ProcessName = app.ProcessName,
                    ApplicationName = app.Record.ApplicationName,
                    ProcessId = app.Record.ProcessId,
                    WindowHandle = app.Record.WindowHandle,
                    IsAggregate = true,
                    _accumulatedDuration = app.Duration
                };
                row.LoadAppIconIfNeeded();
                displayed.Insert(index, row);
            }
            else
            {
                if (!ReferenceEquals(displayed[index], row))
                    displayed.Move(displayed.IndexOf(row), index);
                if (row.Duration != app.Duration)
                {
                    row._accumulatedDuration = app.Duration;
                    row.RaiseDurationChanged();
                }
                if (app.Record.WindowHandle != IntPtr.Zero &&
                    (row.WindowHandle != app.Record.WindowHandle || row.ProcessId != app.Record.ProcessId))
                {
                    row.WindowHandle = app.Record.WindowHandle;
                    row.ProcessId = app.Record.ProcessId;
                    row.LoadAppIconIfNeeded();
                }
            }
            index++;
        }
        while (displayed.Count > index) displayed.RemoveAt(displayed.Count - 1);
    }

    private void DoIconRetry()
    {
        if (MostUsedIconHost.DataContext is AppUsageRecord displayed)
            displayed.LoadAppIconIfNeeded();
        foreach (var rec in _viewModel.ListedRecords)
            rec.LoadAppIconIfNeeded();
    }

    private void TrackingService_UsageRecordUpdated(object? sender, AppUsageRecord record)
    {
        if (_disposed) return;
        var revision = _usageViewRevision;
        var action = _liveGate.ClassifyLiveUpdate(
            record.Date,
            record.ProcessName,
            DateTime.Today,
            record.EndTime.HasValue,
            out bool incrementFinalizedRevision);
        if (incrementFinalizedRevision)
            Interlocked.Increment(ref _finalizedReportRevision);
        if (action != LiveUpdateAction.EnqueueLiveRow)
            return;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrentUsageView(revision) || !CanRefreshHistory) return;

            try
            {
                var (start, end) = GetCurrentViewDateRange();
                var today = DateTime.Today;
                if (today < start || today > end || record.Date.Date < start || record.Date.Date > end) return;
                if (ProcessFilter.ShouldIgnoreProcess(record.ProcessName)) return;

                if (_viewModel.IsDateRangeSelected && _rangeVisitsLoaded)
                    UpdateOrAddLiveRecord(record);
                else
                {
                    _liveGate.MarkChartDirty();
                    if (_reconcilingReport)
                        _chartRefreshRequested = true;
                }
            }
            catch (Exception ex)
            {
                App.LogException("Updating a live usage row failed", ex);
            }
        });
    }

    private void UpdateOrAddLiveRecord(AppUsageRecord record)
    {
        ApplicationProcessingHelper.ProcessApplicationRecord(record);

        var displayed = _viewModel.Records;
        var existing = displayed.FirstOrDefault(r =>
            r.ProcessName.Equals(record.ProcessName, StringComparison.OrdinalIgnoreCase) &&
            r.StartTime == record.StartTime);
        if (existing is { Id: not 0 }) return;
        bool isFocused = record.IsFocused && _trackingService.IsTracking;
        var finalized = record.FinalizedForReport;
        record.FinalizedForReport = null;
        bool focusChanged = existing != null && existing.IsFocused != isFocused;
        bool contributes = existing == null || focusChanged;
        if (finalized != null && _listedOpenVisit is { } listed &&
            listed.Start == record.StartTime && listed.Process.Equals(record.ProcessName, StringComparison.OrdinalIgnoreCase))
        {
            contributes = true;
            _listedOpenVisit = null;
        }
        if (isFocused)
        {
            foreach (var row in displayed)
                if (row.IsFocused && !ReferenceEquals(row, existing))
                    row.IsFocused = false;
        }

        if (existing == null && DashboardUsage.IsListed(record))
        {
            record.IsFocused = isFocused;
            record.LoadAppIconIfNeeded();
            displayed.Add(record);
        }
        else if (existing != null)
        {
            var oldDuration = existing.Duration;
            contributes |= record.EndTime.HasValue &&
                (oldDuration != record.Duration || existing.EndTime != record.EndTime);
            existing._accumulatedDuration = record.Duration;
            existing.EndTime = record.EndTime;
            existing.IsFocused = isFocused;
            if (isFocused) existing.LoadAppIconIfNeeded(record);
            if (existing.Duration != oldDuration) existing.RaiseDurationChanged();
        }

        if (!record.EndTime.HasValue && contributes)
            _listedOpenVisit = (record.ProcessName, record.StartTime);

        _liveGate.MarkChartDirty();
        if (_reconcilingReport && (existing == null || focusChanged || (finalized != null && contributes)))
            _chartRefreshRequested = true;
        if (finalized != null && contributes)
        {
            _unconfirmedReportSlices.Add(finalized.StorageKey);
            if (_sliceWriter.WasTerminallyRefused(finalized) && _terminalReportSlices.Add(finalized.StorageKey) &&
                !_viewModel.IsTracking && !_reconcilingReport && CanRefreshAfterDrain)
                DoChartRefresh();
        }
    }

    private void TrackingService_UsageSliceFinalized(object? sender, UsageSlice slice)
    {
        _sliceWriter.Enqueue(slice);
        if (_disposed || !_liveGate.IsDashboardVisible) return;
        var revision = _usageViewRevision;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrentUsageView(revision) || !_liveGate.IsDashboardVisible) return;
            var (start, end) = GetCurrentViewDateRange();
            if (_historicalReport.RecordFinalizedSlice(
                    slice.Date, start, end, DateTime.Today, _liveGate.IsDashboardVisible, CanRefreshAfterDrain))
                DoChartRefresh();
        });
    }

    private void ReportPersistenceHealth(PersistenceHealthStatus health, bool drained, UsageSlice? refused)
    {
        var revision = _usageViewRevision;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;

            try
            {
                if (_viewModel.PersistenceHealth != health &&
                    _viewModel.PersistenceHealth != PersistenceHealthStatus.DamagedHistory)
                {
                    if (health == PersistenceHealthStatus.HistoryIncomplete)
                        App.WriteToLog("One or more finalized usage slices could not be saved.");
                    _viewModel.PersistenceHealth = health;
                }

                bool wasShown = refused != null && _unconfirmedReportSlices.Contains(refused.StorageKey);
                bool shownLoss = wasShown && _terminalReportSlices.Add(refused!.StorageKey);
                if (IsCurrentUsageView(revision) && CanRefreshAfterDrain)
                {
                    bool refreshForLoss = shownLoss;
                    if (!wasShown && _reconcilingReport && refused != null)
                    {
                        var (start, end) = GetCurrentViewDateRange();
                        refreshForLoss = refused.Date >= start && refused.Date <= end;
                    }
                    if (refreshForLoss || (drained && !_viewModel.IsTracking))
                        DoChartRefresh();
                }
            }
            catch (Exception ex)
            {
                App.LogException("Reporting persistence health failed", ex);
            }
        });
    }
}
