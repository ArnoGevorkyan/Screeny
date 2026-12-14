using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Timers;
using System.Threading;
using ScreenTimeTracker.Models;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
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
        private ClockReading _segmentStart;
        private ClockReading? _lastFinalizedEnd;
        private TimeSpan _lastRecordObservation;
        private TimeSpan? _lastConfirmedPlayback;
        private TimeSpan? _lastEarlyPlaybackCheck;
        private bool _isIdle = false;
        private bool _pendingForegroundAfterIdle;
        private bool _mediaCheckFailed;
        private AppUsageRecord? _idleRecord;
        private static readonly TimeSpan MaximumUnobservedInterval = TimeSpan.FromHours(24);
        private static readonly TimeSpan MaximumBoundarySkew = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan EarlyPlaybackCheckInterval = TimeSpan.FromSeconds(5);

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

        private TimeSpan? ReadInputAge()
        {
            var (success, tick) = ReadLastInput();
            if (!success) return null;

#if UNIT_TEST
            int now = TickCountForTest();
#else
            int now = Environment.TickCount;
#endif
            return TimeSpan.FromMilliseconds(Math.Max(0, unchecked(now - (int)tick)));
        }

        private static bool? IsInputIdle(TimeSpan? age) => age is { } elapsed
            ? elapsed.TotalMilliseconds >= 301_000 : null;

        private (bool Success, uint Tick) ReadLastInput()
        {
#if UNIT_TEST
            return ReadLastInputForTest?.Invoke() ?? default;
#else
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            return (GetLastInputInfo(ref info), info.dwTime);
#endif
        }

        private readonly record struct ForegroundPlayback(IntPtr Window, uint ProcessId, TimeSpan ObservedAt);

        private ForegroundPlayback? ReadForegroundPlayback()
        {
            try
            {
#if UNIT_TEST
                var mgr = RequestMediaManagerForTest().GetAwaiter().GetResult();
#else
                var mgr = GlobalSystemMediaTransportControlsSessionManager.RequestAsync().GetAwaiter().GetResult();
#endif
                var sessions = mgr.GetSessions();
                if (sessions.Count == 0) return null;

                var window = ReadForegroundWindow();
                if (window == IntPtr.Zero) return null;
                var owner = ReadWindowOwner(window);
                if (owner.ThreadId == 0 || owner.ProcessId == 0) return null;
#if UNIT_TEST
                var (appId, executablePath) = ReadMediaIdentityForTest?.Invoke(window, owner.ProcessId) ?? default;
#else
                var (appId, executablePath) = Win32Interop.ReadMediaIdentity(window, (int)owner.ProcessId);
#endif
                if (appId == null && executablePath == null) return null;

                var comparison = StringComparison.OrdinalIgnoreCase;
                foreach (var session in sessions)
                {
                    var source = session.SourceAppUserModelId;
                    bool ownsSession = appId != null
                        ? string.Equals(source, appId, comparison)
                        : string.Equals(source, executablePath, comparison) ||
                          string.Equals(source, Path.GetFileName(executablePath), comparison);
                    if (ownsSession && session.GetPlaybackInfo()?.PlaybackStatus ==
                        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        return ReadForegroundWindow() == window && ReadWindowOwner(window) == owner
                            ? new ForegroundPlayback(window, owner.ProcessId, MonotonicNow) : null;
                }
            }
            catch (Exception ex)
            {
                if (!_mediaCheckFailed) App.LogException("Media playback check failed", ex);
                _mediaCheckFailed = true;
            }
            return null;
        }

        public event EventHandler<AppUsageRecord>? UsageRecordUpdated;
        public event EventHandler<UsageSlice>? UsageSliceFinalized;

        internal readonly record struct ClockReading(DateTimeOffset WallTime, TimeSpan MonotonicTime, TimeZoneInfo Zone)
        {
            internal ClockReading(DateTimeOffset wallTime, TimeSpan monotonicTime)
                : this(wallTime, monotonicTime, TimeZoneInfo.Local) { }

            internal ClockReading ProjectTo(TimeSpan monotonicTime) =>
                new(TimeZoneInfo.ConvertTime(WallTime + (monotonicTime - MonotonicTime), Zone), monotonicTime, Zone);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemTime
        {
            public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
        }

        [InlineArray(32)]
        private struct FixedUShort32 { private ushort _e0; }

        [InlineArray(128)]
        private struct FixedUShort128 { private ushort _e0; }

        internal static int DynamicTimeZoneInfoSize => Unsafe.SizeOf<DynamicTimeZoneInformation>();

        [StructLayout(LayoutKind.Sequential)]
        private struct DynamicTimeZoneInformation
        {
            public int Bias;
            public FixedUShort32 StandardName;
            public SystemTime StandardDate;
            public int StandardBias;
            public FixedUShort32 DaylightName;
            public SystemTime DaylightDate;
            public int DaylightBias;
            public FixedUShort128 TimeZoneKeyName;
            public byte DynamicDaylightTimeDisabled;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint GetDynamicTimeZoneInformation(ref DynamicTimeZoneInformation lpTimeZoneInformation);

        private const uint TimeZoneIdInvalid = 0xFFFFFFFFu;
        private static readonly object ClockZoneLock = new();
        private static TimeZoneInfo? _cachedLocalZone;
        private static bool _hasCachedWinTz;
        private static DynamicTimeZoneInformation _cachedWinTz;
        private static string? _cachedTzEnv;
        private static long _cachedLocaltimeTicks;
        private static long _lastUnixZoneCheckTimestamp;

        private static TimeZoneInfo ReadLocalTimeZone()
        {
            if (OperatingSystem.IsWindows())
            {
                DynamicTimeZoneInformation current = default;
                if (GetDynamicTimeZoneInformation(ref current) == TimeZoneIdInvalid)
                {
                    lock (ClockZoneLock)
                    {
                        TimeZoneInfo.ClearCachedData();
                        _hasCachedWinTz = false;
                        return _cachedLocalZone = TimeZoneInfo.Local;
                    }
                }

                lock (ClockZoneLock)
                {
                    if (_cachedLocalZone != null && _hasCachedWinTz &&
                        MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref current, 1))
                            .SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref _cachedWinTz, 1))))
                    {
                        return _cachedLocalZone;
                    }

                    TimeZoneInfo.ClearCachedData();
                    _cachedWinTz = current;
                    _hasCachedWinTz = true;
                    return _cachedLocalZone = TimeZoneInfo.Local;
                }
            }

            var tzEnv = Environment.GetEnvironmentVariable("TZ");
            long nowTimestamp = Stopwatch.GetTimestamp();
            lock (ClockZoneLock)
            {
                bool tzChanged = _cachedLocalZone == null || !string.Equals(tzEnv, _cachedTzEnv, StringComparison.Ordinal);
                if (!tzChanged && Stopwatch.GetElapsedTime(_lastUnixZoneCheckTimestamp, nowTimestamp) >= TimeSpan.FromSeconds(1))
                {
                    _lastUnixZoneCheckTimestamp = nowTimestamp;
                    long mtime = ReadLocaltimeTicks();
                    if (mtime != _cachedLocaltimeTicks)
                    {
                        _cachedLocaltimeTicks = mtime;
                        tzChanged = true;
                    }
                }

                if (!tzChanged)
                    return _cachedLocalZone!;

                TimeZoneInfo.ClearCachedData();
                _cachedTzEnv = tzEnv;
                _cachedLocaltimeTicks = ReadLocaltimeTicks();
                _lastUnixZoneCheckTimestamp = nowTimestamp;
                return _cachedLocalZone = TimeZoneInfo.Local;
            }
        }

        private static long ReadLocaltimeTicks()
        {
            try
            {
                return File.Exists("/etc/localtime") ? File.GetLastWriteTimeUtc("/etc/localtime").Ticks : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static ClockReading ReadClock()
        {
            var zone = ReadLocalTimeZone();
            return new(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone), Stopwatch.GetElapsedTime(0), zone);
        }

#if UNIT_TEST
        internal Func<ClockReading> ClockForTest { get; set; } = ReadClock;
        internal Func<int> TickCountForTest { get; set; } = static () => Environment.TickCount;
        internal Func<(bool Success, uint Tick)>? ReadLastInputForTest { get; set; }
        internal Func<IntPtr, (uint ThreadId, uint ProcessId)>? ReadWindowOwnerForTest { get; set; }
        internal Func<Task<GlobalSystemMediaTransportControlsSessionManager>> RequestMediaManagerForTest { get; set; } =
            GlobalSystemMediaTransportControlsSessionManager.RequestAsync;
        internal Func<IntPtr, uint, (string? AppId, string? ExecutablePath)>? ReadMediaIdentityForTest { get; set; }
        internal IntPtr ForegroundWindowForTest { get; set; }
        private ClockReading Now => ClockForTest();
        private TimeSpan MonotonicNow => Now.MonotonicTime;
#else
        private static ClockReading Now => ReadClock();
        private static TimeSpan MonotonicNow => Stopwatch.GetElapsedTime(0);
#endif
        
        public bool IsTracking { get; private set; }

#if UNIT_TEST
        internal AppUsageRecord? CurrentRecord
        {
            get
            {
                lock (_lockObject)
                {
                    return _currentRecord?.CreateSnapshot(LiveElapsed);
                }
            }
        }
#endif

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

        public void StopTracking(bool displayOff = false)
        {
            lock (_lockObject)
            {
                ThrowIfDisposed();
                if (!IsTracking) return;

                _timer.Stop();
                IsTracking = false;
                _trackingGeneration++;

                var inputAge = displayOff && _currentRecord != null ? ReadInputAge() : null;
                var now = Now;
                if (inputAge is { } age)
                    BeginAway(now, age);
                FinalizeOpenRecords(now);
            }
        }

        private void Timer_Elapsed(object? sender, ElapsedEventArgs e)
        {
            try
            {
                if (GetTrackingGeneration() is not int generation) return;

                long observation = NextObservation();
                var inputAge = ReadInputAge();
                bool? inputIdle = IsInputIdle(inputAge);
                bool checkedPlayback = inputIdle != false ||
                    (inputAge >= EarlyPlaybackCheckInterval && ReserveEarlyPlaybackCheck(generation));
                var playback = checkedPlayback ? ReadForegroundPlayback() : null;
                int? refreshGeneration = null;

                lock (_lockObject)
                {
                    var age = checkedPlayback ? ReadInputAge() : inputAge;
                    bool? currentlyIdle = inputIdle is false ? false : IsInputIdle(age);
                    if (ApplyIdleObservation(currentlyIdle, Now, generation, observation, age, playback))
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

        private bool ReserveEarlyPlaybackCheck(int generation)
        {
            lock (_lockObject)
            {
                var now = MonotonicNow;
                if (generation != _trackingGeneration || now - _lastEarlyPlaybackCheck < EarlyPlaybackCheckInterval)
                    return false;

                _lastEarlyPlaybackCheck = now;
                return true;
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
                var foregroundWindow = window ?? ReadForegroundWindow();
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

        private IntPtr ReadForegroundWindow()
        {
#if UNIT_TEST
            return ForegroundWindowForTest;
#else
            return GetForegroundWindow();
#endif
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

#if UNIT_TEST
        internal IEnumerable<AppUsageRecord> GetRecords()
        {
            lock (_lockObject)
            {
                var live = new List<AppUsageRecord>();
                if (_currentRecord != null) live.Add(_currentRecord.CreateSnapshot(LiveElapsed));
                if (_idleRecord != null) live.Add(_idleRecord.CreateSnapshot(LiveElapsed));
                return live;
            }
        }
#endif

        private (AppUsageRecord Record, DateTimeOffset Start, TaskCompletionSource<UsageSlice?> Completion)? _reportingVisit;

        internal UsageReportSnapshot.LiveVisit? CaptureLiveVisit(DateTime today)
        {
            lock (_lockObject)
            {
                var record = _idleRecord ?? _currentRecord;
                if (record == null || !record.IsFromDate(today)) return null;

                if (_reportingVisit is not { } visit || !ReferenceEquals(visit.Record, record) || visit.Start != _segmentStart.WallTime)
                    _reportingVisit = visit = (record, _segmentStart.WallTime, new(TaskCreationOptions.RunContinuationsAsynchronously));

                return new(record.CreateSnapshot(LiveElapsed), visit.Completion.Task);
            }
        }

        private TimeSpan LiveElapsed => _lastRecordObservation > _segmentStart.MonotonicTime
            ? _lastRecordObservation - _segmentStart.MonotonicTime : TimeSpan.Zero;

        private void PublishUsageRecord(AppUsageRecord record)
        {
            if (UsageRecordUpdated is { } handler)
                handler.Invoke(this, record.CreateSnapshot(LiveElapsed));
        }

        private void FinalizeRecord(AppUsageRecord record, ClockReading now)
        {
            var start = FinalizeCompletedDays(record, now, out var end, out var lastFinalized);
            UsageSlice? slice;
            if (start != _segmentStart && start.MonotonicTime == end.MonotonicTime && lastFinalized is { } closed)
                (start, end, slice) = closed;
            else
                slice = FinalizeSegment(record, start, end);

            if (UsageRecordUpdated is not { } handler) return;

            var ended = record.CreateSnapshot(slice?.Duration ?? TimeSpan.Zero);
            ended.StartTime = start.WallTime.DateTime;
            ended.Date = start.WallTime.Date;
            ended.IsFocused = false;
            ended.EndTime = end.WallTime.DateTime;
            if (slice?.Duration.TotalMilliseconds >= 1) ended.FinalizedForReport = slice;
            handler.Invoke(this, ended);
        }

        private UsageSlice? FinalizeSegment(AppUsageRecord record, ClockReading start, ClockReading end)
        {
            UsageSlice.TryCreate(
                record.ProcessName,
                record.ApplicationName,
                record.WindowTitle,
                start.WallTime,
                end.WallTime,
                end.MonotonicTime - start.MonotonicTime,
                out var slice);

            if (_reportingVisit is { } visit && ReferenceEquals(record, visit.Record) && visit.Start == start.WallTime)
            {
                _reportingVisit = null;
                visit.Completion.SetResult(slice);
            }

            if (slice?.Duration.TotalMilliseconds >= 1)
            {
                _lastFinalizedEnd = end;
                UsageSliceFinalized?.Invoke(this, slice);
            }
            return slice;
        }

        private ClockReading FinalizeCompletedDays(AppUsageRecord record, ClockReading now, out ClockReading end,
            out (ClockReading Start, ClockReading End, UsageSlice? Slice)? lastFinalized,
            bool deferUnconfirmedMidnight = false, TimeSpan? confirmedThrough = null)
        {
            lastFinalized = null;
            var start = _segmentStart;
            var unobservedGap = now.MonotonicTime - _lastRecordObservation > MaximumUnobservedInterval;
            var observedUntil = unobservedGap ? _lastRecordObservation : now.MonotonicTime;
            end = start.ProjectTo(observedUntil);
            var closesSegment = unobservedGap || !start.Zone.Equals(now.Zone);
            while (start.WallTime < end.WallTime && start.WallTime.Date < end.WallTime.Date)
            {
                var midnight = FirstInstantAfterDay(start.WallTime, end.WallTime, start.Zone);
                var boundary = new ClockReading(midnight, start.MonotonicTime + (midnight - start.WallTime), start.Zone);
                if (!closesSegment && deferUnconfirmedMidnight &&
                    (confirmedThrough is not { } confirmed || boundary.MonotonicTime > confirmed))
                    break;
                var slice = FinalizeSegment(record, start, boundary);
                lastFinalized = (start, boundary, slice);
                start = boundary;
            }
            if (closesSegment)
            {
                if (start == _segmentStart || start.MonotonicTime < end.MonotonicTime)
                {
                    var slice = FinalizeSegment(record, start, end);
                    lastFinalized = (start, end, slice);
                }
                end = now;
                return now;
            }
            return start;
        }

        private static DateTimeOffset FirstInstantAfterDay(DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone)
        {
            var lo = start.UtcTicks;
            var hi = end.UtcTicks;
            while (hi - lo > 1)
            {
                var mid = lo + (hi - lo) / 2;
                if (TimeZoneInfo.ConvertTime(new DateTimeOffset(mid, TimeSpan.Zero), zone).Date <= start.Date)
                    lo = mid;
                else
                    hi = mid;
            }
            return TimeZoneInfo.ConvertTime(new DateTimeOffset(hi, TimeSpan.Zero), zone);
        }

        private void FinalizeOpenRecords(ClockReading endTime)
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

        private void UpdateLiveRecord(ClockReading now, TimeSpan? inputAge = null)
        {
            var record = _idleRecord ?? _currentRecord;
            if (record == null) return;

            bool deferMidnight = _idleRecord == null;
            var confirmedThrough = deferMidnight ? LastConfirmedActivity(now, inputAge) : null;
            var start = FinalizeCompletedDays(record, now, out _, out _, deferMidnight, confirmedThrough);
            if (start != _segmentStart)
            {
                if (start == now)
                    _lastConfirmedPlayback = null;
                _segmentStart = start;
                record.StartTime = start.WallTime.DateTime;
                record.Date = start.WallTime.Date;
            }

            _lastRecordObservation = now.MonotonicTime;
            PublishUsageRecord(record);
        }

        private DateTimeOffset StartSegment(ClockReading now)
        {
            if (_lastFinalizedEnd is { } previous && previous.Zone.Equals(now.Zone))
            {
                var skew = previous.WallTime - now.WallTime;
                if (skew > TimeSpan.Zero && skew <= MaximumBoundarySkew)
                    now = now with { WallTime = previous.WallTime };
            }
            _segmentStart = now;
            _lastRecordObservation = now.MonotonicTime;
            _lastConfirmedPlayback = null;
            return now.WallTime;
        }

        private bool ApplyIdleObservation(bool? currentlyIdle, ClockReading now, int generation, long observation,
            TimeSpan? inputAge = null, ForegroundPlayback? playback = null)
        {
            if (!IsTracking || generation != _trackingGeneration)
                return false;

            if (playback is { } playing)
            {
                if (observation <= _lastAppliedForegroundObservation)
                    return false;

                if (_currentRecord == null ||
                    (_currentRecord.WindowHandle == playing.Window && _currentRecord.ProcessId == playing.ProcessId))
                {
                    currentlyIdle = false;
                    if (_currentRecord != null &&
                        (_lastConfirmedPlayback == null || playing.ObservedAt > _lastConfirmedPlayback))
                        _lastConfirmedPlayback = playing.ObservedAt;
                }
            }

            if (observation <= _lastAppliedIdleObservation) return false;

            _lastAppliedIdleObservation = observation;
            ApplyIdleState(currentlyIdle, now, inputAge);
            return currentlyIdle is false && _pendingForegroundAfterIdle;
        }

        private void ApplyIdleState(bool? currentlyIdle, ClockReading now, TimeSpan? inputAge)
        {
            if (currentlyIdle is not bool isIdle || isIdle == _isIdle)
            {
                UpdateLiveRecord(now, inputAge);
                return;
            }

            _isIdle = isIdle;
            _pendingForegroundAfterIdle = !isIdle;
            _trackingGeneration++;

            if (isIdle)
            {
                BeginAway(now, inputAge);
                UpdateLiveRecord(now);
                return;
            }

            if (_idleRecord != null)
            {
                FinalizeRecord(_idleRecord, now);
                _idleRecord = null;
            }
        }

        private TimeSpan? LastConfirmedActivity(ClockReading now, TimeSpan? inputAge)
        {
            if (inputAge is not { } age) return _lastConfirmedPlayback;
            var lastInput = now.MonotonicTime - age;
            return _lastConfirmedPlayback > lastInput ? _lastConfirmedPlayback : lastInput;
        }

        private void BeginAway(ClockReading now, TimeSpan? inputAge)
        {
            var cutoff = now;
            if (_currentRecord != null)
            {
                if (now.MonotonicTime - _lastRecordObservation <= MaximumUnobservedInterval &&
                    LastConfirmedActivity(now, inputAge) is { } lastActivity)
                {
                    var start = _segmentStart;
                    cutoff = start.ProjectTo(lastActivity < start.MonotonicTime ? start.MonotonicTime : lastActivity);
                }

                FinalizeRecord(_currentRecord, cutoff);
                _currentRecord = null;
            }

            var started = StartSegment(cutoff);
            _idleRecord = new AppUsageRecord
            {
                ProcessName = AppUsageRecord.IdleProcessName,
                ApplicationName = AppUsageRecord.IdleProcessName,
                StartTime = started.DateTime,
                Date = started.Date
            };
        }

#if UNIT_TEST
        internal void UpdateFocusedRecordForTest()
        {
            lock (_lockObject)
            {
                UpdateLiveRecord(Now, TimeSpan.Zero);
            }
        }

        internal void ProcessWindowChangeForTest(IntPtr foregroundWindow, int processId, string processName, string windowTitle)
        {
            if (GetTrackingGeneration() is int generation)
                ProcessWindowChange(foregroundWindow, processId, processName, windowTitle, generation, NextObservation());
        }

        internal bool ApplyIdleStateForTest(bool currentlyIdle)
        {
            lock (_lockObject)
            {
                return ApplyIdleObservation(currentlyIdle, Now, _trackingGeneration, NextObservation());
            }
        }

        internal bool IsForegroundMediaPlayingForTest() => ReadForegroundPlayback().HasValue;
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

                if (_currentRecord != null &&
                    _currentRecord.WindowHandle == foregroundWindow &&
                    _currentRecord.ProcessId   == processId        &&
                    _currentRecord.WindowTitle == windowTitle)
                {
                    UpdateLiveRecord(now, ReadInputAge());
                    return;
                }

                // Finalise previous slice
                if (_currentRecord != null)
                {
                    FinalizeRecord(_currentRecord, now);
                }

                // Start new slice
                var started = StartSegment(now);
                _currentRecord = new AppUsageRecord
                {
                    ProcessName    = processName,
                    WindowTitle    = windowTitle,
                    StartTime      = started.DateTime,
                    ProcessId      = processId,
                    WindowHandle   = foregroundWindow,
                    Date           = started.Date,
                    ApplicationName= processName,
                    IsFocused      = true
                };
                _pendingForegroundAfterIdle = false;
                ApplicationProcessingHelper.ProcessApplicationRecord(_currentRecord);
                PublishUsageRecord(_currentRecord);
            }
        }
    }
} 
