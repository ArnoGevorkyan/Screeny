using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace ScreenTimeTracker.Services
{
    public class WindowTrackingService : IDisposable
    {
        private const int PollIntervalMs = 500;
        private const int MaxPidCacheEntries = 64;
        private const int MaxExeCacheEntries = 128;

        internal readonly record struct ProcessIdentity(string ProcessName, string ApplicationName, string? ExecutablePath);

        private readonly record struct PidCacheEntry(long CreationTime, ProcessIdentity Identity, long AccessSeq);
        private readonly record struct ExeCacheEntry(string NormalizedProcessName, string ApplicationName, long AccessSeq);

        private readonly Timer _timer;
        private AppUsageRecord? _currentRecord;
        private uint _currentThreadId;
        private volatile bool _isTracking;
        private bool _disposed;
        private readonly object _lockObject = new object();
        private readonly object _metadataCacheLock = new object();
        private readonly Dictionary<int, PidCacheEntry> _pidCache = new();
        private readonly Dictionary<string, ExeCacheEntry> _exeCache = new(StringComparer.OrdinalIgnoreCase);
        private long _metadataCacheSeq;
        private int _trackingGeneration;
        private long _observation;
        private long _lastAppliedForegroundObservation;
        private long _lastAppliedIdleObservation;
        private ClockReading _segmentStart;
        private TimeSpan _segmentFastUntilMonotonic;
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
        private IntPtr _focusHook = IntPtr.Zero;
        private WinEventDelegate? _winEventDelegate;

        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;

        private delegate void WinEventDelegate(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWinEventHook(
            uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc,
            uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }
#endif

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
                new(ConvertTimeFast(WallTime + (monotonicTime - MonotonicTime), Zone), monotonicTime, Zone);

            internal bool SameReading(in ClockReading other) =>
                MonotonicTime == other.MonotonicTime &&
                WallTime == other.WallTime &&
                ReferenceEquals(Zone, other.Zone);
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

        private sealed class WinTzSnapshot(DynamicTimeZoneInformation info, TimeZoneInfo zone)
        {
            public readonly DynamicTimeZoneInformation Info = info;
            public readonly TimeZoneInfo Zone = zone;
        }

        private sealed class UnixTzSnapshot(string? tzEnv, long localtimeTicks, long checkedTimestamp, TimeZoneInfo zone)
        {
            public readonly string? TzEnv = tzEnv;
            public readonly long LocaltimeTicks = localtimeTicks;
            public readonly long CheckedTimestamp = checkedTimestamp;
            public readonly TimeZoneInfo Zone = zone;
        }

        private sealed class ZoneHourOffsetCache(TimeZoneInfo zone, long utcHour, TimeSpan offset)
        {
            public readonly TimeZoneInfo Zone = zone;
            public readonly long UtcHour = utcHour;
            public readonly TimeSpan Offset = offset;
        }

        private const uint TimeZoneIdInvalid = 0xFFFFFFFFu;
        private static readonly object ClockZoneLock = new();
        private static WinTzSnapshot? _winTzSnapshot;
        private static UnixTzSnapshot? _unixTzSnapshot;
        private static ZoneHourOffsetCache? _zoneOffsetCache;

        internal static DateTimeOffset ConvertTimeFast(DateTimeOffset value, TimeZoneInfo zone)
        {
            long utcTicks = value.UtcTicks;
            long utcHour = utcTicks / TimeSpan.TicksPerHour;
            var cached = Volatile.Read(ref _zoneOffsetCache);
            if (cached != null && ReferenceEquals(cached.Zone, zone) && cached.UtcHour == utcHour)
            {
                long localTicks = utcTicks + cached.Offset.Ticks;
                if ((ulong)localTicks <= (ulong)DateTime.MaxValue.Ticks)
                    return new DateTimeOffset(localTicks, cached.Offset);
            }

            return ConvertTimeSlow(value, utcHour, zone);
        }

        private static DateTimeOffset ConvertTimeSlow(DateTimeOffset value, long utcHour, TimeZoneInfo zone)
        {
            var converted = TimeZoneInfo.ConvertTime(value, zone);
            long hourStartTicks = utcHour * TimeSpan.TicksPerHour;
            if (hourStartTicks >= 0 && hourStartTicks <= DateTime.MaxValue.Ticks - TimeSpan.TicksPerHour)
            {
                var startOffset = zone.GetUtcOffset(new DateTimeOffset(hourStartTicks, TimeSpan.Zero));
                var endOffset = zone.GetUtcOffset(new DateTimeOffset(hourStartTicks + TimeSpan.TicksPerHour - 1, TimeSpan.Zero));
                if (startOffset == endOffset)
                    Volatile.Write(ref _zoneOffsetCache, new ZoneHourOffsetCache(zone, utcHour, startOffset));
            }
            return converted;
        }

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
                        Volatile.Write(ref _winTzSnapshot, null);
                        return TimeZoneInfo.Local;
                    }
                }

                var snapshot = Volatile.Read(ref _winTzSnapshot);
                if (snapshot != null)
                {
                    var cachedInfo = snapshot.Info;
                    if (MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref current, 1))
                        .SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref cachedInfo, 1))))
                        return snapshot.Zone;
                }

                lock (ClockZoneLock)
                {
                    snapshot = _winTzSnapshot;
                    if (snapshot != null)
                    {
                        var cachedInfo = snapshot.Info;
                        if (MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref current, 1))
                            .SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref cachedInfo, 1))))
                            return snapshot.Zone;
                    }

                    TimeZoneInfo.ClearCachedData();
                    var local = TimeZoneInfo.Local;
                    Volatile.Write(ref _winTzSnapshot, new WinTzSnapshot(current, local));
                    return local;
                }
            }

            long nowTimestamp = Stopwatch.GetTimestamp();
            var unixSnapshot = Volatile.Read(ref _unixTzSnapshot);
            if (unixSnapshot != null &&
                Stopwatch.GetElapsedTime(unixSnapshot.CheckedTimestamp, nowTimestamp) < TimeSpan.FromSeconds(1))
                return unixSnapshot.Zone;

            var tzEnv = Environment.GetEnvironmentVariable("TZ");
            long mtime = ReadLocaltimeTicks();
            lock (ClockZoneLock)
            {
                unixSnapshot = _unixTzSnapshot;
                if (unixSnapshot != null &&
                    string.Equals(tzEnv, unixSnapshot.TzEnv, StringComparison.Ordinal) &&
                    mtime == unixSnapshot.LocaltimeTicks)
                {
                    Volatile.Write(ref _unixTzSnapshot, new UnixTzSnapshot(tzEnv, mtime, nowTimestamp, unixSnapshot.Zone));
                    return unixSnapshot.Zone;
                }

                TimeZoneInfo.ClearCachedData();
                var local = TimeZoneInfo.Local;
                Volatile.Write(ref _unixTzSnapshot, new UnixTzSnapshot(tzEnv, mtime, nowTimestamp, local));
                return local;
            }
        }

        private static long ReadLocaltimeTicks()
        {
            try { return File.Exists("/etc/localtime") ? File.GetLastWriteTimeUtc("/etc/localtime").Ticks : 0; }
            catch { return 0; }
        }

        private static ClockReading ReadClock()
        {
            var zone = ReadLocalTimeZone();
            return new(ConvertTimeFast(DateTimeOffset.UtcNow, zone), Stopwatch.GetElapsedTime(0), zone);
        }

