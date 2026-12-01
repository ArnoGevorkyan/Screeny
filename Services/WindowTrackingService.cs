using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Timers;
using System.Threading;
using ScreenTimeTracker.Models;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using ScreenTimeTracker.Helpers;
using System.Threading.Tasks;
using Windows.Media.Control;
using Windows.Foundation;

namespace ScreenTimeTracker.Services
{
    public class WindowTrackingService : IDisposable
    {
        private readonly System.Timers.Timer _timer;
        private AppUsageRecord? _currentRecord;
        private bool _disposed;
        private readonly object _lockObject = new object();
        private int _trackingGeneration;
        private long _observation;
        private long _lastAppliedForegroundObservation;
        private long _lastAppliedIdleObservation;
        private DateTimeOffset _segmentStart;
        private DateTimeOffset _lastRecordObservation;
        private TimeZoneInfo _segmentZone = TimeZoneInfo.Local;
        private bool _isIdle = false;
        private bool _pendingForegroundAfterIdle;
        private bool _mediaCheckFailed;
        private AppUsageRecord? _idleRecord;
        private static readonly TimeSpan MaximumUnobservedInterval = TimeSpan.FromHours(24);

#if !UNIT_TEST
        // ---------- WinEvent hook fields ----------
        private IntPtr _focusHook = IntPtr.Zero;
        private WinEventDelegate? _winEventDelegate;

        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint WINEVENT_OUTOFCONTEXT   = 0x0000;

        private delegate void WinEventDelegate(
            IntPtr hWinEventHook,
            uint   eventType,
            IntPtr hwnd,
            int    idObject,
            int    idChild,
            uint   dwEventThread,
            uint   dwmsEventTime);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWinEventHook(
            uint eventMin, uint eventMax,
            IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc,
            uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);
#endif

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        private int? GetIdleSeconds()
        {
            var (success, tick) = ReadLastInput();
            return success ? (Environment.TickCount - (int)tick) / 1000 : null;
        }

        private (bool Success, uint Tick) ReadLastInput()
        {
#if UNIT_TEST
            if (ReadLastInputForTest != null) return ReadLastInputForTest();
#endif
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            return (GetLastInputInfo(ref info), info.dwTime);
        }

        // Helper to detect any system media session that is actively playing
        private bool IsAnyMediaPlaying()
        {
            try
            {
                var mgr = GlobalSystemMediaTransportControlsSessionManager.RequestAsync().GetAwaiter().GetResult();
                foreach (var session in mgr.GetSessions())
                {
                    var info = session.GetPlaybackInfo();
                    if (info != null && info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        return true;
                }
            }
            catch (Exception ex)
            {
                if (!_mediaCheckFailed) App.LogException("Media playback check failed", ex);
                _mediaCheckFailed = true;
            }
            return false;
        }

        public event EventHandler<AppUsageRecord>? UsageRecordUpdated;
        public event EventHandler<UsageSlice>? UsageSliceFinalized;

#if UNIT_TEST
        internal Func<DateTimeOffset> ClockForTest { get; set; } = () => DateTimeOffset.Now;
        internal Func<(bool Success, uint Tick)>? ReadLastInputForTest { get; set; }
        internal Func<IntPtr, (uint ThreadId, uint ProcessId)>? ReadWindowOwnerForTest { get; set; }
        internal IntPtr ForegroundWindowForTest { get; set; }
        private DateTimeOffset Now => ClockForTest();
#else
        private static DateTimeOffset Now => DateTimeOffset.Now;
#endif
        
        public bool IsTracking { get; private set; }
        public AppUsageRecord? CurrentRecord
        {
            get
            {
                lock (_lockObject)
                {
                    return _currentRecord?.CreateSnapshot(LiveElapsed);
                }
            }
        }

        public WindowTrackingService()
        {

            _timer = new System.Timers.Timer(500);
            _timer.Elapsed += Timer_Elapsed;
            _timer.AutoReset = true;
            
            IsTracking = false;
            Debug.WriteLine("WindowTrackingService initialized.");

#if !UNIT_TEST
            // Register foreground-window change hook
            _winEventDelegate = OnWinEvent;
            _focusHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
                                         IntPtr.Zero, _winEventDelegate, 0, 0, WINEVENT_OUTOFCONTEXT);
#endif
        }

