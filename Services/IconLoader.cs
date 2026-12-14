#if !UNIT_TEST
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media.Imaging;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
#endif

namespace ScreenTimeTracker.Services;

internal sealed class BoundedIconCache<TIcon>(int capacity = 64, int negativeCapacity = 128, long negativeTtlMs = 30_000)
    where TIcon : class
{
    internal const int MaxDecodePixels = 64;

    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, TIcon Icon)>> _entries = new(capacity, StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, TIcon Icon)> _lru = new();
    private readonly Dictionary<string, (long ExpiresTick64, IntPtr Window, int Pid)> _misses = new(StringComparer.OrdinalIgnoreCase);

    public int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    public int NegativeCount
    {
        get { lock (_lock) return _misses.Count; }
    }

    public bool TryGet(string key, out TIcon? icon)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                MoveToFront(node);
                icon = node.Value.Icon;
                return true;
            }
        }
        icon = null;
        return false;
    }

    public TIcon Set(string key, TIcon icon)
    {
        lock (_lock)
        {
            _misses.Remove(key);
            if (_entries.TryGetValue(key, out var node))
            {
                node.Value = (key, icon);
                MoveToFront(node);
                return icon;
            }

            _entries[key] = _lru.AddFirst((key, icon));
            if (_entries.Count > capacity)
            {
                _entries.Remove(_lru.Last!.Value.Key);
                _lru.RemoveLast();
            }
            return icon;
        }
    }

    public bool IsNegativelyCached(string key, IntPtr windowHandle, int processId, long nowTick64)
    {
        lock (_lock)
        {
            if (!_misses.TryGetValue(key, out var entry)) return false;
            if (nowTick64 < entry.ExpiresTick64 &&
                (windowHandle == IntPtr.Zero || windowHandle == entry.Window) &&
                (processId == 0 || processId == entry.Pid))
                return true;

            _misses.Remove(key);
            return false;
        }
    }

    public void RecordMiss(string key, IntPtr windowHandle, int processId, long nowTick64)
    {
        lock (_lock)
        {
            if (_entries.ContainsKey(key)) return;
            _misses[key] = (nowTick64 + negativeTtlMs, windowHandle, processId);
            if (_misses.Count > negativeCapacity)
            {
                PurgeExpiredLocked(nowTick64);
                if (_misses.Count > negativeCapacity)
                    _misses.Remove(_misses.MinBy(static miss => miss.Value.ExpiresTick64).Key);
            }
        }
    }

    public void PurgeExpiredMisses(long nowTick64)
    {
        lock (_lock) PurgeExpiredLocked(nowTick64);
    }

    private void PurgeExpiredLocked(long nowTick64)
    {
        foreach (var (key, entry) in _misses)
        {
            if (nowTick64 >= entry.ExpiresTick64)
                _misses.Remove(key);
        }
    }

    private void MoveToFront(LinkedListNode<(string Key, TIcon Icon)> node)
    {
        if (ReferenceEquals(_lru.First, node)) return;
        _lru.Remove(node);
        _lru.AddFirst(node);
    }

    public static (int? DecodeWidth, int? DecodeHeight) CalculateDecodeDimensions(
        int sourceWidth, int sourceHeight, int maxPixels = MaxDecodePixels) =>
        sourceWidth <= 0 || sourceHeight <= 0 || (sourceWidth <= maxPixels && sourceHeight <= maxPixels)
            ? (null, null)
            : sourceWidth >= sourceHeight ? (maxPixels, null) : (null, maxPixels);
}

#if !UNIT_TEST
public sealed class IconLoader
{
    public static IconLoader Instance { get; } = new();

    private sealed record EncodedIcon(byte[] Buffer, int Length, int Width, int Height);

    private readonly BoundedIconCache<BitmapImage> _iconCache = new();
    private readonly ConcurrentDictionary<string, Task<EncodedIcon?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _extractionSlots = new(4);
    private readonly object _processSnapshotLock = new();
    private Dictionary<string, List<int>> _runningProcesses = new(StringComparer.OrdinalIgnoreCase);
    private long _processSnapshotExpires;

    private IconLoader() { }

    public async Task<BitmapImage?> GetIconAsync(AppUsageRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        string cacheKey = AppIconIdentity.CreateProcessCacheKey(record);
        if (_iconCache.TryGet(cacheKey, out var cached)) return cached;

        var window = record.WindowHandle;
        var processId = record.ProcessId;
        if (_iconCache.IsNegativelyCached(cacheKey, window, processId, Environment.TickCount64)) return null;

        var encoded = await GetOrExtractEncodedIconAsync(cacheKey, window, processId, ct);
        if (_iconCache.TryGet(cacheKey, out cached)) return cached;
        if (encoded == null)
        {
            _iconCache.RecordMiss(cacheKey, window, processId, Environment.TickCount64);
            return null;
        }

        var resolved = await DecodeBitmapImageAsync(encoded, ct);
        return resolved == null ? null : _iconCache.Set(cacheKey, resolved);
    }

    public void TrimTransientCaches()
    {
        lock (_processSnapshotLock)
        {
            _runningProcesses.Clear();
            _processSnapshotExpires = 0;
        }
        _iconCache.PurgeExpiredMisses(Environment.TickCount64);
    }

