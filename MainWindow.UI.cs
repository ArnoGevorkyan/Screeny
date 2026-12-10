using ScreenTimeTracker.Models;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Windowing;
using System.Linq;
using System;
using ScreenTimeTracker.Helpers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using ScreenTimeTracker.Services;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.UI.System;
using SkiaSharp;
using Windows.UI.ViewManagement;

namespace ScreenTimeTracker
{
    public sealed partial class MainWindow
    {
        private volatile int _usageViewRevision;
        private int _finalizedReportRevision;
        private int _chartRevision;
        private bool _chartRefreshPending;
        private bool _chartRefreshRequested;
        private bool _historicalReportDirty;
        private bool _reconcilingReport;
        private readonly HashSet<StoredUsageSliceKey> _unconfirmedReportSlices = [];
        private readonly HashSet<StoredUsageSliceKey> _terminalReportSlices = [];
        private (string Process, DateTime Start)? _listedOpenVisit;
        private volatile bool _dashboardVisible;
        private DateTime _dateLabelsDay;
        private (DateTime Start, DateTime End, List<AppUsageRecord> Records)? _loadedDashboardVisits;
        private readonly UISettings _chartColors = new();
        private ThemeSettings? _chartTheme;

        private int InvalidateUsageView()
        {
            _loadedDashboardVisits = null;
            _historicalReportDirty = false;
            _unconfirmedReportSlices.Clear();
            _terminalReportSlices.Clear();
            _listedOpenVisit = null;
            return ++_usageViewRevision;
        }

        private bool IsCurrentUsageView(int revision) => !_disposed && _usageViewRevision == revision;

        private bool IsDashboardVisible => _appWindow.IsVisible && _appWindow.Presenter is not
            OverlappedPresenter { State: OverlappedPresenterState.Minimized };

        private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
            => UpdateDashboardVisibility();

        private void UpdateDashboardVisibility()
        {
            if (!_startupInitialized || _disposed || _exitCommitted) return;
            bool visible = IsDashboardVisible;
            if (_dashboardVisible == visible) return;
            _dashboardVisible = visible;
            ++_usageViewRevision;
            _chartRefreshRequested = false;
            _historicalReportDirty = false;
            _isChartDirty = false;
            UpdateDashboardTimer();
            if (!visible) return;

            RefreshPeriodCaptionsForNewDay();
            if (_isReloading || CanRefreshHistory)
                _ = LoadCurrentSelectionAsync(restoring: !_isReloading);
        }

        private void RestoreCachedDashboard()
        {
            if (_loadedDashboardVisits is { Records.Count: 0 }) UpdateUsageChart();
            else DoIconRetry();
        }

        // ---------------- Chart update helper ----------------
        private void UpdateUsageChart(List<AppUsageRecord>? visits = null)
        {
            // Safety checks
            if (UsageChartLive == null || _usageRecords == null) return;

            var (start, end) = GetCurrentViewDateRange();
            if (visits != null)
            {
                _chartRevision++;
                _loadedDashboardVisits = (start, end, visits);
            }
            if (!IsDashboardVisible) return;

            IEnumerable<AppUsageRecord> records = _loadedDashboardVisits is { } loaded && loaded.Start == start && loaded.End == end
                ? loaded.Records
                : Array.Empty<AppUsageRecord>();
            var usage = DashboardUsage.Calculate(records, start, end, DateTime.Now);

            ChartHelper.UpdateUsageChart(
                UsageChartLive,
                usage.ActiveVisits,
                _viewModel.CurrentChartViewMode,
                _viewModel.CurrentTimePeriod,
                _viewModel.SelectedDate,
                _viewModel.SelectedEndDate);
            RefreshChartLabelPaint();

            var total = TimeFormatter.FormatTimeSpan(usage.Total);
            if (ChartTimeValue != null)
            {
                ChartTimeValue.Text = total;
            }
            UpdateSummaryTab(usage, total);
            if (_viewModel.IsDateRangeSelected)
                UpdateAveragePanel(usage.DailyAverage);
        }

