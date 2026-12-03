using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using System.Threading.Tasks;
using ScreenTimeTracker.Models;
using System.Linq;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Collections.Generic;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Helpers;

namespace ScreenTimeTracker
{
    public sealed partial class MainWindow
    {
        private void RegisterPowerNotifications()
        {
            if (_hWnd == IntPtr.Zero)
            {
                App.WriteToLog("Power notification registration failed: no window handle.");
                return;
            }

            _hConsoleDisplayState = RegisterPowerNotification(GuidConsoleDisplayState, "display state");
            _hSystemAwayMode = RegisterPowerNotification(GuidSystemAwayMode, "away mode");
        }

        private IntPtr RegisterPowerNotification(Guid setting, string name)
        {
            var handle = RegisterPowerSettingNotification(_hWnd, ref setting, DEVICE_NOTIFY_WINDOW_HANDLE);
            if (handle == IntPtr.Zero)
                App.WriteToLog($"Power notification registration failed for {name} (Win32 error {Marshal.GetLastWin32Error()}).");
            return handle;
        }

        private static void UnregisterPowerNotification(ref IntPtr handle, string name)
        {
            if (handle == IntPtr.Zero) return;
            if (!UnregisterPowerSettingNotification(handle))
                App.WriteToLog($"Power notification unregistration failed for {name} (Win32 error {Marshal.GetLastWin32Error()}).");
            handle = IntPtr.Zero;
        }

        // ---------------- Lifecycle & disposal ----------------
        public void Dispose()
        {
            if (!_disposed)
            {
                // Dispose Tray Icon Helper FIRST to remove icon
                _trayIconHelper?.Dispose();

                // Unregister power notifications
                UnregisterPowerNotification(ref _hConsoleDisplayState, "display state");
                UnregisterPowerNotification(ref _hSystemAwayMode, "away mode");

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

        private async Task DoPeriodicMaintenanceAsync()
        {
            _autoSaveCycleCount++;
            if (_autoSaveCycleCount >= 12 && _databaseService != null)
            {
                _autoSaveCycleCount = 0;
                _ = Task.Run(() =>
                {
                    try
                    {
                        _databaseService.PerformDatabaseMaintenance();
                    }
                    catch (Exception ex)
                    {
                        App.LogException("Database maintenance failed", ex);
                    }
                });
            }

            if (!CanRefreshHistory) return;
            CleanupSystemProcesses();
            if (_viewModel.SelectedDate.Date == DateTime.Today && !_viewModel.IsDateRangeSelected)
            {
                ++_usageViewRevision;
                await LoadCurrentSelectionAsync(restoring: true);
            }
            else
                UpdateUsageChart();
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
                App.LogException("Starting tracking failed", ex);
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
            AutomationProperties.SetHelpText(TrackingStatusButton, (_trackingRequested, trackingBlocked) switch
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

        private async Task LoadCurrentSelectionAsync(bool restoring)
        {
            var revision = _usageViewRevision;
            var chartRevision = _chartRevision;
            var (start, end) = GetCurrentViewDateRange();
            var isRange = _viewModel.IsDateRangeSelected;
            var hasPreviousView = restoring && _loadedDashboardVisits != null;
            var includeLive = !isRange || restoring;
            var today = DateTime.Today;
            var readLive = includeLive && today >= start && today <= end;
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    var finalizedRevision = Volatile.Read(ref _finalizedReportRevision);
                    var evidence = new UsageReportEvidence();
                    var report = await Task.Run(() => ReadSelectedReport(start, end, isRange, includeLive, evidence))
                        ?? throw new InvalidOperationException("History storage is unavailable.");
                    if (!IsCurrentUsageView(revision)) return;
                    if (hasPreviousView && _chartRevision != chartRevision) return;
                    if (readLive && Volatile.Read(ref _finalizedReportRevision) != finalizedRevision)
                    {
                        _isChartDirty = true;
                        if (hasPreviousView) return;
                        if (attempt == 0) continue;
                    }

                    PublishReportRows(report.Rows!, evidence, isRange);
                    if (hasPreviousView) UpdateUsageChart(report.Visits);
                    else UpdateChartViewMode(report.Visits);
                    ShowHistory(HistoryState.Ready);
                    return;
                }
            }
            catch (Exception ex)
            {
                App.LogException("Loading the selected usage report failed", ex);
                if (!IsCurrentUsageView(revision)) return;
                if (hasPreviousView) RestoreCachedDashboard();
                else ShowHistory(HistoryState.Failed);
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

        private void PublishReportRows(List<AppUsageRecord> records, UsageReportEvidence evidence, bool isRange, bool preserveDayRows = false)
        {
            if (preserveDayRows)
            {
                UpdateAppTotals(_usageRecords, records.Select(row => (row.ProcessName, row, row.Duration)));
            }
            else
            {
                _usageRecords.Clear();
                foreach (var record in records.Where(r => !isRange || (DashboardUsage.IsListed(r) && (r.Id == 0 || r.EndTime.HasValue))).OrderByDescending(r => r.Duration))
                {
                    if (isRange && record.Id == 0 && record.IsFocused)
                    {
                        record.EndTime = null;
                        record.SetFocus(true);
                    }
                    record.LoadAppIconIfNeeded();
                    _usageRecords.Add(record);
                }
            }

            CleanupSystemProcesses();
            _unconfirmedReportSlices.Clear();
            _terminalReportSlices.Clear();
            _listedOpenVisit = evidence.ListedOpenVisit;
            foreach (var row in preserveDayRows ? records.AsEnumerable() : _usageRecords)
            {
                if (row.PendingReportKeys is not { } keys) continue;
                _unconfirmedReportSlices.UnionWith(keys);
                row.PendingReportKeys = null;
            }
        }

    }
} 