#if UNIT_TEST
        internal Func<ClockReading> ClockForTest { get; set; } = ReadClock;
        internal Func<int> TickCountForTest { get; set; } = static () => Environment.TickCount;
        internal Func<(bool Success, uint Tick)>? ReadLastInputForTest { get; set; }
        internal Func<IntPtr, (uint ThreadId, uint ProcessId)>? ReadWindowOwnerForTest { get; set; }
        internal Func<IntPtr, string>? ReadWindowTitleForTest { get; set; }
        internal Func<IntPtr, Span<char>, int>? ReadWindowTitleBufferForTest { get; set; }
        internal Func<int, (long CreationTime, string? ExecutablePath)>? ReadProcessIdentityForTest { get; set; }
        internal Func<int, string>? ReadProcessNameFallbackForTest { get; set; }
        internal Func<string, (string? ProductName, string? FileDescription)>? ReadVersionNamesForTest { get; set; }
        internal Func<string, DriveType>? ReadDriveTypeForTest { get; set; }
        internal Func<Task<GlobalSystemMediaTransportControlsSessionManager>> RequestMediaManagerForTest { get; set; } =
            GlobalSystemMediaTransportControlsSessionManager.RequestAsync;
        internal Func<IntPtr, uint, (string? AppId, string? ExecutablePath)>? ReadMediaIdentityForTest { get; set; }
        internal IntPtr ForegroundWindowForTest { get; set; }
        internal int PidCacheCountForTest { get { lock (_metadataCacheLock) return _pidCache.Count; } }
        internal int ExeCacheCountForTest { get { lock (_metadataCacheLock) return _exeCache.Count; } }
        private ClockReading Now => ClockForTest();
        private TimeSpan MonotonicNow => Now.MonotonicTime;