        private void Chart_Loaded(object sender, RoutedEventArgs args)
        {
            ((FrameworkElement)sender).ActualThemeChanged += Chart_ActualThemeChanged;
            _chartTheme = ThemeSettings.CreateForWindowId(AppWindow.Id);
            _chartTheme.Changed += ChartThemeChanged;
            RefreshChartLabelPaint();
        }

        private void Chart_Unloaded(object sender, RoutedEventArgs args)
        {
            ((FrameworkElement)sender).ActualThemeChanged -= Chart_ActualThemeChanged;
            if (_chartTheme is { } theme)
                theme.Changed -= ChartThemeChanged;
            _chartTheme = null;
        }

        private void ChartThemeChanged(ThemeSettings sender, object args) =>
            DispatcherQueue.TryEnqueue(RefreshChartLabelPaint);

        private void Chart_ActualThemeChanged(FrameworkElement sender, object args) =>
            RefreshChartLabelPaint();

        private void RefreshChartLabelPaint()
        {
            if (_disposed || UsageChartLive is not { IsLoaded: true, XAxes: { } xAxes, YAxes: { } yAxes }) return;
            var ink = UsageChartLive.ActualTheme == ElementTheme.Dark ? SKColors.White : SKColors.Black;
            if (_chartTheme?.HighContrast == true)
            {
                var color = _chartColors.UIElementColor(UIElementType.WindowText);
                ink = new SKColor(color.R, color.G, color.B);
            }

            foreach (var axis in xAxes.Concat(yAxes))
            {
                if (axis.LabelsPaint is not SolidColorPaint paint || paint.Color != ink)
                    axis.LabelsPaint = new SolidColorPaint(ink);
            }
        }

        // ---------------- Restored helper methods ----------------
        private void CleanupSystemProcesses()
        {
            if (_usageRecords == null) return;
            var toRemove = _usageRecords.Where(DashboardUsage.IsShortIgnoredRow).ToList();
            foreach (var rec in toRemove) _usageRecords.Remove(rec);
        }

        private void UpdateAveragePanel(TimeSpan average)
        {
            if (AveragePanel == null || DailyAverage == null) return;

            DailyAverage.Text = TimeFormatter.FormatTimeSpan(average);

            // Always show average panel for multi-day views
            AveragePanel.Visibility = Visibility.Visible;
        }

        private enum HistoryState { Loading, Ready, Failed }

        private bool CanRefreshHistory => IsDashboardVisible && !_isReloading && HistoryDashboard.Visibility == Visibility.Visible;

        private Visibility EmptyListVisibility(int count) =>
            count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private void ShowHistory(HistoryState state)
        {
            _isReloading = state == HistoryState.Loading;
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

        // ---------------- AppWindow helpers ----------------
        private Microsoft.UI.Windowing.AppWindow GetAppWindowForCurrentWindow()
        {
            IntPtr hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var wndId   = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hWnd);
            return Microsoft.UI.Windowing.AppWindow.GetFromWindowId(wndId);
        }

        private void AppWindow_Closing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
        {
            // Hide instead of close
            args.Cancel = true;
            sender.Hide();
            UpdateDashboardVisibility();
        }

        private void Window_Closed(object sender, Microsoft.UI.Xaml.WindowEventArgs args)
        {
            // Delegate to Dispose logic already in Logic partial
            Dispose();
        }

        // ---------------- Additional UI helpers migrated from MainWindow.xaml.cs ----------------
        private void UpdateChartViewMode(List<AppUsageRecord> visits)
        {
            var today = DateTime.Today;
            var date = _viewModel.SelectedDate;
            _viewModel.CurrentChartViewMode = _viewModel.IsDateRangeSelected
                ? ChartViewMode.Daily
                : ChartViewMode.Hourly;

            if (ViewModeLabel != null) ViewModeLabel.Text = _viewModel.ChartViewModeLabel;
            if (ViewModePanel != null)
                ViewModePanel.Visibility = _viewModel.IsDateRangeSelected || date == today || date == today.AddDays(-1)
                    ? Visibility.Collapsed
                    : Visibility.Visible;

            UpdateUsageChart(visits);
        }

