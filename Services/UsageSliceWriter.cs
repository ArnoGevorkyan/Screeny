using System.Runtime.CompilerServices;
using ScreenTimeTracker.Models;

namespace ScreenTimeTracker.Services;

public enum PersistenceResult
{
    Saved,
    DuplicateIgnored,
    RetryableFailure,
    FatalFailure,
    AccessFailure
}

internal sealed class UsageSliceWriter(DatabaseService database, Action<PersistenceHealthStatus, bool, UsageSlice?> reportHealth)
{
    private const int MaxPendingSlices = 1024;
    private const int MaxAccessRetries = 8;
    private const long DrainWaitMilliseconds = 3_000;
    private readonly object _gate = new();
    private readonly Queue<UsageSlice> _pending = new();
    private static readonly object Refusal = new();
    private readonly ConditionalWeakTable<UsageSlice, object> _refused = new();
    private readonly TaskCompletionSource _stoppedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _drain;
    private TaskCompletionSource? _reset;
    private bool _stopped;
    private PersistenceHealthStatus _health;
    private int _headAccessRetries;

    public UsageSlice[] SnapshotPending(DateTime start, DateTime end)
    {
        lock (_gate)
        {
            if (_pending.Count == 0) return [];
            return _pending.Where(slice => slice.Date >= start && slice.Date <= end).ToArray();
        }
    }

    public bool WasTerminallyRefused(UsageSlice slice) => _refused.TryGetValue(slice, out _);

    public void Enqueue(UsageSlice slice)
    {
        lock (_gate)
        {
            if (_stopped) return;
            if (_pending.Count == MaxPendingSlices)
            {
                SetHealth(PersistenceHealthStatus.HistoryIncomplete, refused: slice);
                return;
            }

            _pending.Enqueue(slice);
            StartDrain();
        }
    }

    public bool Reset()
    {
        TaskCompletionSource resetDone;
        Task? drain;
        while (true)
        {
            Task? activeReset;
            lock (_gate)
            {
                if (_stopped) return false;
                if (_reset != null)
                {
                    activeReset = _reset.Task;
                }
                else
                {
                    _reset = resetDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    drain = _drain;
                    break;
                }
            }

            Task.WhenAny(activeReset, _stoppedSignal.Task).GetAwaiter().GetResult();
        }

        bool deleted = false;
        try
        {
            drain?.GetAwaiter().GetResult();
            lock (_gate)
            {
                if (_stopped) return false;
            }

            deleted = database.WipeDatabase();
            return deleted;
        }
        finally
        {
            lock (_gate)
            {
                if (deleted)
                {
                    _pending.Clear();
                    _headAccessRetries = 0;
                    if (_stopped)
                        _health = PersistenceHealthStatus.Healthy;
                    else
                        SetHealth(PersistenceHealthStatus.Healthy);
                }

                _reset = null;
                StartDrain();
            }

            resetDone.TrySetResult();
        }
    }

    public async Task<bool> WaitForDrainAsync()
    {
        long deadline = Environment.TickCount64 + DrainWaitMilliseconds;
        while (true)
        {
            Task waitTask;
            bool waitingForReset = false;
            lock (_gate)
            {
                if (_drain != null)
                    waitTask = _drain;
                else if (_stopped || _pending.Count == 0)
                    return _pending.Count == 0;
                else if (_reset != null)
                {
                    waitTask = _reset.Task;
                    waitingForReset = true;
                }
                else
                    return false;
            }

            long remainingMs = deadline - Environment.TickCount64;
            if (remainingMs <= 0) break;

            try
            {
                var target = waitingForReset ? Task.WhenAny(waitTask, _stoppedSignal.Task) : waitTask;
                await target.WaitAsync(TimeSpan.FromMilliseconds(remainingMs)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                break;
            }
        }

        lock (_gate) return _pending.Count == 0;
    }

    public (int Pending, bool Lost) Stop()
    {
        Task? drain;
        lock (_gate)
        {
            _stopped = true;
            drain = _drain;
        }

        _stoppedSignal.TrySetResult();
        drain?.GetAwaiter().GetResult();
        lock (_gate) return (_pending.Count, _health == PersistenceHealthStatus.HistoryIncomplete);
    }

    private void StartDrain()
    {
        if (!_stopped && _reset == null && _drain == null && _pending.Count > 0)
            _drain = Task.Run(DrainAsync);
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            UsageSlice slice;
            lock (_gate)
            {
                if (_stopped || _reset != null || _pending.Count == 0)
                {
                    _drain = null;
                    return;
                }

                slice = _pending.Peek();
            }

            var result = database.SaveSliceWithResult(slice);
            lock (_gate)
            {
                if (result == PersistenceResult.AccessFailure)
                    result = _headAccessRetries++ < MaxAccessRetries
                        ? PersistenceResult.RetryableFailure : PersistenceResult.FatalFailure;

                if (result != PersistenceResult.RetryableFailure)
                {
                    _pending.Dequeue();
                    _headAccessRetries = 0;
                }

                bool drained = _pending.Count == 0;
                var health = (_health, result) switch
                {
                    (PersistenceHealthStatus.HistoryIncomplete, _) or (_, PersistenceResult.FatalFailure)
                        => PersistenceHealthStatus.HistoryIncomplete,
                    (_, PersistenceResult.RetryableFailure) => PersistenceHealthStatus.RetryableIssue,
                    _ => drained ? PersistenceHealthStatus.Healthy : _health
                };
                SetHealth(health, drained, result == PersistenceResult.FatalFailure ? slice : null);
            }

            if (result == PersistenceResult.RetryableFailure)
                await Task.Delay(500).ConfigureAwait(false);
        }
    }

    private void SetHealth(PersistenceHealthStatus health, bool drained = false, UsageSlice? refused = null)
    {
        if (refused != null) _refused.AddOrUpdate(refused, Refusal);
        if (health == _health && !drained && refused == null) return;
        _health = health;
        reportHealth(health, drained, refused);
    }
}