    private Task<EncodedIcon?> GetOrExtractEncodedIconAsync(
        string cacheKey, IntPtr window, int processId, CancellationToken ct)
    {
        var task = _inFlight.GetOrAdd(
            cacheKey,
            static (key, s) => s.Loader.RunBoundedExtractionAsync(key, s.Window, s.ProcessId),
            (Loader: this, Window: window, ProcessId: processId));

        _ = task.ContinueWith(
            static (completed, s) =>
            {
                var (inFlight, key) = ((ConcurrentDictionary<string, Task<EncodedIcon?>>, string))s!;
                inFlight.TryRemove(new KeyValuePair<string, Task<EncodedIcon?>>(key, completed));
            },
            (_inFlight, cacheKey),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return task.WaitAsync(ct);
    }

    private async Task<EncodedIcon?> RunBoundedExtractionAsync(string cacheKey, IntPtr window, int processId)
    {
        await _extractionSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_iconCache.TryGet(cacheKey, out _)) return null;
            return await Task.Run(() => ExtractEncodedIcon(window, processId, cacheKey)).ConfigureAwait(false);
        }
        finally
        {
            _extractionSlots.Release();
        }
    }

    private EncodedIcon? ExtractEncodedIcon(IntPtr window, int processId, string processName)
    {
        using var bitmap = ExtractIcon(window, processId, processName);
        if (bitmap == null) return null;

        try
        {
            using var memStream = new MemoryStream(2048);
            bitmap.Save(memStream, ImageFormat.Png);
            int length = (int)memStream.Length;
            if (length <= 0) return null;

            byte[] buffer = memStream.TryGetBuffer(out var seg) && seg.Offset == 0 && seg.Array != null
                ? seg.Array : memStream.ToArray();
            return new EncodedIcon(buffer, length, bitmap.Width, bitmap.Height);
        }
        catch
        {
            return null;
        }
    }

    private Bitmap? ExtractIcon(IntPtr window, int processId, string processName)
    {
        string? directPath = processId != 0 ? Win32Interop.TryGetProcessImagePath(processId) : null;

        try
        {
            if (processId != 0 && window != IntPtr.Zero &&
                Win32Interop.GetWindowThreadProcessId(window, out var ownerId) != 0 &&
                ownerId == (uint)processId &&
                OwnerMatchesProcess(directPath, processId, processName) &&
                Win32Interop.GetWindowIcon(window) is var handle && handle != IntPtr.Zero)
            {
                using var icon = Icon.FromHandle(handle);
                return icon.ToBitmap();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ExternalException) { }

        if (directPath != null && TryExtractExecutableIconFromPath(directPath, processName) is { } direct)
            return direct;

        foreach (var pid in GetMatchingProcesses(processName))
        {
            if (pid != processId &&
                Win32Interop.TryGetProcessImagePath(pid) is { } path &&
                TryExtractExecutableIconFromPath(path, processName) is { } matched)
                return matched;
        }
        return null;
    }

    private static bool OwnerMatchesProcess(string? directPath, int processId, string processName)
    {
        string rawName;
        if (directPath != null)
        {
            rawName = Path.GetFileNameWithoutExtension(directPath);
        }
        else
        {
            using var owner = Process.GetProcessById(processId);
            rawName = owner.ProcessName;
        }
        return ApplicationNameNormalizer.NormalizeProcessName(rawName)
            .Equals(processName, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<BitmapImage?> DecodeBitmapImageAsync(EncodedIcon encoded, CancellationToken ct)
    {
        try
        {
            var bmpImage = new BitmapImage();
            var (decodeWidth, decodeHeight) = BoundedIconCache<BitmapImage>.CalculateDecodeDimensions(encoded.Width, encoded.Height);
            if ((decodeWidth ?? decodeHeight).HasValue)
            {
                bmpImage.DecodePixelType = DecodePixelType.Physical;
                if (decodeWidth.HasValue) bmpImage.DecodePixelWidth = decodeWidth.Value;
                else bmpImage.DecodePixelHeight = decodeHeight!.Value;
            }

            using var memStream = new MemoryStream(encoded.Buffer, 0, encoded.Length, writable: false);
            using var ras = memStream.AsRandomAccessStream();
            await bmpImage.SetSourceAsync(ras).AsTask(ct);
            return bmpImage;
        }
        catch
        {
            return null;
        }
    }

    private List<int> GetMatchingProcesses(string processName)
    {
        lock (_processSnapshotLock)
        {
            if (Environment.TickCount64 >= _processSnapshotExpires)
            {
                var snapshot = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                foreach (var process in Process.GetProcesses())
                {
                    using (process)
                    {
                        string name;
                        try { name = ApplicationNameNormalizer.NormalizeProcessName(process.ProcessName); }
                        catch (InvalidOperationException) { continue; }
                        if (!snapshot.TryGetValue(name, out var ids)) snapshot[name] = ids = [];
                        ids.Add(process.Id);
                    }
                }
                _runningProcesses = snapshot;
                _processSnapshotExpires = Environment.TickCount64 + 1000;
            }
            return _runningProcesses.TryGetValue(processName, out var matches) ? matches : [];
        }
    }

    private static Bitmap? TryExtractExecutableIconFromPath(string path, string processName)
    {
        try
        {
            if (ExecutableFilePath.GetDriveType(path) is null or DriveType.Network ||
                !ApplicationNameNormalizer.NormalizeProcessName(Path.GetFileNameWithoutExtension(path))
                    .Equals(processName, StringComparison.OrdinalIgnoreCase))
                return null;

            if (Win32Interop.ExtractIconEx(path, 0, out var handle, IntPtr.Zero, 1) != 1 || handle == IntPtr.Zero)
                return null;

            try
            {
                using var icon = Icon.FromHandle(handle);
                return icon.ToBitmap();
            }
            finally { Win32Interop.DestroyIcon(handle); }
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException) { return null; }
    }
}
#endif