        public void StartTracking()
        {
            int generation;
            lock (_lockObject)
            {
                ThrowIfDisposed();
                if (IsTracking) return;

#if !UNIT_TEST
                _timer.Start();
#endif
                IsTracking = true;
                generation = _trackingGeneration;
            }
            
            // Call CheckActiveWindow outside of lock to avoid deadlock
            CheckActiveWindow(generation);
        }

        public void StopTracking()
        {
            lock (_lockObject)
            {
                ThrowIfDisposed();
                if (!IsTracking) return;

                _timer.Stop();
                IsTracking = false;
                _trackingGeneration++;

                FinalizeOpenRecords(Now);
            }
        }

        private void Timer_Elapsed(object? sender, ElapsedEventArgs e)
        {
            try
            {
                if (GetTrackingGeneration() is not int generation) return;

                long observation = NextObservation();
                bool mediaPlaying = IsAnyMediaPlaying();
                int? refreshGeneration = null;

                lock (_lockObject)
                {
                    bool? currentlyIdle = mediaPlaying ? false
                        : GetIdleSeconds() is int idleSeconds ? idleSeconds > 300 : null;
                    if (ApplyIdleObservation(currentlyIdle, Now, generation, observation))
                        refreshGeneration = _trackingGeneration;
                }

                if (refreshGeneration is int resumedGeneration)
                    CheckActiveWindow(resumedGeneration, requirePendingIdleResume: true);
            }
            catch (Exception ex)
            {
                App.LogException("Tracking timer failed", ex);
            }
        }

        private int? GetTrackingGeneration()
        {
            lock (_lockObject)
                return IsTracking ? _trackingGeneration : null;
        }

        private long NextObservation() => Interlocked.Increment(ref _observation);

        private void CheckActiveWindow(int generation, IntPtr? window = null, long? observation = null,
            bool requirePendingIdleResume = false)
        {
#if UNIT_TEST
            if (ReadWindowOwnerForTest == null) return;
#endif
            try
            {
                long order = observation ?? NextObservation();
#if UNIT_TEST
                var foregroundWindow = window ?? ForegroundWindowForTest;
#else
                var foregroundWindow = window ?? GetForegroundWindow();
#endif
                if (foregroundWindow == IntPtr.Zero) return;
                var owner = ReadWindowOwner(foregroundWindow);
                if (owner.ThreadId == 0 || owner.ProcessId == 0) return;
                var windowTitle = GetActiveWindowTitle(foregroundWindow);
                var processName = GetProcessName((int)owner.ProcessId);
                if (ReadWindowOwner(foregroundWindow) != owner) return;

                ProcessWindowChange(foregroundWindow, (int)owner.ProcessId, processName, windowTitle, generation, order,
                    requirePendingIdleResume);
            }
            catch (Exception ex)
            {
                App.LogException("Foreground window check failed", ex);
            }
        }

        private (uint ThreadId, uint ProcessId) ReadWindowOwner(IntPtr handle)
        {
#if UNIT_TEST
            if (ReadWindowOwnerForTest != null) return ReadWindowOwnerForTest(handle);
#endif
            var threadId = GetWindowThreadProcessId(handle, out var processId);
            return (threadId, processId);
        }

        private string GetActiveWindowTitle(IntPtr handle)
        {
#if UNIT_TEST
            if (ReadWindowOwnerForTest != null) return string.Empty;
#endif
            // Validate handle before using it
            if (handle == IntPtr.Zero || !IsWindow(handle))
            {
                return string.Empty;
            }
            
            const int nChars = 256;
            StringBuilder buff = new StringBuilder(nChars);
            if (GetWindowText(handle, buff, nChars) > 0)
            {
                return buff.ToString();
            }
            return string.Empty;
        }

