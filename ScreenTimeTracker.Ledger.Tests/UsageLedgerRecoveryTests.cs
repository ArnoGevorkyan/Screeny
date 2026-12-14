using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using SQLitePCL;
using ScreenTimeTracker.Tests;
using System.Diagnostics;
using System.Threading.Channels;

namespace ScreenTimeTracker.Ledger.Tests;

[TestClass]
[DoNotParallelize]
public sealed class UsageLedgerRecoveryTests : LedgerFixture
{
    [TestMethod]
    public async Task Enqueue_ReadOnlyPooledHandle_CommitsHeadOnOriginalLedgerBeforeReplay()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("Requires Windows file sharing and SQLite's Windows file identity.");

        var seed = CreateSlice("fixture-seed", Start, 4);
        using (var setup = OpenDatabase())
            Assert.AreEqual(PersistenceResult.Saved, setup.SaveSliceWithResult(seed));
        using var db = OpenDatabase();
        var seeded = ReadRows();
        Assert.HasCount(1, seeded);
        SqliteConnection.ClearAllPools();

        var pooled = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
        using (File.Open(DatabasePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.AreEqual(1, ReadOnly(pooled), "The sharing restriction did not prime a read-only connection.");

        Assert.AreEqual(1, ReadOnly(pooled), "Unverified: the pooled connection was writable after release.");
        Assert.AreEqual(0, ReadOnly(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString()), "Unverified: a fresh connection could not open the original ledger for writing.");

        var firstHealth = new TaskCompletionSource<PersistenceHealthStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drainedHealth = new TaskCompletionSource<PersistenceHealthStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new UsageSliceWriter(db, (health, drained, _) =>
        {
            firstHealth.TrySetResult(health);
            if (drained)
                drainedHealth.TrySetResult(health);
        });
        var head = CreateSlice("fixture-head", Start.AddMinutes(1), 8);
        var fresh = CreateSlice("fixture-fresh", Start.AddMinutes(2), 5);
        (int Pending, bool Lost) stopped;
        try
        {
            writer.Enqueue(head);
            var health = await firstHealth.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var afterDrain = await drainedHealth.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var recovered = ReadRows();
            Assert.HasCount(2, recovered, $"First offer did not persist before replay; first health: {health}.");
            Assert.AreEqual(seeded[0], recovered[0]);
            Assert.AreEqual(VisitFields(head), recovered[1].Visit);
            Assert.AreEqual(PersistenceHealthStatus.RetryableIssue, health);
            Assert.AreEqual(PersistenceHealthStatus.Healthy, afterDrain);

            writer.Enqueue(head);
            writer.Enqueue(fresh);
            Assert.IsTrue(await writer.WaitForDrainAsync());
            var final = ReadRows();
            Assert.HasCount(3, final);
            CollectionAssert.AreEqual(recovered, final[..2]);
            Assert.AreEqual(VisitFields(fresh), final[2].Visit);
        }
        finally
        {
            stopped = writer.Stop();
        }
        Assert.AreEqual((0, false), stopped);
    }

    [TestMethod]
    public async Task Enqueue_TemporarilyReadOnlyLedger_SavesQueuedAndLaterVisits()
    {
        using var db = OpenDatabase();
        var seed = CreateSlice("fixture-seed", Start, 4);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(seed));
        SqliteConnection.ClearAllPools();

        var first = new TaskCompletionSource<PersistenceHealthStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new UsageSliceWriter(db, (health, _, _) => first.TrySetResult(health));
        var blocked = CreateSlice("fixture-blocked", Start.AddMinutes(1), 8);
        var later = CreateSlice("fixture-later", Start.AddMinutes(2), 5);
        (int Pending, bool Lost) stopped;
        File.SetAttributes(DatabasePath, FileAttributes.ReadOnly);
        try
        {
            writer.Enqueue(blocked);
            Assert.AreEqual(PersistenceHealthStatus.RetryableIssue, await first.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            RestoreWriteAccess();
            Assert.IsTrue(await writer.WaitForDrainAsync());

            writer.Enqueue(later);
            Assert.IsTrue(await writer.WaitForDrainAsync());
            CollectionAssert.AreEqual(new[] { VisitFields(seed), VisitFields(blocked), VisitFields(later) },
                ReadRows().Select(row => row.Visit).ToArray());
            Assert.IsTrue(db.IsDatabaseInitialized());
        }
        finally
        {
            RestoreWriteAccess();
            stopped = writer.Stop();
        }
        Assert.AreEqual((0, false), stopped);

        void RestoreWriteAccess()
        {
            foreach (var file in new[] { DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm" })
                if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    [TestMethod]
    public async Task Reports_BusyVisitCommits_CountItOnceBeforeAndAfterDrain()
    {
        using var database = OpenDatabase();
        var prior = CreateSlice("fixture-prior", Start.AddDays(-1), 9);
        var seed = CreateSlice("fixture-seed", Start, 6);
        var pending = CreateSlice("fixture-pending", Start.AddMinutes(1), 12);
        Assert.AreEqual(PersistenceResult.Saved, database.SaveSliceWithResult(prior));
        Assert.AreEqual(PersistenceResult.Saved, database.SaveSliceWithResult(seed));
        var original = ReadRows();

        using var locker = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        locker.Open();
        using var transaction = locker.BeginTransaction(deferred: false);
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource<PersistenceHealthStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new UsageSliceWriter(database, (health, complete, _) =>
        {
            if (health == PersistenceHealthStatus.RetryableIssue)
                busy.TrySetResult();
            if (complete)
                drained.TrySetResult(health);
        });
        try
        {
            writer.Enqueue(pending);
            await busy.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var captured = new UsageReportSnapshot(writer.SnapshotPending(prior.Date, seed.Date), null, null);
            Assert.HasCount(1, captured.Pending);
            CollectionAssert.AreEqual(original, ReadRows());
            CheckReports(captured);

            transaction.Rollback();
            Assert.AreEqual(PersistenceHealthStatus.Healthy, await drained.Task.WaitAsync(TimeSpan.FromSeconds(8)));
            CheckReports(captured);
            CheckReports(new(writer.SnapshotPending(prior.Date, seed.Date), null, null));

            var committed = ReadRows();
            Assert.HasCount(3, committed);
            CollectionAssert.AreEqual(original, committed[..2]);
            Assert.AreEqual(VisitFields(pending), committed[2].Visit);
        }
        finally
        {
            writer.Stop();
        }

        void CheckReports(UsageReportSnapshot snapshot)
        {
            var chart = new List<AppUsageRecord>();
            var today = database.GetDetailRecordsWithLive(seed.Date, snapshot, chart, requireHistory: true);
            var range = database.GetDashboardRecordsWithLive(prior.Date, seed.Date, snapshot, includeAllStoredRows: true);
            Assert.IsNotNull(today);
            Assert.IsNotNull(range);
            var todayExpected = new[] { ("fixture-pending", 12d), ("fixture-seed", 6d) };
            var rangeExpected = new[] { ("fixture-pending", 12d), ("fixture-prior", 9d), ("fixture-seed", 6d) };
            CollectionAssert.AreEqual(todayExpected, Durations(today));
            CollectionAssert.AreEqual(todayExpected, Durations(chart));
            CollectionAssert.AreEqual(rangeExpected, Durations(range));
        }

        static (string, double)[] Durations(IEnumerable<AppUsageRecord> visits) =>
            visits.OrderBy(visit => visit.ProcessName, StringComparer.Ordinal)
                .Select(visit => (visit.ProcessName, visit.Duration.TotalSeconds)).ToArray();
    }

    [TestMethod]
    public async Task Enqueue_SuccessUnderStickyHistoryIncomplete_ReportsNoRefusal()
    {
        using var database = OpenDatabase();
        using var control = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        control.Open();
        using var trigger = control.CreateCommand();
        trigger.CommandText = """
            CREATE TRIGGER refuse_fixture BEFORE INSERT ON app_usage
            WHEN new.process_name = 'fixture-refused'
            BEGIN SELECT RAISE(ABORT, 'fixture refusal'); END;
            """;
        trigger.ExecuteNonQuery();

        var completions = Channel.CreateUnbounded<(PersistenceHealthStatus Health, UsageSlice? Refused)>();
        var writer = new UsageSliceWriter(database, (health, drained, refused) =>
        {
            if (drained)
                completions.Writer.TryWrite((health, refused));
        });
        var rejected = CreateSlice("fixture-refused", Start, 12);
        var accepted = CreateSlice("fixture-accepted", Start.AddMinutes(1), 8);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            writer.Enqueue(rejected);
            var first = await completions.Reader.ReadAsync(timeout.Token);
            Assert.AreEqual(PersistenceHealthStatus.HistoryIncomplete, first.Health);
            Assert.AreSame(rejected, first.Refused);
            Assert.IsTrue(writer.WasTerminallyRefused(rejected));

            writer.Enqueue(accepted);
            var second = await completions.Reader.ReadAsync(timeout.Token);
            Assert.AreEqual(first.Health, second.Health);
            Assert.IsNull(second.Refused);
            Assert.IsFalse(writer.WasTerminallyRefused(accepted));
            var rows = ReadRows();
            Assert.HasCount(1, rows);
            Assert.AreEqual(VisitFields(accepted), rows[0].Visit);
        }
        finally
        {
            writer.Stop();
        }
    }

    [TestMethod]
    public void GetDetailRecordsWithLive_StoredFriendlyNames_DisplaysThemByProcess()
    {
        using var db = OpenDatabase();
        foreach (var (start, seconds) in new[] { (Start, 60), (Start.AddMinutes(5), 30) })
        {
            Assert.IsTrue(UsageSlice.TryCreate("msedge", "Microsoft Edge", "Fixture page", start, start.AddSeconds(seconds),
                TimeSpan.FromSeconds(seconds), out var slice));
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice!));
        }
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var legacy = connection.CreateCommand();
            legacy.CommandText = """
                INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused)
                VALUES ($date, 'notepad', NULL, $start, $end, 20000, 0)
                """;
            legacy.Parameters.AddWithValue("$date", Start.ToString("yyyy-MM-dd"));
            legacy.Parameters.AddWithValue("$start", Start.AddMinutes(10).ToString("o"));
            legacy.Parameters.AddWithValue("$end", Start.AddMinutes(10).AddSeconds(20).ToString("o"));
            legacy.ExecuteNonQuery();
        }

        var visits = new List<AppUsageRecord>();
        var apps = db.GetDetailRecordsWithLive(Start.Date, new UsageReportSnapshot([], null, null), visits, requireHistory: true)!;
        var range = db.GetRawRecordsForDateRange(Start.Date, Start.Date);

        CollectionAssert.AreEqual(
            new[] { "msedge Microsoft Edge 00:01:30", "notepad notepad 00:00:20" },
            apps.Select(app => $"{app.ProcessName} {app.DisplayName} {app.Duration}").ToArray());
        CollectionAssert.AreEqual(
            new[] { "Microsoft Edge", "Microsoft Edge", "notepad" },
            visits.Select(visit => visit.DisplayName).ToArray());
        CollectionAssert.AreEqual(
            new[] { "Microsoft Edge", "Microsoft Edge", "notepad" },
            range.Select(visit => visit.DisplayName).ToArray());
    }

    [TestMethod]
    public void GetDetailRecordsWithLive_LegacyGenericWindowsName_ShowsProcessName()
    {
        using var db = OpenDatabase();
        Assert.IsTrue(UsageSlice.TryCreate("cmd", "Microsoft® Windows® Operating System", "Fixture shell", Start, Start.AddSeconds(30),
            TimeSpan.FromSeconds(30), out var slice));
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice!));