        private void UpdatePeriodCaptions()
        {
            var today = DateTime.Today;
            _dateLabelsDay = today;
            var start = _viewModel.SelectedDate.Date;
            var end = _viewModel.SelectedEndDate?.Date;
            var dates = DatePickerPopup.FormatPeriod(start, end);

            DatePickerButton.Content = DatePickerPopup.GetPresetLabel(start, end, today, _datePickerPopup?.CommittedPreset) ?? dates;
            SummaryTitle.Text = end.HasValue ? "Screen Time Summary" : "Daily Screen Time Summary";
            DateDisplay.Text = dates;
        }

        private void RefreshPeriodCaptionsForNewDay()
        {
            if (_dateLabelsDay == DateTime.Today) return;

            UpdatePeriodCaptions();
            if (_viewModel.IsDateRangeSelected && CanRefreshHistory && _loadedDashboardVisits != null)
                UpdateUsageChart();
        }

        // Helper returns the date-span currently shown in the UI
        private (DateTime Start, DateTime End) GetCurrentViewDateRange()
        {
            if (_viewModel?.IsDateRangeSelected == true && _viewModel.SelectedEndDate != null)
            {
                return (_viewModel.SelectedDate.Date, _viewModel.SelectedEndDate.Value.Date);
            }

            return (_viewModel?.SelectedDate.Date ?? DateTime.Today, _viewModel?.SelectedDate.Date ?? DateTime.Today);
        }

