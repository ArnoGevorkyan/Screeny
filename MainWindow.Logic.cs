using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using ScreenTimeTracker.Models;
using System.Linq;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Collections.Generic;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Helpers;

namespace ScreenTimeTracker
{
    // This partial class will gradually absorb lifecycle logic, services, timers, and power-event handling
    // migrated out of the original MainWindow.xaml.cs. For now it is an empty placeholder to keep the project
    // compiling while we refactor incrementally.
    public sealed partial class MainWindow
    {
        // ---------------- Power-notification plumbing ----------------
        // These were moved out of the giant code-behind to keep UI file lean.
        
        private void RegisterPowerNotifications()
        {
            if (_hWnd == IntPtr.Zero)
            {
                System.Diagnostics.Debug.WriteLine("Cannot register power notifications: HWND is zero.");
                return;
            }

            try
            {
                Guid consoleGuid = GuidConsoleDisplayState; // Need local copy for ref parameter
                _hConsoleDisplayState = RegisterPowerSettingNotification(_hWnd, ref consoleGuid, DEVICE_NOTIFY_WINDOW_HANDLE);
                if (_hConsoleDisplayState == IntPtr.Zero)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to register for GuidConsoleDisplayState. Error: {Marshal.GetLastWin32Error()}");
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine("Successfully registered for GuidConsoleDisplayState.");
                }

                Guid awayGuid = GuidSystemAwayMode; // Need local copy for ref parameter
                _hSystemAwayMode = RegisterPowerSettingNotification(_hWnd, ref awayGuid, DEVICE_NOTIFY_WINDOW_HANDLE);
                if (_hSystemAwayMode == IntPtr.Zero)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to register for GuidSystemAwayMode. Error: {Marshal.GetLastWin32Error()}");
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine("Successfully registered for GuidSystemAwayMode.");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error registering power notifications: {ex.Message}");
            }
        }