        private string GetProcessName(int processId)
        {
            try
            {
                using (var process = System.Diagnostics.Process.GetProcessById(processId))
                {
                    return process.ProcessName;
                }
            }
            catch (ArgumentException ex)
            {
                // Process has exited
                System.Diagnostics.Debug.WriteLine($"Process has exited: {ex.Message}");
                return "Unknown";
            }
            catch (InvalidOperationException ex)
            {
                // Process has exited or access denied
                System.Diagnostics.Debug.WriteLine($"Cannot access process: {ex.Message}");
                return "Unknown";
            }
        }

        public IEnumerable<AppUsageRecord> GetRecords()
        {
            lock (_lockObject)
            {
                var live = new List<AppUsageRecord>();
                if (_currentRecord != null) live.Add(_currentRecord.CreateSnapshot(LiveElapsed));
                if (_idleRecord != null) live.Add(_idleRecord.CreateSnapshot(LiveElapsed));
                return live;
            }
        }

        private (AppUsageRecord Record, DateTimeOffset Start, TaskCompletionSource<UsageSlice?> Completion)? _reportingVisit;

        internal UsageReportSnapshot.LiveVisit? CaptureLiveVisit(DateTime today)
        {
            lock (_lockObject)
            {
                var record = _idleRecord ?? _currentRecord;
                if (record == null || !record.IsFromDate(today)) return null;

                if (_reportingVisit is not { } visit || !ReferenceEquals(visit.Record, record) || visit.Start != _segmentStart)
                    _reportingVisit = visit = (record, _segmentStart, new(TaskCreationOptions.RunContinuationsAsynchronously));

                return new(record.CreateSnapshot(LiveElapsed), visit.Completion.Task);
            }
        }

        private TimeSpan LiveElapsed => _lastRecordObservation > _segmentStart
            ? _lastRecordObservation - _segmentStart : TimeSpan.Zero;

        private void PublishUsageRecord(AppUsageRecord record)
        {
            UsageRecordUpdated?.Invoke(this, record.CreateSnapshot(LiveElapsed));
        }

        private void FinalizeRecord(AppUsageRecord record, DateTimeOffset endTime)
        {
            var startTime = FinalizeCompletedDays(record, endTime);
            if (startTime != _segmentStart && startTime == endTime) return;

            var slice = FinalizeSegment(record, startTime, endTime);
            var ended = record.CreateSnapshot(slice?.Duration ?? TimeSpan.Zero);
            ended.StartTime = startTime.DateTime;
            ended.Date = startTime.Date;
            ended.IsFocused = false;
            ended.EndTime = endTime.DateTime;
            if (slice?.Duration.TotalMilliseconds >= 1) ended.FinalizedForReport = slice;
            UsageRecordUpdated?.Invoke(this, ended);
        }

        private UsageSlice? FinalizeSegment(AppUsageRecord record, DateTimeOffset startTime, DateTimeOffset endTime)
        {
            UsageSlice.TryCreate(
                record.ProcessName,
                record.ApplicationName,
                record.WindowTitle,
                startTime,
                endTime,
                out var slice);

            if (_reportingVisit is { } visit && ReferenceEquals(record, visit.Record) && visit.Start == startTime)
            {
                _reportingVisit = null;
                visit.Completion.SetResult(slice);
            }

            if (slice?.Duration.TotalMilliseconds >= 1)
                UsageSliceFinalized?.Invoke(this, slice);
            return slice;
        }

        private DateTimeOffset FinalizeCompletedDays(AppUsageRecord record, DateTimeOffset now)
        {
            var start = _segmentStart;
            if (now - _lastRecordObservation > MaximumUnobservedInterval)
            {
                FinalizeSegment(record, start, _lastRecordObservation);
                return now;
            }

            var zoneChanged = !_segmentZone.Equals(TimeZoneInfo.Local);
            var end = zoneChanged ? TimeZoneInfo.ConvertTime(now, _segmentZone) : now;
            while (start < end && start.Date < end.Date)
            {
                var midnight = FirstInstantAfterDay(start, end);
                FinalizeSegment(record, start, midnight);
                start = midnight;
            }
            if (zoneChanged)
            {
                FinalizeSegment(record, start, end);
                return now;
            }
            return start;
        }

