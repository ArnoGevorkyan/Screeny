using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media.Imaging;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;

namespace ScreenTimeTracker.Services;

public sealed class IconLoader
{
    public static IconLoader Instance { get; } = new();

    private sealed record EncodedIcon(byte[] Buffer, int Length, int Width, int Height);

    private readonly BoundedIconCache<BitmapImage> _iconCache = new(BoundedIconCache<BitmapImage>.DefaultCapacity);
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
        if (_iconCache.TryGet(cacheKey, out var cached))
            return cached;

        var window = record.WindowHandle;
        var processId = record.ProcessId;
        if (_iconCache.IsNegativelyCached(cacheKey, window, processId, Environment.TickCount64))
            return null;

        var encoded = await GetOrExtractEncodedIconAsync(cacheKey, window, processId, ct);
        if (_iconCache.TryGet(cacheKey, out cached))
            return cached;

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
        Task<EncodedIcon?> extractionTask = _inFlight.GetOrAdd(
            cacheKey,
            static (key, state) => state.Loader.RunBoundedExtractionAsync(key, state.Window, state.ProcessId),
            (Loader: this, Window: window, ProcessId: processId));

        _ = extractionTask.ContinueWith(
            static (completed, state) =>
            {
                var (inFlight, key) = ((ConcurrentDictionary<string, Task<EncodedIcon?>>, string))state!;
                inFlight.TryRemove(new KeyValuePair<string, Task<EncodedIcon?>>(key, completed));
            },
            (_inFlight, cacheKey),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return extractionTask.WaitAsync(ct);
    }

    private async Task<EncodedIcon?> RunBoundedExtractionAsync(string cacheKey, IntPtr window, int processId)
    {
        await _extractionSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_iconCache.TryGet(cacheKey, out _))
                return null;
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
            int width = bitmap.Width;
            int height = bitmap.Height;
            using var memStream = new MemoryStream(2048);
            bitmap.Save(memStream, ImageFormat.Png);
            int length = (int)memStream.Length;
            if (length <= 0) return null;

            byte[] buffer = memStream.TryGetBuffer(out var segment) && segment.Offset == 0 && segment.Array != null
                ? segment.Array
                : memStream.ToArray();
            return new EncodedIcon(buffer, length, width, height);
        }
        catch
        {
            return null;
        }
    }

    private Bitmap? ExtractIcon(IntPtr window, int processId, string processName)
    {
        string? directPath = null;
        if (processId != 0)
            directPath = Win32Interop.TryGetProcessImagePath(processId);

        try
        {
            if (processId != 0 && window != IntPtr.Zero &&
                Win32Interop.GetWindowThreadProcessId(window, out var ownerId) != 0 &&
                ownerId == (uint)processId)
            {
                bool ownerMatches;
                if (directPath != null)
                {
                    ownerMatches = ApplicationNameNormalizer
                        .NormalizeProcessName(Path.GetFileNameWithoutExtension(directPath))
                        .Equals(processName, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    using var owner = Process.GetProcessById(processId);
                    ownerMatches = ApplicationNameNormalizer.NormalizeProcessName(owner.ProcessName)
                        .Equals(processName, StringComparison.OrdinalIgnoreCase);
                }

                if (ownerMatches)
                {
                    var handle = Win32Interop.GetWindowIcon(window);
                    if (handle != IntPtr.Zero)
                    {
                        using var icon = Icon.FromHandle(handle);
                        return icon.ToBitmap();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ExternalException) { }

        if (directPath != null && TryExtractExecutableIconFromPath(directPath, processName) is { } direct)
            return direct;

        foreach (var pid in GetMatchingProcesses(processName))
        {
            if (pid != processId && TryExtractExecutableIcon(pid, processName) is { } matched)
                return matched;
        }
        return null;
    }

    private static async Task<BitmapImage?> DecodeBitmapImageAsync(EncodedIcon encoded, CancellationToken ct)
    {
        try
        {
            var bmpImage = new BitmapImage();
            var (decodeWidth, decodeHeight) = BoundedIconCache<BitmapImage>.CalculateDecodeDimensions(encoded.Width, encoded.Height);
            if (decodeWidth.HasValue)
            {
                bmpImage.DecodePixelType = DecodePixelType.Physical;
                bmpImage.DecodePixelWidth = decodeWidth.Value;
            }
            else if (decodeHeight.HasValue)
            {
                bmpImage.DecodePixelType = DecodePixelType.Physical;
                bmpImage.DecodePixelHeight = decodeHeight.Value;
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

    private static Bitmap? TryExtractExecutableIcon(int processId, string processName)
    {
        var path = Win32Interop.TryGetProcessImagePath(processId);
        return path == null ? null : TryExtractExecutableIconFromPath(path, processName);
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