        private void UnregisterPowerNotifications()
        {
            try
            {
                if (_hConsoleDisplayState != IntPtr.Zero)
                {
                    if (UnregisterPowerSettingNotification(_hConsoleDisplayState))
                        System.Diagnostics.Debug.WriteLine("Successfully unregistered GuidConsoleDisplayState.");
                    else
                        System.Diagnostics.Debug.WriteLine($"Failed to unregister GuidConsoleDisplayState. Error: {Marshal.GetLastWin32Error()}");
                    _hConsoleDisplayState = IntPtr.Zero;
                }
                if (_hSystemAwayMode != IntPtr.Zero)
                {
                    if (UnregisterPowerSettingNotification(_hSystemAwayMode))
                        System.Diagnostics.Debug.WriteLine("Successfully unregistered GuidSystemAwayMode.");
                    else
                        System.Diagnostics.Debug.WriteLine($"Failed to unregister GuidSystemAwayMode. Error: {Marshal.GetLastWin32Error()}");
                    _hSystemAwayMode = IntPtr.Zero;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error unregistering power notifications: {ex.Message}");
            }
        }

        // ---------------- Lifecycle & disposal ----------------
        public void Dispose()
        {
            if (!_disposed)
            {
                // Dispose Tray Icon Helper FIRST to remove icon
                _trayIconHelper?.Dispose();

                // Unregister power notifications
                UnregisterPowerNotifications();

                // Restore original window procedure
                RestoreWindowProc();

                // Unsubscribe from AppWindow event
                if (_appWindow != null)
                {
                    _appWindow.Closing -= AppWindow_Closing;
                    _appWindow.Changed -= AppWindow_Changed;
                }

                // Stop services
                _trackingService?.StopTracking();
                _updateTimer?.Stop();
                if ((_trackingPauseReasons & TrackingPauseReason.Exiting) == 0)
                    _sliceWriter.WaitForDrainAsync().GetAwaiter().GetResult();
                var (unsaved, lost) = _sliceWriter.Stop();
                if (unsaved > 0)
                    App.WriteToLog($"Screeny closed with {unsaved} unsaved finalized usage slices.");
                if (lost && _viewModel.PersistenceHealth != PersistenceHealthStatus.HistoryIncomplete)
                    App.WriteToLog("One or more finalized usage slices could not be saved.");

                // Clear collections
                _usageRecords?.Clear();

                // Dispose services
                _trackingService?.Dispose();
                _databaseService?.Dispose();

                // Remove event handlers
                if (_updateTimer != null) _updateTimer.Tick -= UpdateTimer_Tick;
                if (_trackingService != null)
                {
                    _trackingService.UsageRecordUpdated -= TrackingService_UsageRecordUpdated;
                    _trackingService.UsageSliceFinalized -= TrackingService_UsageSliceFinalized;
                }
                if (Content is FrameworkElement root) root.Loaded -= MainWindow_Loaded;
                if (_trayIconHelper != null)
                {
                    _trayIconHelper.ShowClicked -= TrayIcon_ShowClicked;
                    _trayIconHelper.ExitClicked -= TrayIcon_ExitClicked;
                }

                _disposed = true;
            }
        }

        private void DoAutoSave()
        {
            try
            {
                _autoSaveCycleCount++;
                if (_autoSaveCycleCount >= 12 && _databaseService != null)
                {
                    _autoSaveCycleCount = 0;
                    Task.Run(() =>
                    {
                        try
                        {
                            _databaseService.PerformDatabaseMaintenance();
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"Error during database maintenance: {ex.Message}");
                        }
                    });
                }

                if (!CanRefreshHistory) return;
                CleanupSystemProcesses();
                if (_viewModel.SelectedDate.Date == DateTime.Now.Date && _viewModel.CurrentTimePeriod == TimePeriod.Daily)
                {
                    ++_usageViewRevision;
                    LoadRecordsForDate(_viewModel.SelectedDate, passive: true);
                }
                else
                {
                    UpdateUsageChart();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error in auto-save: {ex}");
            }
        }

        [Flags]
        private enum TrackingPauseReason
        {
            None = 0,
            DisplayOff = 1,
            AwayMode = 2,
            Suspended = 4,
            Resetting = 8,
            Exiting = 16
        }

        private bool _trackingRequested;
        private TrackingPauseReason _trackingPauseReasons;

        private void SetTrackingRequested(bool requested)
        {
            ThrowIfDisposed();
            _trackingRequested = requested;
            ToolTipService.SetToolTip(TrackingStatusButton, requested ? "Pause tracking" : "Resume tracking");

            try
            {
                UpdateTrackingState();
            }
            catch (Exception ex) when (requested)
            {
                System.Diagnostics.Debug.WriteLine($"Error starting tracking: {ex.Message}");
                if (!_disposed && Content?.XamlRoot != null)
                {
                    var dialog = new ContentDialog
                    {
                        Title = "Error",
                        Content = $"Failed to start tracking: {ex.Message}",
                        CloseButtonText = "OK",
                        XamlRoot = Content.XamlRoot
                    };
                    _ = dialog.ShowAsync();
                }
            }
        }

        private void SetTrackingPauseReason(TrackingPauseReason reason, bool paused)
        {
            if (_disposed) return;

            if (paused) _trackingPauseReasons |= reason;
            else _trackingPauseReasons &= ~reason;

            UpdateTrackingState();
        }

        private void UpdateTrackingState()
        {
            bool trackingBlocked = _trackingPauseReasons != TrackingPauseReason.None;
            AutomationProperties.SetName(TrackingStatusButton, (_trackingRequested, trackingBlocked) switch
            {
                (true, false) => "Pause tracking",
                (false, false) => "Resume tracking",
                (true, true) => "Cancel pending tracking resume",
                (false, true) => "Resume tracking when available"
            });

            bool shouldTrack = _trackingRequested && !trackingBlocked;
            if (shouldTrack == _trackingService.IsTracking) return;

            try
            {
                if (shouldTrack) _trackingService.StartTracking();
                else _trackingService.StopTracking();
            }
            finally
            {
                bool isTracking = _trackingService.IsTracking;
                if (isTracking)
                {
                    _updateTimer.Start();
                }
                else
                {
                    _updateTimer.Stop();
                    foreach (var record in _usageRecords) record.SetFocus(false);
                }

                _viewModel.IsTracking = isTracking;
            }

            if ((_trackingPauseReasons & (TrackingPauseReason.Resetting | TrackingPauseReason.Exiting)) != 0) return;

            if (!_trackingService.IsTracking && CanRefreshHistory) CleanupSystemProcesses();
            DoChartRefresh();
        }

        // Helper to retrieve current live records for today
        private List<AppUsageRecord> GetLiveRecordsForToday()
        {
            return _trackingService?.GetRecords()
                       ?.Where(r => r.IsFromDate(DateTime.Today))
                       ?.ToList() ?? new List<AppUsageRecord>();
        }

        // ---------------- Data loading logic ----------------
        private void LoadRecordsForDate(DateTime date, bool passive = false)
        {
            bool hasPreviousView = passive && _loadedDashboardVisits != null;

            // Update header text (Today/Yesterday/etc.)
            if (DateDisplay != null)
            {
                var today = DateTime.Today;
                var yesterday = today.AddDays(-1);
                if (date == today)      DateDisplay.Text = "Today";
                else if (date == yesterday) DateDisplay.Text = "Yesterday";
                else DateDisplay.Text = date.ToString("MMMM d");
            }

            List<AppUsageRecord> records = new();
            List<AppUsageRecord>? hourlyRecords = null;
            var evidence = new UsageReportEvidence();
            try
            {
                switch (_viewModel.CurrentTimePeriod)
                {
                    case TimePeriod.Weekly:
                        var startOfWeek = date.AddDays(-(int)date.DayOfWeek);
                        var endOfWeek   = startOfWeek.AddDays(6);
                        records = BuildRecords(() => _databaseService!.GetDashboardRecordsWithLive(startOfWeek, endOfWeek,
                            UsageReportSnapshot.Capture(_trackingService, _sliceWriter, startOfWeek, endOfWeek, includeLive: false), includeAllStoredRows: true)
                            ?? throw new InvalidOperationException("History storage is unavailable."));
                        if (DateDisplay != null) DateDisplay.Text = $"{startOfWeek:MMM d} - {endOfWeek:MMM d}";
                        SummaryTitle.Text = "Weekly Screen Time Summary";
                        AveragePanel.Visibility = Visibility.Visible;
                        break;
                    case TimePeriod.Daily:
                    default:
                        var report = Task.Run(() => ReadSelectedReport(date, date, isRange: false, includeLive: true, evidence)).Result
                            ?? throw new InvalidOperationException("History storage is unavailable.");
                        records = report.Rows!;
                        hourlyRecords = report.Visits;
                        SummaryTitle.Text      = "Daily Screen Time Summary";
                        AveragePanel.Visibility = Visibility.Collapsed;
                        break;
                }

                PublishReportRows(records, evidence, isRange: false);

                if (hasPreviousView) UpdateUsageChart(hourlyRecords ?? records);
                else UpdateChartViewMode(hourlyRecords ?? records);
                ShowHistory(HistoryState.Ready);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error loading records: {ex.Message}");
                if (hasPreviousView)
                {
                    RestoreCachedDashboard();
                    return;
                }
                ShowHistory(HistoryState.Failed);
            }
        }

        // ---------------- Date range loading logic ----------------
        private void LoadRecordsForDateRange(DateTime startDate, DateTime endDate, bool restoring = false)
        {
            try
            {
                var evidence = new UsageReportEvidence();
                var report = Task.Run(() => ReadSelectedReport(startDate, endDate, isRange: true, includeLive: restoring, evidence)).Result
                    ?? throw new InvalidOperationException("History storage is unavailable.");
                PublishReportRows(report.Rows!, evidence, isRange: true);
                UpdateViewModeAndChartForDateRange(report.Visits);
                ShowHistory(HistoryState.Ready);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error loading records for date range: {ex.Message}");
                if (restoring && _loadedDashboardVisits != null)
                {
                    RestoreCachedDashboard();
                    return;
                }
                ShowHistory(HistoryState.Failed);
            }
        }

        private (List<AppUsageRecord>? Rows, List<AppUsageRecord> Visits)? ReadSelectedReport(
            DateTime start, DateTime end, bool isRange, bool includeLive, UsageReportEvidence evidence, bool onlyListIfMissing = false)
        {
            if (_databaseService is not { } database) return null;
            var snapshot = UsageReportSnapshot.Capture(_trackingService, _sliceWriter, start, end, includeLive, evidence);
            List<AppUsageRecord> visits = [];
            var records = isRange
                ? database.GetDashboardRecordsWithLive(start, end, snapshot, includeAllStoredRows: true, onlyListIfMissing: onlyListIfMissing)
                : database.GetDetailRecordsWithLive(start, snapshot, visits, requireHistory: true, onlyListIfMissing: onlyListIfMissing);
            if (isRange && records == null) return null;
            if (onlyListIfMissing && !evidence.HasMissing)
                return (null, isRange ? records! : visits);
            if (records == null) return null;
            if (isRange)
                foreach (var record in records)
                    ApplicationProcessingHelper.ProcessApplicationRecord(record);
            return (records, isRange ? records.Select(record => record.CreateSnapshot()).ToList() : visits);
        }

        private void PublishReportRows(List<AppUsageRecord> records, UsageReportEvidence evidence, bool isRange)
        {
            _usageRecords.Clear();
            foreach (var record in records.Where(r => !isRange || r.Id == 0 || r.EndTime.HasValue).OrderByDescending(r => r.Duration))
            {
                if (isRange && record.Id == 0 && record.IsFocused)
                {
                    record.EndTime = null;
                    record.SetFocus(true);
                }
                record.LoadAppIconIfNeeded();
                _usageRecords.Add(record);
            }

            CleanupSystemProcesses();
            _unconfirmedReportSlices.Clear();
            _terminalReportSlices.Clear();
            _listedOpenVisit = evidence.ListedOpenVisit;
            foreach (var row in _usageRecords)
            {
                if (row.PendingReportKeys is not { } keys) continue;
                _unconfirmedReportSlices.UnionWith(keys);
                row.PendingReportKeys = null;
            }
        }

        /// <summary>
        /// Calculates the total active time covered by a set of records, merging overlapping intervals so time isn't double-counted.
        /// </summary>
        private TimeSpan CalculateTotalActiveTime(List<AppUsageRecord> records)
        {
            var intervals = records
                .Select(r => new { Start = r.StartTime, End = r.StartTime + r.Duration })
                .Where(iv => iv.End > iv.Start)
                .OrderBy(iv => iv.Start)
                .ToList();

            var merged = new List<(DateTime Start, DateTime End)>();

            foreach (var iv in intervals)
            {
                if (!merged.Any() || iv.Start > merged.Last().End)
                {
                    merged.Add((iv.Start, iv.End));
                }
                else
                {
                    var last = merged[^1];
                    merged[^1] = (last.Start, iv.End > last.End ? iv.End : last.End);
                }
            }

            TimeSpan total = TimeSpan.Zero;
            foreach (var span in merged)
                total += span.End - span.Start;

            return total;
        }

        // ---------------- Utility helpers (non-UI) ----------------

        // -------------------------------------------------------------
        // Helper: build and canonicalise record list on a background thread
        // -------------------------------------------------------------
        private static List<AppUsageRecord> BuildRecords(Func<List<AppUsageRecord>> query)
        {
            return Task.Run(() =>
            {
                var list = query();
                foreach (var r in list)
                    ApplicationProcessingHelper.ProcessApplicationRecord(r);
                return list;
            }).Result;
        }
    }
} 