#else
        private static ClockReading Now => ReadClock();
        private static TimeSpan MonotonicNow => Stopwatch.GetElapsedTime(0);
#endif

        public bool IsTracking => _isTracking;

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
            _timer = new Timer(Timer_Elapsed, null, Timeout.Infinite, Timeout.Infinite);

#if !UNIT_TEST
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
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_isTracking) return;

#if !UNIT_TEST
                _timer.Change(PollIntervalMs, PollIntervalMs);
#endif
                _isTracking = true;
                generation = _trackingGeneration;
            }

            CheckActiveWindow(generation);
        }

        public void StopTracking(bool displayOff = false)
        {
            lock (_lockObject)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_isTracking) return;

                _timer.Change(Timeout.Infinite, Timeout.Infinite);
                _isTracking = false;
                _trackingGeneration++;

                var inputAge = displayOff && _currentRecord != null ? ReadInputAge() : null;
                var now = Now;
                if (inputAge is { } age)
                    BeginAway(now, age);
                FinalizeOpenRecords(now);
            }
        }

        private void Timer_Elapsed(object? state)
        {
            try
            {
                if (!TryGetTrackingGeneration(out int generation)) return;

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

        private bool TryGetTrackingGeneration(out int generation)
        {
            if (!_isTracking)
            {
                generation = 0;
                return false;
            }
            generation = Volatile.Read(ref _trackingGeneration);
            return _isTracking;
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

                string? activeTitle = null;
                ProcessIdentity activeIdentity = default;
                bool hasActiveFastPath = !requirePendingIdleResume &&
                    TryGetActiveWindowFastPath(generation, foregroundWindow, owner, out activeTitle, out activeIdentity);

                string windowTitle = ReadWindowTitle(foregroundWindow, hasActiveFastPath ? activeTitle : null, out bool titleUnchanged);

                if (hasActiveFastPath && titleUnchanged)
                {
                    if (ReadWindowOwner(foregroundWindow) != owner) return;
                    if (TryUpdateUnchangedActiveWindow(foregroundWindow, (int)owner.ProcessId, owner.ThreadId, activeTitle!, generation, order))
                        return;
                }

                ProcessIdentity identity = hasActiveFastPath
                    ? activeIdentity
                    : ResolveProcessIdentity((int)owner.ProcessId);
                if (ReadWindowOwner(foregroundWindow) != owner) return;

                ProcessWindowChange(
                    foregroundWindow,
                    (int)owner.ProcessId,
                    owner.ThreadId,
                    identity.ProcessName,
                    identity.ApplicationName,
                    windowTitle,
                    generation,
                    order,
                    requirePendingIdleResume,
                    alreadyResolved: !string.Equals(identity.ProcessName, "Unknown", StringComparison.Ordinal));
            }
            catch (Exception ex)
            {
                App.LogException("Foreground window check failed", ex);
            }
        }

        private bool TryGetActiveWindowFastPath(
            int generation,
            IntPtr foregroundWindow,
            (uint ThreadId, uint ProcessId) owner,
            out string? activeTitle,
            out ProcessIdentity activeIdentity)
        {
            lock (_lockObject)
            {
                if (_isTracking && !_isIdle && generation == _trackingGeneration &&
                    _currentRecord != null &&
                    _currentRecord.WindowHandle == foregroundWindow &&
                    _currentRecord.ProcessId == (int)owner.ProcessId &&
                    _currentThreadId == owner.ThreadId &&
                    !string.Equals(_currentRecord.ProcessName, "Unknown", StringComparison.Ordinal))
                {
                    activeTitle = _currentRecord.WindowTitle;
                    activeIdentity = new ProcessIdentity(_currentRecord.ProcessName, _currentRecord.ApplicationName, null);
                    return true;
                }
            }

            activeTitle = null;
            activeIdentity = default;
            return false;
        }

        private bool TryUpdateUnchangedActiveWindow(
            IntPtr foregroundWindow,
            int processId,
            uint threadId,
            string expectedTitle,
            int generation,
            long observation)
        {
            lock (_lockObject)
            {
                if (!_isTracking || _isIdle || generation != _trackingGeneration ||
                    observation <= _lastAppliedForegroundObservation)
                    return true;

                if (_currentRecord == null ||
                    _currentRecord.WindowHandle != foregroundWindow ||
                    _currentRecord.ProcessId != processId ||
                    _currentThreadId != threadId ||
                    !string.Equals(_currentRecord.WindowTitle, expectedTitle, StringComparison.Ordinal))
                    return false;

                _lastAppliedForegroundObservation = observation;
                UpdateLiveRecord(Now, ReadInputAge());
                return true;
            }
        }

        private IntPtr ReadForegroundWindow() =>
#if UNIT_TEST
            ForegroundWindowForTest;
#else
            GetForegroundWindow();
#endif

        private (uint ThreadId, uint ProcessId) ReadWindowOwner(IntPtr handle)
        {
#if UNIT_TEST
            return ReadWindowOwnerForTest?.Invoke(handle) ?? default;
#else
            var threadId = Win32Interop.GetWindowThreadProcessId(handle, out var processId);
            return (threadId, processId);
#endif
        }

        private string ReadWindowTitle(IntPtr handle, string? expectedTitle, out bool unchanged)
        {
#if UNIT_TEST
            if (ReadWindowTitleBufferForTest is { } fillBuffer)
            {
                Span<char> buffer = stackalloc char[256];
                int length = Math.Clamp(fillBuffer(handle, buffer), 0, buffer.Length);
                var span = buffer[..length];
                if (expectedTitle != null && span.SequenceEqual(expectedTitle.AsSpan()))
                {
                    unchanged = true;
                    return expectedTitle;
                }
                unchanged = false;
                return length > 0 ? new string(span) : string.Empty;
            }

            string title = ReadWindowTitleForTest?.Invoke(handle) ?? string.Empty;
            if (expectedTitle != null && string.Equals(title, expectedTitle, StringComparison.Ordinal))
            {
                unchanged = true;
                return expectedTitle;
            }
            unchanged = false;
            return title;
#else
            Span<char> buffer = stackalloc char[256];
            int length = Win32Interop.TryGetWindowText(handle, buffer);
            var span = buffer[..length];
            if (expectedTitle != null && span.SequenceEqual(expectedTitle.AsSpan()))
            {
                unchanged = true;
                return expectedTitle;
            }
            unchanged = false;
            return length > 0 ? new string(span) : string.Empty;
#endif
        }

        private bool TryGetCachedPidIdentity(int processId, long creationTime, out ProcessIdentity identity)
        {
            if (creationTime == 0)
            {
                identity = default;
                return false;
            }

            lock (_metadataCacheLock)
            {
                if (_pidCache.TryGetValue(processId, out var entry) && entry.CreationTime == creationTime)
                {
                    _pidCache[processId] = entry with { AccessSeq = ++_metadataCacheSeq };
                    identity = entry.Identity;
                    return true;
                }
            }

            identity = default;
            return false;
        }

#if !UNIT_TEST
        private (bool Hit, ProcessIdentity Value) TryGetCachedPidIdentityTuple(int processId, long creationTime) =>
            TryGetCachedPidIdentity(processId, creationTime, out var identity) ? (true, identity) : (false, default);
#endif

        private ProcessIdentity ResolveProcessIdentity(int processId)
        {
            long creationTime = 0;
            string? executablePath = null;
            bool queried;

#if UNIT_TEST
            if (ReadProcessIdentityForTest is { } readIdentity)
            {
                (creationTime, executablePath) = readIdentity(processId);
                if (creationTime != 0 && TryGetCachedPidIdentity(processId, creationTime, out var cachedFromTest))
                    return cachedFromTest;
                queried = executablePath != null;
            }
            else
            {
                queried = false;
            }
#else
            queried = Win32Interop.TryQueryProcessIdentity(
                processId,
                this,
                static (self, pid, created) => self.TryGetCachedPidIdentityTuple(pid, created),
                out creationTime,
                out bool fromCache,
                out ProcessIdentity cachedIdentity,
                out executablePath);
            if (queried && fromCache)
                return cachedIdentity;
#endif

            if (queried && !string.IsNullOrEmpty(executablePath))
            {
                var (normalizedName, applicationName) = ResolveExecutableMetadata(executablePath);
                if (!string.IsNullOrEmpty(normalizedName))
                {
                    var resolved = new ProcessIdentity(normalizedName, applicationName, executablePath);
                    if (creationTime != 0)
                        StorePidIdentity(processId, creationTime, resolved);
                    return resolved;
                }
            }

            string fallback = GetProcessNameFallback(processId);
            string normalizedFallback = ApplicationNameNormalizer.NormalizeProcessName(fallback);
            return new ProcessIdentity(normalizedFallback, normalizedFallback, null);
        }

        private (string NormalizedProcessName, string ApplicationName) ResolveExecutableMetadata(string executablePath)
        {
            lock (_metadataCacheLock)
            {
                if (_exeCache.TryGetValue(executablePath, out var cached))
                {
                    _exeCache[executablePath] = cached with { AccessSeq = ++_metadataCacheSeq };
                    return (cached.NormalizedProcessName, cached.ApplicationName);
                }
            }

            string rawName = ExtractProcessNameFromPath(executablePath);
            string normalized = ApplicationNameNormalizer.NormalizeProcessName(rawName);
            string appName = normalized;

            try
            {
#if UNIT_TEST
                var driveType = ExecutableFilePath.GetDriveType(executablePath, ReadDriveTypeForTest);
#else
                var driveType = ExecutableFilePath.GetDriveType(executablePath);
#endif
                if (driveType is DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram)
                {
                    var (productName, fileDescription) = ReadExecutableVersionNames(executablePath);
                    if (ApplicationProcessingHelper.FriendlyName(productName, fileDescription) is { } friendly)
                        appName = friendly;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or FileNotFoundException) { }

            if (string.IsNullOrWhiteSpace(appName))
                appName = normalized;

            if (!string.IsNullOrEmpty(normalized))
            {
                lock (_metadataCacheLock)
                {
                    long seq = ++_metadataCacheSeq;
                    _exeCache[executablePath] = new ExeCacheEntry(normalized, appName, seq);
                    if (_exeCache.Count > MaxExeCacheEntries)
                    {
                        string? evictKey = null;
                        long oldestSeq = long.MaxValue;
                        foreach (var kv in _exeCache)
                        {
                            if (kv.Value.AccessSeq < oldestSeq)
                            {
                                oldestSeq = kv.Value.AccessSeq;
                                evictKey = kv.Key;
                            }
                        }
                        if (evictKey != null) _exeCache.Remove(evictKey);
                    }
                }
            }

            return (normalized, appName);
        }

        private void StorePidIdentity(int processId, long creationTime, ProcessIdentity identity)
        {
            lock (_metadataCacheLock)
            {
                long seq = ++_metadataCacheSeq;
                _pidCache[processId] = new PidCacheEntry(creationTime, identity, seq);
                if (_pidCache.Count > MaxPidCacheEntries)
                {
                    int evictPid = 0;
                    long oldestSeq = long.MaxValue;
                    bool found = false;
                    foreach (var kv in _pidCache)
                    {
                        if (kv.Value.AccessSeq < oldestSeq)
                        {
                            oldestSeq = kv.Value.AccessSeq;
                            evictPid = kv.Key;
                            found = true;
                        }
                    }
                    if (found) _pidCache.Remove(evictPid);
                }
            }
        }

        private static string ExtractProcessNameFromPath(string executablePath)
        {
            var span = executablePath.AsSpan();
            int slash = span.LastIndexOfAny('\\', '/');
            if (slash >= 0) span = span[(slash + 1)..];
            int dot = span.LastIndexOf('.');
            if (dot > 0) span = span[..dot];
            return span.Length > 0 ? new string(span) : string.Empty;
        }

        private (string? ProductName, string? FileDescription) ReadExecutableVersionNames(string path)
        {
#if UNIT_TEST
            if (ReadVersionNamesForTest is { } reader)
                return reader(path);
#endif
            var info = FileVersionInfo.GetVersionInfo(path);
            return (info.ProductName, info.FileDescription);
        }

        private string GetProcessNameFallback(int processId)
        {
#if UNIT_TEST
            if (ReadProcessNameFallbackForTest is { } reader)
                return reader(processId);
#endif
            try
            {
                using var process = Process.GetProcessById(processId);
                return process.ProcessName;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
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
            var closesSegment = unobservedGap || (!ReferenceEquals(start.Zone, now.Zone) && !start.Zone.Equals(now.Zone));
            if (!closesSegment &&
                (start.WallTime >= end.WallTime ||
                 start.WallTime.Ticks / TimeSpan.TicksPerDay >= end.WallTime.Ticks / TimeSpan.TicksPerDay))
                return start;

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
                _currentThreadId = 0;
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

            if (now.MonotonicTime >= _segmentStart.MonotonicTime &&
                now.MonotonicTime < _segmentFastUntilMonotonic &&
                now.MonotonicTime - _lastRecordObservation <= MaximumUnobservedInterval &&
                ReferenceEquals(_segmentStart.Zone, now.Zone))
            {
                _lastRecordObservation = now.MonotonicTime;
                UsageRecordUpdated?.Invoke(this, record.CreateSnapshot(LiveElapsed));
                return;
            }

            bool deferMidnight = _idleRecord == null;
            var confirmedThrough = deferMidnight ? LastConfirmedActivity(now, inputAge) : null;
            var start = FinalizeCompletedDays(record, now, out var end, out _, deferMidnight, confirmedThrough);
            if (!start.SameReading(_segmentStart))
            {
                if (start.SameReading(now))
                    _lastConfirmedPlayback = null;
                _segmentStart = start;
                _segmentFastUntilMonotonic = ComputeSegmentFastDeadline(start);
                record.StartTime = start.WallTime.DateTime;
                record.Date = start.WallTime.Date;
            }
            else if (ReferenceEquals(start.Zone, now.Zone) &&
                     now.MonotonicTime >= _segmentFastUntilMonotonic &&
                     start.WallTime.Ticks / TimeSpan.TicksPerDay == end.WallTime.Ticks / TimeSpan.TicksPerDay)
            {
                _segmentFastUntilMonotonic = ComputeSegmentFastDeadline(end);
            }

            _lastRecordObservation = now.MonotonicTime;
            UsageRecordUpdated?.Invoke(this, record.CreateSnapshot(LiveElapsed));
        }

        private static TimeSpan ComputeSegmentFastDeadline(in ClockReading anchor)
        {
            long utcTicks = anchor.WallTime.UtcTicks;
            long utcHour = utcTicks / TimeSpan.TicksPerHour;
            long hourStartTicks = utcHour * TimeSpan.TicksPerHour;
            if (hourStartTicks < 0 || hourStartTicks > DateTime.MaxValue.Ticks - TimeSpan.TicksPerHour)
                return anchor.MonotonicTime;

            var cached = Volatile.Read(ref _zoneOffsetCache);
            TimeSpan offset;
            if (cached != null && ReferenceEquals(cached.Zone, anchor.Zone) && cached.UtcHour == utcHour)
            {
                offset = cached.Offset;
            }
            else
            {
                var startOffset = anchor.Zone.GetUtcOffset(new DateTimeOffset(hourStartTicks, TimeSpan.Zero));
                var endOffset = anchor.Zone.GetUtcOffset(new DateTimeOffset(hourStartTicks + TimeSpan.TicksPerHour - 1, TimeSpan.Zero));
                if (startOffset != endOffset)
                    return anchor.MonotonicTime;
                offset = startOffset;
                Volatile.Write(ref _zoneOffsetCache, new ZoneHourOffsetCache(anchor.Zone, utcHour, offset));
            }

            if (offset != anchor.WallTime.Offset)
                return anchor.MonotonicTime;

            long hourEndUtc = hourStartTicks + TimeSpan.TicksPerHour;
            long nextLocalDayTicks = (anchor.WallTime.Ticks / TimeSpan.TicksPerDay + 1) * TimeSpan.TicksPerDay;
            long nextDayUtc = nextLocalDayTicks - offset.Ticks;
            long limitUtc = Math.Min(hourEndUtc, nextDayUtc);
            long deltaTicks = limitUtc - utcTicks;
            return deltaTicks > 0
                ? anchor.MonotonicTime + TimeSpan.FromTicks(deltaTicks)
                : anchor.MonotonicTime;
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
            _segmentFastUntilMonotonic = ComputeSegmentFastDeadline(now);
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
                _currentThreadId = 0;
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
            if (TryGetTrackingGeneration(out int generation))
                ProcessWindowChange(foregroundWindow, processId, 0, processName, processName, windowTitle, generation, NextObservation(),
                    alreadyResolved: false);
        }

        internal void CheckActiveWindowForTest(IntPtr? window = null)
        {
            if (TryGetTrackingGeneration(out int generation))
                CheckActiveWindow(generation, window);
        }

        internal bool ApplyIdleStateForTest(bool currentlyIdle)
        {
            lock (_lockObject)
            {
                return ApplyIdleObservation(currentlyIdle, Now, _trackingGeneration, NextObservation());
            }
        }

        internal bool IsForegroundMediaPlayingForTest() => ReadForegroundPlayback().HasValue;
        internal void PollForTest() => Timer_Elapsed(null);
#endif

        public void Dispose()
        {
            lock (_lockObject)
            {
                if (_disposed) return;

                _timer.Change(Timeout.Infinite, Timeout.Infinite);
                _timer.Dispose();

                _isTracking = false;
                _isIdle = false;
                _pendingForegroundAfterIdle = false;
                _currentRecord = null;
                _currentThreadId = 0;
                _idleRecord = null;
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

            lock (_metadataCacheLock)
            {
                _pidCache.Clear();
                _exeCache.Clear();
            }
        }

#if !UNIT_TEST
        private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (eventType == EVENT_SYSTEM_FOREGROUND && hwnd != IntPtr.Zero && TryGetTrackingGeneration(out int generation))
            {
                long observation = NextObservation();
                Task.Run(() => CheckActiveWindow(generation, hwnd, observation));
            }
        }
#endif

        private void ProcessWindowChange(IntPtr foregroundWindow, int processId, uint threadId,
            string processName, string applicationName, string windowTitle,
            int generation, long observation, bool requirePendingIdleResume = false, bool alreadyResolved = false)
        {
            lock (_lockObject)
            {
                if (!_isTracking || _isIdle || generation != _trackingGeneration ||
                    observation <= _lastAppliedForegroundObservation ||
                    (requirePendingIdleResume && !_pendingForegroundAfterIdle)) return;

                _lastAppliedForegroundObservation = observation;
                var now = Now;

                if (_currentRecord != null &&
                    _currentRecord.WindowHandle == foregroundWindow &&
                    _currentRecord.ProcessId == processId &&
                    _currentThreadId == threadId &&
                    _currentRecord.WindowTitle == windowTitle)
                {
                    UpdateLiveRecord(now, ReadInputAge());
                    return;
                }

                if (_currentRecord != null)
                    FinalizeRecord(_currentRecord, now);

                var started = StartSegment(now);
                _currentThreadId = threadId;
                _currentRecord = new AppUsageRecord
                {
                    ProcessName = processName,
                    WindowTitle = windowTitle,
                    StartTime = started.DateTime,
                    ProcessId = processId,
                    WindowHandle = foregroundWindow,
                    Date = started.Date,
                    ApplicationName = applicationName,
                    IsFocused = true
                };
                _pendingForegroundAfterIdle = false;
                if (!alreadyResolved)
                    ApplicationProcessingHelper.ProcessApplicationRecord(_currentRecord);
                UsageRecordUpdated?.Invoke(this, _currentRecord.CreateSnapshot(LiveElapsed));
            }
        }
    }
}