        private void UpdateSummaryTab(DashboardUsage usage, string total)
        {
            try
            {
                // Update summary UI – total screen time block
                if (TotalScreenTime != null)
                {
                    TotalScreenTime.Text = total;
                }

                if (IdleRow != null && IdleTimeValue != null)
                {
                    if (usage.IdleTotal.TotalSeconds >= 5)
                    {
                        IdleRow.Visibility = Visibility.Visible;
                        IdleTimeValue.Text = TimeFormatter.FormatTimeSpan(usage.IdleTotal);
                    }
                    else
                    {
                        IdleRow.Visibility = Visibility.Collapsed;
                    }
                }

                if (_viewModel.ShowAppTotals) UpdateRankedApps(DashboardUsage.ListedApps(usage.Visits));
                var mostUsed = DashboardUsage.RankApps(usage.ActiveVisits).FirstOrDefault();

                if (mostUsed.Record is { } mostUsedApp)
                {
                    if (MostUsedApp != null)       MostUsedApp.Text  = mostUsedApp.DisplayName;
                    if (MostUsedAppTime != null)   MostUsedAppTime.Text = TimeFormatter.FormatTimeSpan(mostUsed.Duration);

                    if (MostUsedAppIcon != null)
                    {
                        if (MostUsedAppIcon.DataContext is AppUsageRecord displayed &&
                            string.Equals(ApplicationNameNormalizer.NormalizeProcessName(displayed.ProcessName),
                                mostUsed.ProcessName, StringComparison.OrdinalIgnoreCase))
                        {
                            displayed.LoadAppIconIfNeeded(mostUsedApp);
                        }
                        else
                        {
                            mostUsedApp.LoadAppIconIfNeeded();
                            MostUsedAppIcon.DataContext = mostUsedApp;
                        }
                    }
                    if (MostUsedPlaceholderIcon != null) MostUsedPlaceholderIcon.Visibility = Visibility.Collapsed;
                }
                else
                {
                    if (MostUsedApp != null)       MostUsedApp.Text = "None";
                    if (MostUsedAppTime != null)   MostUsedAppTime.Text = TimeFormatter.FormatTimeSpan(TimeSpan.Zero);
                    if (MostUsedAppIcon != null) MostUsedAppIcon.DataContext = null;
                    if (MostUsedPlaceholderIcon != null) MostUsedPlaceholderIcon.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex)
            {
                App.LogException("Updating the usage summary failed", ex);
            }
        }

        // ---------------- UI refresh & tracking events migrated from XAML partial ----------------
        private void UpdateDashboardTimer()
        {
            bool shouldRun = _dashboardVisible || _trackingService.IsTracking;
            if (_updateTimer.IsEnabled == shouldRun) return;
            if (shouldRun) _updateTimer.Start();
            else _updateTimer.Stop();
        }

        private async void UpdateTimer_Tick(object? sender, object e)
        {
            try
            {
                if (_disposed || _usageRecords == null) return;
                if (_dashboardVisible && IsDashboardVisible) RefreshPeriodCaptionsForNewDay();
                if (!_trackingService.IsTracking) return;

                _tickCount++;
                if (CanRefreshHistory)
                {
                    int chartRefreshInterval = _viewModel.IsDateRangeSelected ? 10 : 5;
                    if (_tickCount % chartRefreshInterval == 0 && _isChartDirty) DoChartRefresh();

                    if (_tickCount % 30 == 0) DoIconRetry();
                }

                if (_tickCount % 300 == 0) await DoPeriodicMaintenanceAsync();
            }
            catch (Exception ex)
            {
                App.LogException("Updating the dashboard timer failed", ex);
            }
        }

        private bool CanRefreshAfterDrain => !_exitCommitted &&
            (_trackingPauseReasons & (TrackingPauseReason.Resetting | TrackingPauseReason.Exiting)) == 0;

        private void DoChartRefresh()
        {
            if (_disposed || !_dashboardVisible || !CanRefreshHistory) return;

            _isChartDirty = false;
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
            var mode = _viewModel.CurrentChartViewMode;

            // Run heavy chart work at idle priority to keep UI responsive
            if (DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
            {
                try
                {
                    if (!IsCurrentUsageView(revision) || !CanRefreshHistory || _chartRefreshRequested ||
                        _chartRevision != chartRevision || GetCurrentViewDateRange() != (start, end) ||
                        _viewModel.CurrentChartViewMode != mode)
                        return;

                    var refused = _terminalReportSlices.ToArray();
                    var isRange = _viewModel.IsDateRangeSelected;
                    var refreshDay = !isRange && start == DateTime.Today;
                    var refreshHistory = _historicalReportDirty;
                    var refreshRows = refreshDay || refreshHistory;
                    var evidence = refreshRows || _unconfirmedReportSlices.Count > 0
                        ? new UsageReportEvidence(_unconfirmedReportSlices, refused) : null;
                    var finalizedRevision = Volatile.Read(ref _finalizedReportRevision);
                    var reconcile = refreshHistory || refused.Length > 0;
                    if (reconcile && !CanRefreshAfterDrain) return;
                    _reconcilingReport = reconcile;
                    var readEnd = mode == ChartViewMode.Hourly ? start : end;
                    var report = await Task.Run<(List<AppUsageRecord>? Rows, List<AppUsageRecord>? Visits)>(() =>
                    {
                        if (!_dashboardVisible || !IsCurrentUsageView(revision) || _databaseService is not { } database)
                            return (null, null);
                        if (refreshRows || reconcile)
                        {
                            var full = ReadSelectedReport(start, end, isRange, includeLive: true, evidence!, onlyListIfMissing: !refreshRows);
                            return full is { } present ? (present.Rows, present.Visits) : (null, null);
                        }
                        var snapshot = UsageReportSnapshot.Capture(_trackingService, _sliceWriter, start, readEnd, evidence: evidence);
                        return (null, database.GetDashboardRecordsWithLive(start, readEnd, snapshot));
                    });

                    if (!IsCurrentUsageView(revision) || !CanRefreshHistory || _chartRefreshRequested ||
                        (reconcile && !CanRefreshAfterDrain) ||
                        _chartRevision != chartRevision || GetCurrentViewDateRange() != (start, end) ||
                        _viewModel.CurrentChartViewMode != mode)
                        return;

                    if (report.Visits == null) return;
                    if (refreshDay && Volatile.Read(ref _finalizedReportRevision) != finalizedRevision)
                    {
                        _chartRefreshRequested = true;
                        return;
                    }
                    _historicalReportDirty = false;
                    _terminalReportSlices.ExceptWith(refused);
                    if (report.Rows != null)
                        PublishReportRows(report.Rows, evidence!, isRange, preserveDayRows: !isRange && refreshRows);
                    else if (evidence != null)
                        _unconfirmedReportSlices.ExceptWith(evidence.Committed);
                    UpdateUsageChart(report.Visits);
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
            if (ranked && _loadedDashboardVisits is { } loaded && GetCurrentViewDateRange() == (loaded.Start, loaded.End))
            {
                var usage = DashboardUsage.Calculate(loaded.Records, loaded.Start, loaded.End, DateTime.Now);
                UpdateRankedApps(DashboardUsage.ListedApps(usage.Visits));
            }
            _viewModel.ShowAppTotals = ranked;
        }

        private void UpdateRankedApps(IEnumerable<(string ProcessName, AppUsageRecord Record, TimeSpan Duration)> apps) =>
            UpdateAppTotals(_viewModel.RankedApps, apps);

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
            if (MostUsedAppIcon?.DataContext is AppUsageRecord displayed)
                displayed.LoadAppIconIfNeeded();

            foreach (var rec in _viewModel.ListedRecords)
                rec.LoadAppIconIfNeeded();
        }

        private void TrackingService_UsageRecordUpdated(object? sender, AppUsageRecord record)
        {
            var revision = _usageViewRevision;
            if (_disposed || !_dashboardVisible) return;
            if (record.EndTime.HasValue)
                Interlocked.Increment(ref _finalizedReportRevision);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsCurrentUsageView(revision) || !CanRefreshHistory) return;

                try
                {
                    var (start, end) = GetCurrentViewDateRange();
                    var today = DateTime.Today;
                    if (today < start || today > end || record.Date.Date < start || record.Date.Date > end) return;

                    if (ProcessFilter.ShouldIgnoreProcess(record.ProcessName)) return;

                    if (_viewModel.IsDateRangeSelected)
                        UpdateOrAddLiveRecord(record);
                    else
                        _isChartDirty = true;
                }
                catch (Exception ex)
                {
                    App.LogException("Updating a live usage row failed", ex);
                }
            });
        }

        // Helper: update or insert a live record without rebuilding the entire list (reduces flicker)
        private void UpdateOrAddLiveRecord(AppUsageRecord record)
        {
            ApplicationProcessingHelper.ProcessApplicationRecord(record);

            var existing = _usageRecords.FirstOrDefault(r =>
                r.ProcessName.Equals(record.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                r.StartTime == record.StartTime);
            if (existing is { Id: not 0 }) return;
            bool isFocused = record.IsFocused && _trackingService?.IsTracking == true;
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
                foreach (var row in _usageRecords)
                    if (row.IsFocused && !ReferenceEquals(row, existing))
                        row.IsFocused = false;
            }

            if (existing == null && DashboardUsage.IsListed(record))
            {
                record.IsFocused = isFocused;
                record.LoadAppIconIfNeeded();
                _usageRecords.Add(record);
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

            _isChartDirty = true;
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
            if (_disposed || !_dashboardVisible) return;
            var revision = _usageViewRevision;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsCurrentUsageView(revision) || !_dashboardVisible || !CanRefreshAfterDrain) return;
                var (start, end) = GetCurrentViewDateRange();
                if (slice.Date < start || slice.Date > end || slice.Date == DateTime.Today) return;

                _historicalReportDirty = true;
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
} 