        private DateTimeOffset FirstInstantAfterDay(DateTimeOffset start, DateTimeOffset end)
        {
            var lo = start.UtcTicks;
            var hi = end.UtcTicks;
            while (hi - lo > 1)
            {
                var mid = lo + (hi - lo) / 2;
                if (TimeZoneInfo.ConvertTime(new DateTimeOffset(mid, TimeSpan.Zero), _segmentZone).Date <= start.Date)
                    lo = mid;
                else
                    hi = mid;
            }
            return TimeZoneInfo.ConvertTime(new DateTimeOffset(hi, TimeSpan.Zero), _segmentZone);
        }

        private void FinalizeOpenRecords(DateTimeOffset endTime)
        {
            if (_currentRecord != null)
            {
                FinalizeRecord(_currentRecord, endTime);
                _currentRecord = null;
            }

            if (_idleRecord != null)
            {
                FinalizeRecord(_idleRecord, endTime);
                _idleRecord = null;
            }

            _isIdle = false;
            _pendingForegroundAfterIdle = false;
        }

        private void UpdateLiveRecord(DateTimeOffset now)
        {
            var record = _idleRecord ?? _currentRecord;
            if (record == null) return;

            var start = FinalizeCompletedDays(record, now);
            if (!start.EqualsExact(_segmentStart))
            {
                _segmentStart = start;
                _segmentZone = TimeZoneInfo.Local;
                record.StartTime = start.DateTime;
                record.Date = start.Date;
                record._accumulatedDuration = TimeSpan.Zero;
                if (record.IsFocused) record.SetIdleAnchor(start.DateTime);
            }

            _lastRecordObservation = now;
            PublishUsageRecord(record);
        }

        private bool ApplyIdleObservation(bool? currentlyIdle, DateTimeOffset now, int generation, long observation)
        {
            if (!IsTracking || generation != _trackingGeneration || observation <= _lastAppliedIdleObservation)
                return false;

            _lastAppliedIdleObservation = observation;
            ApplyIdleState(currentlyIdle, now);
            return currentlyIdle is false && _pendingForegroundAfterIdle;
        }

        private void ApplyIdleState(bool? currentlyIdle, DateTimeOffset now)
        {
            if (currentlyIdle is not bool isIdle || isIdle == _isIdle)
            {
                UpdateLiveRecord(now);
                return;
            }

            _isIdle = isIdle;
            _pendingForegroundAfterIdle = !isIdle;
            _trackingGeneration++;

            if (isIdle)
            {
                if (_currentRecord != null)
                {
                    FinalizeRecord(_currentRecord, now);
                    _currentRecord = null;
                }

                if (_idleRecord == null)
                {
                    _segmentStart = _lastRecordObservation = now;
                    _segmentZone = TimeZoneInfo.Local;
                    _idleRecord = new AppUsageRecord
                    {
                        ProcessName = "Idle / Away",
                        ApplicationName = "Idle / Away",
                        StartTime = now.DateTime,
                        Date = now.Date
                    };
                    PublishUsageRecord(_idleRecord);
                }

                return;
            }

            if (_idleRecord != null)
            {
                FinalizeRecord(_idleRecord, now);
                _idleRecord = null;
            }
        }

#if UNIT_TEST
        internal void SetOpenRecordsForTest(AppUsageRecord? currentRecord, AppUsageRecord? idleRecord, bool isTracking = true)
        {
            lock (_lockObject)
            {
                _currentRecord = currentRecord;
                _idleRecord = idleRecord;
                _isIdle = idleRecord != null;
                _pendingForegroundAfterIdle = false;
                _segmentStart = _lastRecordObservation = (idleRecord ?? currentRecord)?.StartTime ?? default;
                _segmentZone = TimeZoneInfo.Local;
                IsTracking = isTracking;
            }
        }

