using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media.Imaging;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using Windows.Storage.Streams;

namespace ScreenTimeTracker.Services;

public sealed class IconLoader
{
    public static IconLoader Instance { get; } = new();

    private readonly ConcurrentDictionary<string, BitmapImage> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _extractionSlots = new(4);
    private readonly object _processSnapshotLock = new();
    private Dictionary<string, List<int>> _runningProcesses = new(StringComparer.OrdinalIgnoreCase);
    private long _processSnapshotExpires;

    private IconLoader() { }

    public async Task<BitmapImage?> GetIconAsync(AppUsageRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        string cacheKey = AppIconIdentity.CreateProcessCacheKey(record);
        if (_iconCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var window = record.WindowHandle;
        var processId = record.ProcessId;
        await _extractionSlots.WaitAsync(ct);
        try
        {
            if (_iconCache.TryGetValue(cacheKey, out cached)) return cached;
            using var bitmap = await Task.Run(() => ExtractIcon(window, processId, cacheKey), ct);
            if (bitmap == null) return null;
            var resolved = await ConvertBitmapToBitmapImageAsync(bitmap, ct);
            return resolved == null ? null : _iconCache.GetOrAdd(cacheKey, resolved);
        }
        finally
        {
            _extractionSlots.Release();
        }
    }

    private Bitmap? ExtractIcon(IntPtr window, int processId, string processName)
    {
        try
        {
            if (processId != 0 && window != IntPtr.Zero)
                using (var owner = Process.GetProcessById(processId))
                    if (Win32Interop.GetWindowThreadProcessId(window, out var ownerId) != 0 &&
                        ownerId == processId && ApplicationNameNormalizer.NormalizeProcessName(owner.ProcessName)
                            .Equals(processName, StringComparison.OrdinalIgnoreCase))
                    {
                        var handle = Win32Interop.GetWindowIcon(window);
                        if (handle != IntPtr.Zero)
                            return Icon.FromHandle(handle).ToBitmap();
                    }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ExternalException) { }

        if (TryExtractExecutableIcon(processId, processName) is { } direct)
            return direct;

        foreach (var pid in GetMatchingProcesses(processName))
        {
            if (pid != processId && TryExtractExecutableIcon(pid, processName) is { } matched)
                return matched;
        }
        return null;
    }

    private static async Task<BitmapImage?> ConvertBitmapToBitmapImageAsync(Bitmap bitmap, CancellationToken ct)
    {
        try
        {
            using var memStream = new MemoryStream();
            bitmap.Save(memStream, ImageFormat.Png);

            var bmpImage = new BitmapImage();
            using InMemoryRandomAccessStream ras = new();
            using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(memStream.ToArray());
                await writer.StoreAsync().AsTask(ct);
                await writer.FlushAsync().AsTask(ct);
            }
            ras.Seek(0);
            await bmpImage.SetSourceAsync(ras);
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
        try
        {
            var path = Win32Interop.TryGetProcessImagePath(processId);
            if (path == null || ExecutableFilePath.GetDriveType(path) is null or DriveType.Network ||
                !ApplicationNameNormalizer.NormalizeProcessName(Path.GetFileNameWithoutExtension(path))
                    .Equals(processName, StringComparison.OrdinalIgnoreCase))
                return null;

            if (Win32Interop.ExtractIconEx(path, 0, out var handle, IntPtr.Zero, 1) != 1 || handle == IntPtr.Zero)
                return null;

            try { return Icon.FromHandle(handle).ToBitmap(); }
            finally { Win32Interop.DestroyIcon(handle); }
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException) { return null; }
    }
}
