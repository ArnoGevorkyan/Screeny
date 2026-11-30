using ScreenTimeTracker.Models;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Windowing;
using System.Linq;
using System;
using ScreenTimeTracker.Helpers;
using System.Collections.Generic;
using ScreenTimeTracker.Services;
using System.Collections.ObjectModel;

namespace ScreenTimeTracker
{
    // This partial class will eventually contain all UI event handlers and helper methods that directly
    // manipulate XAML elements. It is empty for now so we can migrate code incrementally without breaking
    // compilation.
    public sealed partial class MainWindow
    {
        private volatile int _usageViewRevision;
        private int _chartRevision;
        private bool _chartRefreshPending;
        private bool _chartRefreshRequested;
        private bool _reconcilingReport;
        private readonly HashSet<StoredUsageSliceKey> _unconfirmedReportSlices = [];
        private readonly HashSet<StoredUsageSliceKey> _terminalReportSlices = [];
        private (string Process, DateTime Start)? _listedOpenVisit;
        private volatile bool _dashboardVisible;
        private (DateTime Start, DateTime End, List<AppUsageRecord> Records)? _loadedDashboardVisits;

        private int InvalidateUsageView()
        {
            _loadedDashboardVisits = null;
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
            _isChartDirty = false;
            if (visible && (_isReloading || CanRefreshHistory))
                LoadCurrentSelection(restoring: !_isReloading);
        }

        private void RestoreCachedDashboard()
        {
            if (_loadedDashboardVisits is { Records.Count: 0 }) UpdateUsageChart();
            else DoIconRetry();
        }

        private void LoadCurrentSelection(bool restoring)
        {
            if (_viewModel.SelectedEndDate is DateTime end)
            {
                if (ViewModeLabel != null) ViewModeLabel.Text = "Daily View";
                if (ViewModePanel != null) ViewModePanel.Visibility = Visibility.Collapsed;
                LoadRecordsForDateRange(_viewModel.SelectedDate, end, restoring);
            }
            else
                LoadRecordsForDate(_viewModel.SelectedDate, passive: restoring);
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
                usage.Visits,
                _viewModel.CurrentChartViewMode,
                _viewModel.CurrentTimePeriod,
                _viewModel.SelectedDate,
                _viewModel.SelectedEndDate);

            var total = TimeUtil.FormatTimeSpan(usage.Total);
            if (ChartTimeValue != null)
            {
                ChartTimeValue.Text = total;
            }
            UpdateSummaryTab(usage.Visits, total);
            if (_viewModel.IsDateRangeSelected)
                UpdateAveragePanel(usage.DailyAverage);
        }

        // ---------------- Restored helper methods ----------------
        private void CleanupSystemProcesses()
        {
            // Simplified cleanup: keep only non-system processes or duration >=10s
            if (_usageRecords == null) return;
            var toRemove = _usageRecords.Where(r => Models.ProcessFilter.ShouldIgnoreProcess(r.ProcessName) && r.Duration.TotalSeconds < 10).ToList();
            foreach (var rec in toRemove) _usageRecords.Remove(rec);
        }

        private void UpdateAveragePanel(TimeSpan average)
        {
            if (AveragePanel == null || DailyAverage == null) return;

            DailyAverage.Text = TimeUtil.FormatTimeSpan(average);

            // Always show average panel for multi-day views
            AveragePanel.Visibility = Visibility.Visible;
        }

        private void UpdateViewModeAndChartForDateRange(List<AppUsageRecord> visits)
        {
            // Minimal version: force weekly period & daily chart view then refresh
            _viewModel.CurrentTimePeriod = TimePeriod.Weekly;
            _viewModel.CurrentChartViewMode = ChartViewMode.Daily;
            UpdateUsageChart(visits);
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
        private void UpdateChartViewMode(List<AppUsageRecord>? hourlyRecords = null)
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

            UpdateUsageChart(hourlyRecords);
        }