        internal void UpdateFocusedRecordForTest(DateTime now)
        {
            lock (_lockObject)
            {
                UpdateLiveRecord(now);
            }
        }

        internal void ProcessWindowChangeForTest(IntPtr foregroundWindow, int processId, string processName, string windowTitle)
        {
            if (GetTrackingGeneration() is int generation)
                ProcessWindowChange(foregroundWindow, processId, processName, windowTitle, generation, NextObservation());
        }

        internal bool ApplyIdleStateForTest(bool currentlyIdle, DateTime now)
        {
            lock (_lockObject)
            {
                return ApplyIdleObservation(currentlyIdle, now, _trackingGeneration, NextObservation());
            }
        }

        internal bool IsAnyMediaPlayingForTest() => IsAnyMediaPlaying();
        internal void PollForTest() => Timer_Elapsed(null, null!);
#endif

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(WindowTrackingService));
            }
        }

        public void Dispose()
        {
            lock (_lockObject)
            {
                if (!_disposed)
                {
                    // Stop and dispose timer first to prevent any more events
                    _timer.Stop();
                    _timer.Elapsed -= Timer_Elapsed;
                    _timer.Dispose();
                    
                    IsTracking = false;
                    _pendingForegroundAfterIdle = false;
                    _currentRecord = null;
                    _disposed = true;

#if !UNIT_TEST
                    if (_focusHook != IntPtr.Zero)
                    {
                        UnhookWinEvent(_focusHook);
                        _focusHook = IntPtr.Zero;
                        _winEventDelegate = null;
                    }
#endif

                }
            }
        }

#if !UNIT_TEST
        // ---------- WinEvent hook callback ----------
        private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (eventType == EVENT_SYSTEM_FOREGROUND && hwnd != IntPtr.Zero && GetTrackingGeneration() is int generation)
            {
                // Process on thread-pool to avoid blocking WinEvent thread
                long observation = NextObservation();
                Task.Run(() => CheckActiveWindow(generation, hwnd, observation));
            }
        }
#endif

        // Extracted shared logic from original CheckActiveWindow body starting after obtaining names
        private void ProcessWindowChange(IntPtr foregroundWindow, int processId, string processName, string windowTitle,
            int generation, long observation, bool requirePendingIdleResume = false)
        {
            lock (_lockObject)
            {
                if (!IsTracking || _isIdle || generation != _trackingGeneration ||
                    observation <= _lastAppliedForegroundObservation ||
                    (requirePendingIdleResume && !_pendingForegroundAfterIdle)) return;

                _lastAppliedForegroundObservation = observation;
                var now = Now;

                // If the same window remains focused, nothing to do
                if (_currentRecord != null &&
                    _currentRecord.WindowHandle == foregroundWindow &&
                    _currentRecord.ProcessId   == processId        &&
                    _currentRecord.WindowTitle == windowTitle)
                {
                    if (!_currentRecord.IsFocused || _currentRecord.StartTime.Date < now.Date)
                    {
                        _currentRecord.SetFocus(true);
                        UpdateLiveRecord(now);
                    }
                    else
                    {
                        _lastRecordObservation = now;
                    }
                    return;
                }

                // Finalise previous slice
                if (_currentRecord != null)
                {
                    FinalizeRecord(_currentRecord, now);
                }

                // Start new slice
                _currentRecord = new AppUsageRecord
                {
                    ProcessName    = processName,
                    WindowTitle    = windowTitle,
                    StartTime      = now.DateTime,
                    ProcessId      = processId,
                    WindowHandle   = foregroundWindow,
                    Date           = now.Date,
                    ApplicationName= processName
                };
                _pendingForegroundAfterIdle = false;
                _segmentStart = _lastRecordObservation = now;
                _segmentZone = TimeZoneInfo.Local;
                ApplicationProcessingHelper.ProcessApplicationRecord(_currentRecord);
                _currentRecord.SetFocus(true);
                PublishUsageRecord(_currentRecord);
            }
        }
    }
} 
