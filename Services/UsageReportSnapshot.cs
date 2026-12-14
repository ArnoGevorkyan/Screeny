using ScreenTimeTracker.Models;

namespace ScreenTimeTracker.Services;

internal readonly record struct UsageReportSnapshot(UsageSlice[] Pending, UsageReportSnapshot.LiveVisit? Live, UsageReportEvidence? Evidence)
{
#if !LEDGER_TEST
    public static UsageReportSnapshot Capture(
        WindowTrackingService? tracker, UsageSliceWriter writer, DateTime start, DateTime end, bool includeLive = true,
        UsageReportEvidence? evidence = null)
    {
        var today = DateTime.Today;
        var live = includeLive && start.Date <= today && today <= end.Date ? tracker?.CaptureLiveVisit(today) : null;
        var pending = writer.SnapshotPending(start.Date, end.Date);
        return new(pending, live, live != null || pending.Length > 0 || evidence?.HasShown == true ? evidence : null);
    }
#endif

    internal sealed class LiveVisit(AppUsageRecord record, Task<UsageSlice?> finalization)
    {
        public StoredUsageSliceKey? FinalizedKey =>
            finalization.IsCompletedSuccessfully ? finalization.Result?.StorageKey : null;
        public AppUsageRecord? UnrepresentedRecord { get; private set; } = record;
        public void MarkRepresented() => UnrepresentedRecord = null;
        internal LiveVisit? Clone() => UnrepresentedRecord is { } current
            ? new(current.CreateSnapshot(), finalization)
            : null;
    }
}

internal sealed class UsageReportEvidence(IEnumerable<StoredUsageSliceKey>? shown = null, IEnumerable<StoredUsageSliceKey>? refused = null)
{
    private readonly HashSet<StoredUsageSliceKey> _shown = shown == null ? [] : new(shown);
    private readonly HashSet<StoredUsageSliceKey> _missing = refused == null ? [] : new(refused);
    public HashSet<StoredUsageSliceKey> Committed { get; } = [];
    public (string Process, DateTime Start)? ListedOpenVisit { get; set; }
    public bool HasShown => _shown.Count > 0;
    public bool HasMissing => _missing.Count > 0;

    public void Observe(StoredUsageSliceKey key, bool pending)
    {
        _missing.Remove(key);
        if (!pending && _shown.Contains(key)) Committed.Add(key);
    }

    internal bool NeedsDate(string date)
    {
        foreach (var key in _shown)
            if (string.Equals(key.Date, date, StringComparison.Ordinal)) return true;
        foreach (var key in _missing)
            if (string.Equals(key.Date, date, StringComparison.Ordinal)) return true;
        return false;
    }
}