        private void UpdatePeriodCaptions()
        {
            var start = _viewModel.SelectedDate.Date;
            var end = _viewModel.SelectedEndDate?.Date;
            var dates = start.ToString("MMM d, yyyy");
            if (end is DateTime last && last != start)
            {
                var first = start.ToString(start.Year == last.Year ? "MMM d" : "MMM d, yyyy");
                dates = $"{first} – {last:MMM d, yyyy}";
            }

            DatePickerButton.Content = _datePickerPopup?.CommittedLabel ?? DatePickerPopup.GetPresetLabel(start, end, DateTime.Today) ?? dates;
            SummaryTitle.Text = end.HasValue ? "Screen Time Summary" : "Daily Screen Time Summary";
            DateDisplay.Text = dates;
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

        private void UpdateSummaryTab(IEnumerable<AppUsageRecord> visits, string total)
        {
            try
            {
                // Update summary UI – total screen time block
                if (TotalScreenTime != null)
                {
                    TotalScreenTime.Text = total;
                }

                // Compute idle time and update IdleRow visibility
                // Calculate idle time from any processes that start with "Idle" 
                var idleTotal = visits
                                    .Where(r => r.ProcessName.StartsWith("Idle", StringComparison.OrdinalIgnoreCase))
                                    .Aggregate(TimeSpan.Zero, (sum, r) => sum + r.Duration);

                if (IdleRow != null && IdleTimeValue != null)
                {
                    if (idleTotal.TotalSeconds >= 5)
                    {
                        IdleRow.Visibility = Visibility.Visible;
                        IdleTimeValue.Text = TimeUtil.FormatTimeSpan(idleTotal);
                    }
                    else
                    {
                        IdleRow.Visibility = Visibility.Collapsed;
                    }
                }

                if (_viewModel.ShowAppTotals) UpdateRankedApps(DashboardUsage.ListedApps(visits));
                var mostUsed = DashboardUsage.RankApps(visits).FirstOrDefault();

                if (mostUsed.Record is { } mostUsedApp)
                {
                    if (MostUsedApp != null)       MostUsedApp.Text  = mostUsedApp.DisplayName;
                    if (MostUsedAppTime != null)   MostUsedAppTime.Text = TimeUtil.FormatTimeSpan(mostUsed.Duration);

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
                    if (MostUsedAppTime != null)   MostUsedAppTime.Text = TimeUtil.FormatTimeSpan(TimeSpan.Zero);
                    if (MostUsedAppIcon != null) MostUsedAppIcon.DataContext = null;
                    if (MostUsedPlaceholderIcon != null) MostUsedPlaceholderIcon.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error updating summary tab: {ex.Message}");
            }
        }

        // ---------------- UI refresh & tracking events migrated from XAML partial ----------------
        private void UpdateTimer_Tick(object? sender, object e)
        {
            try
            {
                if (_disposed || _usageRecords == null) return;
                _tickCount++;
                if (CanRefreshHistory)
                {
                    if (_trackingService.IsTracking) DoLiveUpdates();

                    int chartRefreshInterval = _viewModel.IsDateRangeSelected && _trackingService.IsTracking ? 10 : 5;
                    if (_tickCount % chartRefreshInterval == 0 && _isChartDirty) DoChartRefresh();

                    if (_tickCount % 30 == 0) DoIconRetry();
                }

                if (_tickCount % 300 == 0) DoAutoSave();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error in UpdateTimer_Tick: {ex.Message}");
            }
        }

        private void DoLiveUpdates()
        {
            var (start, end) = GetCurrentViewDateRange();
            var today = DateTime.Today;
            if (today < start || today > end) return;

            _usageRecords.FirstOrDefault(r => r.IsFocused)?.RaiseDurationChanged();
            if (_tickCount % 15 == 0) _isChartDirty = true;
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
                    var evidence = _unconfirmedReportSlices.Count > 0 ? new UsageReportEvidence(_unconfirmedReportSlices, refused) : null;
                    var reconcile = refused.Length > 0;
                    if (reconcile && !CanRefreshAfterDrain) return;
                    _reconcilingReport = reconcile;
                    var isRange = _viewModel.IsDateRangeSelected;
                    var readEnd = mode == ChartViewMode.Hourly ? start : end;
                    var report = await Task.Run<(List<AppUsageRecord>? Rows, List<AppUsageRecord>? Visits)>(() =>
                    {
                        if (!_dashboardVisible || !IsCurrentUsageView(revision) || _databaseService is not { } database)
                            return (null, null);
                        if (reconcile)
                        {
                            var full = ReadSelectedReport(start, end, isRange, includeLive: true, evidence!, onlyListIfMissing: true);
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
                    _terminalReportSlices.ExceptWith(refused);
                    if (report.Rows != null)
                        PublishReportRows(report.Rows, evidence!, isRange);
                    else if (evidence != null)
                        _unconfirmedReportSlices.ExceptWith(evidence.Committed);
                    UpdateUsageChart(report.Visits);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Error in chart refresh: {ex.Message}");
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

        private void UpdateRankedApps(IEnumerable<(string ProcessName, AppUsageRecord Record, TimeSpan Duration)> apps)
        {
            var displayed = _viewModel.RankedApps;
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
            try
            {
                if (MostUsedAppIcon?.DataContext is AppUsageRecord displayed)
                    displayed.LoadAppIconIfNeeded();

                foreach (var rec in _viewModel.ListedRecords)
                {
                    rec.LoadAppIconIfNeeded();
                }
            }
            catch (Exception ex) 
            { 
                System.Diagnostics.Debug.WriteLine($"Error loading missing icons: {ex.Message}");
            }
        }

        private void TrackingService_UsageRecordUpdated(object? sender, AppUsageRecord record)
        {
            var revision = _usageViewRevision;
            if (_disposed || !_dashboardVisible) return;
            try
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!IsCurrentUsageView(revision) || !CanRefreshHistory) return;

                    try
                    {
                        var (start, end) = GetCurrentViewDateRange();
                        var today = DateTime.Today;
                        if (today < start || today > end || record.Date.Date < start || record.Date.Date > end) return;

                        var currentProcessName = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
                        if (record.ProcessName.Equals(currentProcessName, StringComparison.OrdinalIgnoreCase)) return;
                        if (ProcessFilter.ShouldIgnoreProcess(record.ProcessName)) return;

                        UpdateOrAddLiveRecord(record);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Error in UsageRecordUpdated handler: {ex.Message}");
                    }
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error queuing live usage record: {ex.Message}");
            }
        }

        // Helper: update or insert a live record without rebuilding the entire list (reduces flicker)
        private void UpdateOrAddLiveRecord(AppUsageRecord record)
        {
            ApplicationProcessingHelper.ProcessApplicationRecord(record);

            var existing = _usageRecords.FirstOrDefault(r =>
                r.ProcessName.Equals(record.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                (!_viewModel.IsDateRangeSelected || r.StartTime == record.StartTime));
            if (_viewModel.IsDateRangeSelected && existing is { Id: not 0 }) return;
            bool listed = existing != null || DashboardUsage.IsListed(record);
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
                        row.SetFocus(false);
            }

            if (existing == null && listed)
            {
                record.IsFocused = isFocused;
                if (isFocused) record.SetFocus(true);
                record.LoadAppIconIfNeeded();
                _usageRecords.Add(record);
            }
            else if (existing != null)
            {
                if (!isFocused && existing.IsFocused) existing.SetFocus(false);

                if (existing.StartTime == record.StartTime && record.EndTime.HasValue)
                {
                    contributes |= existing.Duration != record.Duration || existing.EndTime != record.EndTime;
                    existing._accumulatedDuration = record.Duration;
                    existing.EndTime = record.EndTime;
                }
                else if (!existing.IsFocused && record.Duration > existing.Duration)
                {
                    contributes = true;
                    existing._accumulatedDuration = record.Duration;
                }

                if (isFocused && !existing.IsFocused) existing.SetFocus(true);
                if (isFocused) existing.LoadAppIconIfNeeded(record);
                existing.RaiseDurationChanged();
            }

            if (!record.EndTime.HasValue && contributes && listed)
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

        // Helper: rebuild live records list for today (used on initial load)
        private void RefreshLiveRecords()
        {
            try
            {
                var visits = new List<AppUsageRecord>();
                var today = DateTime.Today;
                var snapshot = UsageReportSnapshot.Capture(_trackingService, _sliceWriter, today, today);
                var live = _databaseService?.GetDetailRecordsWithLive(today, snapshot, visits) ?? new List<AppUsageRecord>();
                _usageRecords.Clear();
                foreach (var r in live.OrderByDescending(r => r.Duration))
                {
                    r.LoadAppIconIfNeeded();
                    _usageRecords.Add(r);
                }

                // Ensure chart and summary refresh
                _isChartDirty = true;
                UpdateUsageChart(visits);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error in RefreshLiveRecords: {ex.Message}");
            }
        }

        private void TrackingService_UsageSliceFinalized(object? sender, UsageSlice slice)
        {
            _sliceWriter.Enqueue(slice);
        }

        private void ReportPersistenceHealth(PersistenceHealthStatus health, bool drained, UsageSlice? refused)
        {
            var revision = _usageViewRevision;
            try
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_disposed) return;

                    try
                    {
                        if (_viewModel.PersistenceHealth != health)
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
                        System.Diagnostics.Debug.WriteLine($"Error notifying persistence health: {ex.Message}");
                    }
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error queuing persistence health: {ex.Message}");
            }
        }
    }
} 
