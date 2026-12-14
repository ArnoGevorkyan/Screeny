namespace ScreenTimeTracker.Helpers;

internal sealed class BoundedIconCache<TIcon> where TIcon : class
{
    internal const int DefaultCapacity = 64;
    internal const int DefaultNegativeCapacity = 128;
    internal const long DefaultNegativeTtlMs = 30_000;
    internal const int MaxDecodePixels = 64;

    private readonly record struct CacheEntry(string Key, TIcon Icon);
    private readonly record struct NegativeEntry(long ExpiresTick64, IntPtr WindowHandle, int ProcessId);

    private readonly int _capacity;
    private readonly int _negativeCapacity;
    private readonly long _negativeTtlMs;
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _entries;
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly Dictionary<string, NegativeEntry> _negativeEntries;

    public BoundedIconCache(
        int capacity = DefaultCapacity,
        int negativeCapacity = DefaultNegativeCapacity,
        long negativeTtlMs = DefaultNegativeTtlMs)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (negativeCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(negativeCapacity));
        if (negativeTtlMs < 0) throw new ArgumentOutOfRangeException(nameof(negativeTtlMs));

        _capacity = capacity;
        _negativeCapacity = negativeCapacity;
        _negativeTtlMs = negativeTtlMs;
        _entries = new Dictionary<string, LinkedListNode<CacheEntry>>(capacity, StringComparer.OrdinalIgnoreCase);
        _negativeEntries = new Dictionary<string, NegativeEntry>(StringComparer.OrdinalIgnoreCase);
    }

    public int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    public int NegativeCount
    {
        get { lock (_lock) return _negativeEntries.Count; }
    }

    public bool TryGet(string key, out TIcon? icon)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                if (!ReferenceEquals(_lru.First, node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                }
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
            _negativeEntries.Remove(key);
            if (_entries.TryGetValue(key, out var existing))
            {
                existing.Value = new CacheEntry(key, icon);
                if (!ReferenceEquals(_lru.First, existing))
                {
                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                }
                return icon;
            }

            if (_entries.Count >= _capacity && _lru.Last is { } oldest)
            {
                _lru.RemoveLast();
                _entries.Remove(oldest.Value.Key);
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, icon));
            _lru.AddFirst(node);
            _entries[key] = node;
            return icon;
        }
    }

    public bool IsNegativelyCached(string key, IntPtr windowHandle, int processId, long nowTick64)
    {
        if (_negativeTtlMs == 0) return false;

        lock (_lock)
        {
            if (!_negativeEntries.TryGetValue(key, out var entry))
                return false;

            if (nowTick64 >= entry.ExpiresTick64)
            {
                _negativeEntries.Remove(key);
                return false;
            }

            bool hasNewLiveTarget =
                (windowHandle != IntPtr.Zero && windowHandle != entry.WindowHandle) ||
                (processId != 0 && processId != entry.ProcessId);
            if (hasNewLiveTarget)
            {
                _negativeEntries.Remove(key);
                return false;
            }

            return true;
        }
    }

    public void RecordMiss(string key, IntPtr windowHandle, int processId, long nowTick64)
    {
        if (_negativeTtlMs == 0) return;

        lock (_lock)
        {
            if (_entries.ContainsKey(key)) return;

            _negativeEntries[key] = new NegativeEntry(nowTick64 + _negativeTtlMs, windowHandle, processId);
            if (_negativeEntries.Count > _negativeCapacity)
            {
                PurgeExpiredLocked(nowTick64);
                if (_negativeEntries.Count > _negativeCapacity)
                {
                    string? oldestKey = null;
                    long earliestExpiry = long.MaxValue;
                    foreach (var kv in _negativeEntries)
                    {
                        if (kv.Value.ExpiresTick64 < earliestExpiry)
                        {
                            earliestExpiry = kv.Value.ExpiresTick64;
                            oldestKey = kv.Key;
                        }
                    }
                    if (oldestKey != null) _negativeEntries.Remove(oldestKey);
                }
            }
        }
    }

    public void PurgeExpiredMisses(long nowTick64)
    {
        lock (_lock)
            PurgeExpiredLocked(nowTick64);
    }

    private void PurgeExpiredLocked(long nowTick64)
    {
        if (_negativeEntries.Count == 0) return;

        List<string>? expired = null;
        foreach (var kv in _negativeEntries)
        {
            if (nowTick64 >= kv.Value.ExpiresTick64)
                (expired ??= []).Add(kv.Key);
        }

        if (expired != null)
        {
            foreach (var key in expired)
                _negativeEntries.Remove(key);
        }
    }

    public static (int? DecodeWidth, int? DecodeHeight) CalculateDecodeDimensions(
        int sourceWidth,
        int sourceHeight,
        int maxPixels = MaxDecodePixels)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || (sourceWidth <= maxPixels && sourceHeight <= maxPixels))
            return (null, null);

        return sourceWidth >= sourceHeight ? (maxPixels, null) : (null, maxPixels);
    }
}