        var visits = new List<AppUsageRecord>();
        var apps = db.GetDetailRecordsWithLive(Start.Date, new UsageReportSnapshot([], null, null), visits, requireHistory: true)!;
        var range = db.GetRawRecordsForDateRange(Start.Date, Start.Date);

        CollectionAssert.AreEqual(new[] { "cmd", "cmd", "cmd" },
            apps.Concat(visits).Concat(range).Select(record => record.DisplayName).ToArray());
        Assert.AreEqual("Microsoft® Windows® Operating System", range.Single().ApplicationName);
    }

    [TestMethod]
    public void GetDetailRecordsWithLive_LegacyFocusedFinishedRow_CountsStoredDuration()
    {
        using var db = OpenDatabase();
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var legacy = connection.CreateCommand();
            legacy.CommandText = """
                INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused, last_updated)
                VALUES ($date, 'notepad', 'Notepad', $start, $end, 600000, 1, $end)
                """;
            legacy.Parameters.AddWithValue("$date", Start.ToString("yyyy-MM-dd"));
            legacy.Parameters.AddWithValue("$start", Start.ToString("o"));
            legacy.Parameters.AddWithValue("$end", Start.AddMinutes(10).ToString("o"));
            legacy.ExecuteNonQuery();
        }
        var stored = ReadRows();

        var visits = new List<AppUsageRecord>();
        var apps = db.GetDetailRecordsWithLive(Start.Date, new UsageReportSnapshot([], null, null), visits, requireHistory: true)!;
        var range = db.GetDashboardRecordsWithLive(Start.Date, Start.Date, new UsageReportSnapshot([], null, null), includeAllStoredRows: true)!;

        var tenMinutes = TimeSpan.FromMinutes(10);
        Assert.AreEqual(tenMinutes, apps.Single().Duration);
        Assert.AreEqual(tenMinutes, visits.Single().Duration);
        Assert.AreEqual(tenMinutes, range.Single().Duration);
        Assert.IsFalse(range.Single().IsFocused);
        CollectionAssert.AreEqual(stored, ReadRows());
    }

    [TestMethod]
    public void GetDetailRecordsWithLive_OnlyListIfMissing_ReturnsNullWhenSatisfiedAndBuildsListWhenMissing()
    {
        using var db = OpenDatabase();
        var stored = CreateSlice("fixture-editor", Start, 30);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(stored));

        var liveStart = Start.AddMinutes(5);
        var liveDuration = TimeSpan.FromSeconds(15);
        AppUsageRecord NewOpenLive() => CreateOpenLiveVisit(liveStart, liveDuration, 42, 420, "Live Doc");

        var satisfiedEvidence = new UsageReportEvidence(shown: [stored.StorageKey], refused: [stored.StorageKey]);
        var satisfiedHourly = new List<AppUsageRecord>();
        var skipped = db.GetDetailRecordsWithLive(
            Start.Date,
            new UsageReportSnapshot([], new(NewOpenLive(), new TaskCompletionSource<UsageSlice?>().Task), satisfiedEvidence),
            satisfiedHourly,
            requireHistory: true,
            onlyListIfMissing: true);

        Assert.IsNull(skipped);
        Assert.IsFalse(satisfiedEvidence.HasMissing);
        Assert.IsTrue(satisfiedEvidence.Committed.Contains(stored.StorageKey));
        Assert.IsNull(satisfiedEvidence.ListedOpenVisit);
        Assert.HasCount(2, satisfiedHourly);
        Assert.AreEqual(liveStart + liveDuration, satisfiedHourly.Single(r => r.ProcessName == "fixture-live").EndTime);

        var noEvidenceHourly = new List<AppUsageRecord>();
        var skippedWithoutEvidence = db.GetDetailRecordsWithLive(
            Start.Date,
            new UsageReportSnapshot([], new(NewOpenLive(), new TaskCompletionSource<UsageSlice?>().Task), null),
            noEvidenceHourly,
            requireHistory: true,
            onlyListIfMissing: true);

        Assert.IsNull(skippedWithoutEvidence);
        Assert.HasCount(2, noEvidenceHourly);

        var missing = CreateSlice("fixture-missing", Start.AddMinutes(1), 10);
        var missingEvidence = new UsageReportEvidence(refused: [missing.StorageKey]);
        var missingHourly = new List<AppUsageRecord>();
        var rebuilt = db.GetDetailRecordsWithLive(
            Start.Date,
            new UsageReportSnapshot([], new(NewOpenLive(), new TaskCompletionSource<UsageSlice?>().Task), missingEvidence),
            missingHourly,
            requireHistory: true,
            onlyListIfMissing: true);

        Assert.IsNotNull(rebuilt);
        Assert.IsTrue(missingEvidence.HasMissing);
        Assert.AreEqual(("fixture-live", liveStart), missingEvidence.ListedOpenVisit);
        CollectionAssert.AreEqual(new[] { "fixture-editor", "fixture-live" }, rebuilt.Select(r => r.ProcessName).ToArray());
        var groupedLive = rebuilt.Single(r => r.ProcessName == "fixture-live");
        Assert.AreEqual(liveDuration, groupedLive.Duration);
        Assert.IsNull(groupedLive.EndTime);
        Assert.AreEqual((IntPtr)42, groupedLive.WindowHandle);
        Assert.AreEqual(420, groupedLive.ProcessId);
        Assert.AreEqual("Live Doc", groupedLive.WindowTitle);
        Assert.HasCount(2, missingHourly);
        Assert.AreEqual(liveStart + liveDuration, missingHourly.Single(r => r.ProcessName == "fixture-live").EndTime);
    }

    [TestMethod]
    public void GetDetailRecordsWithLive_UninitializedDatabase_FallsBackToLiveVisitWhenHistoryOptional()
    {
        File.WriteAllText(DatabasePath, "corrupt sqlite header");
        using var db = new DatabaseService(DatabasePath);
        Assert.IsFalse(db.IsDatabaseInitialized());
        Assert.IsTrue(db.HasDamagedHistory);

        var liveDuration = TimeSpan.FromSeconds(20);
        AppUsageRecord NewOpenLive() => CreateOpenLiveVisit(Start, liveDuration, 77, 770, "Unsaved Work");

        Assert.ThrowsExactly<InvalidOperationException>(() => db.GetDetailRecordsWithLive(
            Start.Date,
            new UsageReportSnapshot([], new(NewOpenLive(), new TaskCompletionSource<UsageSlice?>().Task), null),
            requireHistory: true));

        var openWithoutHourly = NewOpenLive();
        var appsOnly = db.GetDetailRecordsWithLive(
            Start.Date,
            new UsageReportSnapshot([], new(openWithoutHourly, new TaskCompletionSource<UsageSlice?>().Task), null),
            hourlyRecords: null,
            requireHistory: false);

        Assert.IsNotNull(appsOnly);
        var singleWithoutHourly = appsOnly.Single();
        Assert.AreEqual("fixture-live", singleWithoutHourly.ProcessName);
        Assert.AreEqual(liveDuration, singleWithoutHourly.Duration);
        Assert.IsNull(singleWithoutHourly.EndTime);
        Assert.IsNull(openWithoutHourly.EndTime);
        Assert.AreEqual((IntPtr)77, singleWithoutHourly.WindowHandle);
        Assert.AreEqual(770, singleWithoutHourly.ProcessId);
        Assert.AreEqual("Unsaved Work", singleWithoutHourly.WindowTitle);

        var hourly = new List<AppUsageRecord>();
        var evidence = new UsageReportEvidence();
        var appsWithHourly = db.GetDetailRecordsWithLive(
            Start.Date,
            new UsageReportSnapshot([], new(NewOpenLive(), new TaskCompletionSource<UsageSlice?>().Task), evidence),
            hourly,
            requireHistory: false);

        Assert.IsNotNull(appsWithHourly);
        var singleWithHourly = appsWithHourly.Single();
        Assert.AreEqual("fixture-live", singleWithHourly.ProcessName);
        Assert.AreEqual(liveDuration, singleWithHourly.Duration);
        Assert.IsNull(singleWithHourly.EndTime);
        Assert.AreEqual(("fixture-live", Start), evidence.ListedOpenVisit);
        Assert.AreEqual(Start + liveDuration, hourly.Single().EndTime);
    }

    [TestMethod]
    public async Task Reset_StoppedWhileBlocked_WaitsForDrainDuringResetAndNeverRestartsAfterStop()
    {
        var db = OpenDatabase();
        var healthEvents = 0;
        var writer = new UsageSliceWriter(db, (_, _, _) => Interlocked.Increment(ref healthEvents));
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(CreateSlice("fixture-seed", Start, 10)));
        InstallDeleteAbortTrigger(DatabasePath);

        using var blocker = OpenWriteLock(DatabasePath, out var lockTx);
        try
        {
            var resetTask = StartResetAsync(writer);
            await Task.Delay(150);

            writer.Enqueue(CreateSlice("fixture-after-reset-start", Start.AddMinutes(1), 60));

            var sw = Stopwatch.StartNew();
            bool drained = await writer.WaitForDrainAsync();
            sw.Stop();
            Assert.IsFalse(drained);
            Assert.IsGreaterThanOrEqualTo(2500L, sw.ElapsedMilliseconds,
                $"WaitForDrainAsync must wait across a paused Reset instead of returning in {sw.ElapsedMilliseconds}ms.");

            var (unsavedAtStop, _) = writer.Stop();
            Assert.AreEqual(1, unsavedAtStop);
            db.Dispose();

            lockTx.Rollback();
            blocker.Close();

            bool resetOk = await resetTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(resetOk);
            await Task.Delay(300);

            Assert.HasCount(1, writer.SnapshotPending(Start.Date, Start.Date),
                "DrainAsync must not restart after Stop() and DatabaseService.Dispose().");
            Assert.AreEqual(0, Volatile.Read(ref healthEvents),
                "Stopped writer must not emit post-stop health callbacks.");
            Assert.HasCount(1, ReadRows(), "Stopped writer must not write queued slices after Stop().");
        }
        finally
        {
            lockTx.Dispose();
            writer.Stop();
            db.Dispose();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WaitForDrainAsync_ResetCompletesWithinTimeout_WaitsForResetAndSubsequentDrain(bool resetSucceeds)
    {
        using var db = OpenDatabase();
        var writer = new UsageSliceWriter(db, (_, _, _) => { });
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(CreateSlice("fixture-seed", Start, 10)));
        if (!resetSucceeds)
            InstallDeleteAbortTrigger(DatabasePath);

        using var blocker = OpenWriteLock(DatabasePath, out var lockTx);
        try
        {
            var resetTask = StartResetAsync(writer);
            await Task.Delay(150);

            var queued = CreateSlice("fixture-during-reset", Start.AddMinutes(1), 25);
            writer.Enqueue(queued);

            var waitTask = writer.WaitForDrainAsync();
            await Task.Delay(200);
            Assert.IsFalse(waitTask.IsCompleted, "WaitForDrainAsync must stay pending while Reset holds the pause.");

            lockTx.Rollback();
            blocker.Close();

            Assert.AreEqual(resetSucceeds, await resetTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(await waitTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsEmpty(writer.SnapshotPending(Start.Date, Start.Date));

            var rows = ReadRows();
            if (resetSucceeds)
            {
                Assert.IsEmpty(rows);
            }
            else
            {
                Assert.HasCount(2, rows);
                Assert.AreEqual(VisitFields(queued), rows[1].Visit);
            }
        }
        finally
        {
            lockTx.Dispose();
            writer.Stop();
        }
    }

    [TestMethod]
    public async Task Stop_DuringBlockedReset_WakesWaitForDrainAndBlocksLaterResetAndEnqueue()
    {
        using var db = OpenDatabase();
        var healthEvents = 0;
        var writer = new UsageSliceWriter(db, (_, _, _) => Interlocked.Increment(ref healthEvents));
        var seed = CreateSlice("fixture-seed", Start, 10);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(seed));
        InstallDeleteAbortTrigger(DatabasePath);

        using var blocker = OpenWriteLock(DatabasePath, out var lockTx);
        try
        {
            var resetTask = StartResetAsync(writer);
            await Task.Delay(150);

            writer.Enqueue(CreateSlice("fixture-queued", Start.AddMinutes(1), 15));
            var waitTask = writer.WaitForDrainAsync();
            await Task.Delay(150);

            var sw = Stopwatch.StartNew();
            var firstStop = writer.Stop();
            bool drained = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
            sw.Stop();

            Assert.AreEqual((1, false), firstStop);
            Assert.IsFalse(drained);
            Assert.IsLessThan(1500L, sw.ElapsedMilliseconds, "Stop() should wake WaitForDrainAsync promptly.");
            Assert.AreEqual(firstStop, writer.Stop(), "Stop() must be idempotent.");
            Assert.IsFalse(writer.Reset(), "Reset() after Stop() must refuse without wiping.");

            writer.Enqueue(CreateSlice("fixture-after-stop", Start.AddMinutes(2), 15));
            Assert.HasCount(1, writer.SnapshotPending(Start.Date, Start.Date));

            lockTx.Rollback();
            blocker.Close();
            Assert.IsFalse(await resetTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(0, Volatile.Read(ref healthEvents));
            Assert.HasCount(1, ReadRows());
        }
        finally
        {
            lockTx.Dispose();
            writer.Stop();
        }
    }

    [TestMethod]
    public async Task Reset_ConcurrentCalls_SerializeWithoutDeadlockAndResumeDraining()
    {
        using var db = OpenDatabase();
        var writer = new UsageSliceWriter(db, (_, _, _) => { });
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(CreateSlice("fixture-seed", Start, 10)));

        using var blocker = OpenWriteLock(DatabasePath, out var lockTx);
        try
        {
            var firstReset = StartResetAsync(writer);
            await Task.Delay(150);
            var secondReset = StartResetAsync(writer);
            await Task.Delay(100);

            lockTx.Rollback();
            blocker.Close();

            Assert.IsTrue(await firstReset.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(await secondReset.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsEmpty(ReadRows());

            var after = CreateSlice("fixture-after-concurrent-reset", Start.AddMinutes(3), 20);
            writer.Enqueue(after);
            Assert.IsTrue(await writer.WaitForDrainAsync());
            Assert.HasCount(1, ReadRows());
            Assert.AreEqual(VisitFields(after), ReadRows()[0].Visit);
        }
        finally
        {
            lockTx.Dispose();
            writer.Stop();
        }
    }

    private static AppUsageRecord CreateOpenLiveVisit(DateTime start, TimeSpan duration, int handle, int processId, string title) => new()
    {
        ProcessName = "fixture-live",
        ApplicationName = "Fixture Live",
        Date = start.Date,
        StartTime = start,
        IsFocused = true,
        WindowHandle = (IntPtr)handle,
        ProcessId = processId,
        WindowTitle = title,
        _accumulatedDuration = duration
    };

    private static Task<bool> StartResetAsync(UsageSliceWriter writer)
    {
        using var started = new ManualResetEventSlim();
        var task = Task.Run(() =>
        {
            started.Set();
            return writer.Reset();
        });
        started.Wait();
        return task;
    }

    private static SqliteConnection OpenWriteLock(string dbPath, out SqliteTransaction transaction)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        connection.Open();
        transaction = connection.BeginTransaction(deferred: false);
        return connection;
    }

    private static void InstallDeleteAbortTrigger(string dbPath)
    {
        using var control = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        control.Open();
        using var cmd = control.CreateCommand();
        cmd.CommandText = """
            CREATE TRIGGER abort_reset_delete BEFORE DELETE ON app_usage
            BEGIN SELECT RAISE(ABORT, 'fixture reset failure'); END;
            """;
        cmd.ExecuteNonQuery();
    }

    private static int ReadOnly(string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        return raw.sqlite3_db_readonly(connection.Handle!, "main");
    }

    private static (string Process, string App, string Day, string Start, string End, long Milliseconds) VisitFields(UsageSlice slice) =>
        (slice.ProcessName, slice.ApplicationName, slice.Date.ToString("yyyy-MM-dd"),
         slice.StartTime.ToString("o"), slice.EndTime.ToString("o"), (long)slice.Duration.TotalMilliseconds);

    private StoredVisit[] ReadRows()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT id, process_name, app_name, date, start_time, end_time, duration, is_focused, last_updated FROM app_usage ORDER BY id";
        using var reader = query.ExecuteReader();
        var rows = new List<StoredVisit>();
        while (reader.Read())
        {
            Assert.IsFalse(reader.IsDBNull(5), "An open visit reached the finalized ledger.");
            rows.Add(new StoredVisit(reader.GetInt64(0), (reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetInt64(6)), reader.GetInt64(7), reader.GetString(8)));
        }
        return rows.ToArray();
    }

    private sealed record StoredVisit(long Id,
        (string Process, string App, string Day, string Start, string End, long Milliseconds) Visit,
        long IsFocused, string LastUpdated);
}
