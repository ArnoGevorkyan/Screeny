using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Ledger.Tests;

[TestClass]
[DoNotParallelize]
public sealed class LedgerPersistenceAndIntegrityPropertyTests : LedgerFixture
{
    private static readonly string[] Cultures = ["en-US", "th-TH", "ar-SA", "fa-IR", "ja-JP"];

    private sealed record FractionalSliceSpec(
        string Process,
        string AppName,
        DateTimeOffset Start,
        long DurationTicks,
        string SaveCulture,
        string ReadCulture)
    {
        public override string ToString() =>
            $"{Process} @ {Start:o} +{DurationTicks}ticks ({SaveCulture} -> {ReadCulture})";
    }

    [TestMethod]
    public void SaveAndReplay_AcrossCulturesAndFractionalMs_IsIdempotentAndLossless()
    {
        var anchorDays = new[]
        {
            new DateTimeOffset(2024, 2, 29, 23, 55, 0, TimeSpan.FromHours(-8)), // Leap day
            new DateTimeOffset(2026, 3, 8, 1, 50, 0, TimeSpan.FromHours(-5)),  // Spring-forward day
            new DateTimeOffset(2026, 11, 1, 1, 10, 0, TimeSpan.FromHours(-4)), // Fall-back day
            new DateTimeOffset(2025, 12, 31, 22, 0, 0, TimeSpan.FromHours(9)), // Year boundary
            new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero),
        };
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            PropertyCheck.ForAll(
                generate: rng =>
                {
                    int count = rng.NextInt(1, 8);
                    var items = new FractionalSliceSpec[count];
                    var baseStart = rng.Pick(anchorDays);
                    long cursorTicks = 0;
                    for (int i = 0; i < count; i++)
                    {
                        // Sub-millisecond fractional durations (ticks not divisible by 10_000) to catch integer truncation (PR #75).
                        long wholeMs = rng.EdgeOrRange(1, 120_000, [1, 10, 500, 4999, 5000, 14_000], 0.4);
                        long subMsTicks = rng.EdgeOrRange(0, 9999, [0, 1, 3333, 5000, 6667, 9999], 0.5);
                        long durationTicks = wholeMs * TimeSpan.TicksPerMillisecond + subMsTicks;
                        var start = baseStart.AddTicks(cursorTicks);
                        cursorTicks += durationTicks + rng.EdgeOrRange(0, 10_000_000, [0, 1, 10_000], 0.4);

                        items[i] = new FractionalSliceSpec(
                            Process: rng.Pick<string>(["fixture-editor", "fixture-browser", "fixture-terminal"]),
                            AppName: rng.Pick<string>(["Fixture Editor", "Fixture Browser", "Fixture Terminal"]),
                            Start: start,
                            DurationTicks: durationTicks,
                            SaveCulture: rng.Pick(Cultures),
                            ReadCulture: rng.Pick(Cultures));
                    }
                    return items;
                },
                shrink: items => PropertyShrink.Array(items, minLength: 1),
                property: items =>
                {
                    string dbPath = CreateTrialDbPath();
                    try
                    {
                        var slices = new List<UsageSlice>(items.Length);
                        using (var db = OpenDatabaseAt(dbPath))
                        {
                            foreach (var item in items)
                            {
                                SetCulture(item.SaveCulture);
                                var duration = TimeSpan.FromTicks(item.DurationTicks);
                                Assert.IsTrue(UsageSlice.TryCreate(item.Process, item.AppName, "Doc",
                                    item.Start, item.Start + duration, duration, out var slice));
                                Assert.IsNotNull(slice);
                                slices.Add(slice);

                                Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice));
                                // Replay under a different culture must always be ignored as duplicate.
                                SetCulture(item.ReadCulture);
                                Assert.AreEqual(PersistenceResult.DuplicateIgnored, db.SaveSliceWithResult(slice));
                            }

                            db.PerformDatabaseMaintenance();
                        }

                        // Verify raw SQLite date keys are always invariant Gregorian yyyy-MM-dd.
                        using (var rawConn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly"))
                        {
                            rawConn.Open();
                            using var cmd = rawConn.CreateCommand();
                            cmd.CommandText = "SELECT date FROM app_usage ORDER BY id;";
                            using var reader = cmd.ExecuteReader();
                            int idx = 0;
                            while (reader.Read())
                            {
                                Assert.AreEqual(slices[idx].StartTime.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                                    reader.GetString(0), "SQLite date column must always be invariant Gregorian yyyy-MM-dd.");
                                idx++;
                            }
                            Assert.AreEqual(slices.Count, idx, "Replayed slices must never create extra rows.");
                        }

                        // Reopen under arbitrary culture and verify lossless duration + exact Gregorian date range retrieval.
                        SetCulture(items[0].ReadCulture);
                        using var reopened = OpenDatabaseAt(dbPath);
                        var minDate = slices.Min(s => s.Date);
                        var maxDate = slices.Max(s => s.Date);
                        var loaded = reopened.GetRawRecordsForDateRange(minDate, maxDate);
                        Assert.HasCount(slices.Count, loaded);

                        long expectedTicks = slices.Sum(s => s.Duration.Ticks);
                        long actualTicks = loaded.Sum(r => r.Duration.Ticks);
                        Assert.IsLessThanOrEqualTo(slices.Count, Math.Abs(expectedTicks - actualTicks),
                            $"Fractional millisecond precision lost across save/reopen (expected {expectedTicks} ticks, actual {actualTicks} ticks).");
                    }
                    finally
                    {
                        CleanupTrialDb(dbPath);
                    }
                },
                trials: 75);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    private enum MigrationKind
    {
        ValidV0WithDuplicates,
        ValidV1,
        InvalidNullUnparseableDate,
        InvalidFutureVersion,
        InvalidExtraTable,
        InvalidMissingRequiredColumn
    }

    private sealed record MigrationScenario(MigrationKind Kind, int DistinctRows, int DuplicateCount, int FutureVersion);

    [TestMethod]
    public void Migrations_V0AndV1_UpgradeAtomicallyAndRejectInvalidSchemasWithoutPartialWrites()
    {
        PropertyCheck.ForAll(
            generate: rng => new MigrationScenario(
                Kind: rng.Pick<MigrationKind>(Enum.GetValues<MigrationKind>()),
                DistinctRows: rng.NextInt(1, 6),
                DuplicateCount: rng.NextInt(0, 3),
                FutureVersion: rng.EdgeOrRange(3, 99, [3, 4, 99], 0.5)),
            property: scenario =>
            {
                string dbPath = CreateTrialDbPath();
                try
                {
                    int expectedInitialVersion = scenario.Kind switch
                    {
                        MigrationKind.ValidV1 => 1,
                        MigrationKind.InvalidFutureVersion => scenario.FutureVersion,
                        _ => 0,
                    };

                    using (var setup = new SqliteConnection($"Data Source={dbPath}"))
                    {
                        setup.Open();
                        using var cmd = setup.CreateCommand();
                        switch (scenario.Kind)
                        {
                            case MigrationKind.ValidV0WithDuplicates:
                                cmd.CommandText = """
                                    CREATE TABLE app_usage (
                                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                                        process_name TEXT NOT NULL,
                                        app_name TEXT,
                                        start_time TEXT NOT NULL,
                                        end_time TEXT,
                                        duration INTEGER
                                    );
                                    """;
                                cmd.ExecuteNonQuery();
                                for (int i = 0; i < scenario.DistinctRows; i++)
                                {
                                    var s = $"2026-05-20T09:{i:D2}:00";
                                    var e = $"2026-05-20T09:{i:D2}:30";
                                    InsertV0(setup, "fixture-editor", s, e, 30_000);
                                    for (int d = 0; d < scenario.DuplicateCount; d++)
                                        InsertV0(setup, "fixture-editor", s, e, 30_000);
                                }
                                break;

                            case MigrationKind.ValidV1:
                                cmd.CommandText = """
                                    CREATE TABLE app_usage (
                                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                                        date TEXT NOT NULL,
                                        process_name TEXT NOT NULL,
                                        app_name TEXT,
                                        start_time TEXT NOT NULL,
                                        end_time TEXT,
                                        duration INTEGER
                                    );
                                    PRAGMA user_version = 1;
                                    """;
                                cmd.ExecuteNonQuery();
                                for (int i = 0; i < scenario.DistinctRows; i++)
                                {
                                    cmd.CommandText = $"INSERT INTO app_usage(date, process_name, app_name, start_time, end_time, duration) VALUES ('2026-05-20', 'fixture-editor', 'Editor', '2026-05-20T10:{i:D2}:00', '2026-05-20T10:{i:D2}:20', 20000);";
                                    cmd.ExecuteNonQuery();
                                }
                                break;

                            case MigrationKind.InvalidNullUnparseableDate:
                                cmd.CommandText = """
                                    CREATE TABLE app_usage (
                                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                                        date TEXT,
                                        process_name TEXT NOT NULL,
                                        app_name TEXT,
                                        start_time TEXT NOT NULL,
                                        end_time TEXT,
                                        duration INTEGER
                                    );
                                    INSERT INTO app_usage(date, process_name, app_name, start_time, end_time, duration)
                                    VALUES (NULL, 'fixture-editor', 'Editor', 'not-a-timestamp', '2026-05-20T10:00:20', 20000);
                                    """;
                                cmd.ExecuteNonQuery();
                                break;

                            case MigrationKind.InvalidFutureVersion:
                                cmd.CommandText = $"""
                                    CREATE TABLE app_usage (
                                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                                        date TEXT NOT NULL,
                                        process_name TEXT NOT NULL,
                                        app_name TEXT,
                                        start_time TEXT NOT NULL,
                                        end_time TEXT,
                                        duration INTEGER,
                                        is_focused INTEGER DEFAULT 0,
                                        last_updated TEXT
                                    );
                                    PRAGMA user_version = {scenario.FutureVersion};
                                    """;
                                cmd.ExecuteNonQuery();
                                break;

                            case MigrationKind.InvalidExtraTable:
                                cmd.CommandText = """
                                    CREATE TABLE app_usage (
                                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                                        date TEXT NOT NULL,
                                        process_name TEXT NOT NULL,
                                        app_name TEXT,
                                        start_time TEXT NOT NULL,
                                        end_time TEXT,
                                        duration INTEGER,
                                        is_focused INTEGER DEFAULT 0,
                                        last_updated TEXT
                                    );
                                    CREATE TABLE foreign_table (x INTEGER);
                                    """;
                                cmd.ExecuteNonQuery();
                                break;

                            case MigrationKind.InvalidMissingRequiredColumn:
                                cmd.CommandText = """
                                    CREATE TABLE app_usage (
                                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                                        process_name TEXT NOT NULL,
                                        start_time TEXT NOT NULL
                                    );
                                    """;
                                cmd.ExecuteNonQuery();
                                break;
                        }
                    }

                    SqliteConnection.ClearAllPools();
                    using var db = new DatabaseService(dbPath);
                    bool shouldSucceed = scenario.Kind is MigrationKind.ValidV0WithDuplicates or MigrationKind.ValidV1;
                    Assert.AreEqual(shouldSucceed, db.IsDatabaseInitialized(),
                        $"Unexpected initialization result for migration kind {scenario.Kind}.");

                    SqliteConnection.ClearAllPools();
                    using var verify = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
                    verify.Open();
                    using var check = verify.CreateCommand();
                    check.CommandText = "PRAGMA user_version;";
                    int actualVersion = (int)(long)check.ExecuteScalar()!;

                    if (shouldSucceed)
                    {
                        Assert.AreEqual(2, actualVersion, "Valid migration must publish schema version 2.");
                        var loaded = db.GetRawRecordsForDateRange(new DateTime(2026, 5, 20), new DateTime(2026, 5, 20));
                        Assert.HasCount(scenario.DistinctRows, loaded,
                            "Migration must deduplicate identical finalized rows while preserving every distinct visit.");
                    }
                    else
                    {
                        Assert.AreEqual(expectedInitialVersion, actualVersion,
                            "Failed migration must roll back atomically without publishing a new user_version.");
                    }
                }
                finally
                {
                    CleanupTrialDb(dbPath);
                }
            },
            trials: 50);

        static void InsertV0(SqliteConnection conn, string proc, string start, string end, long ms)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO app_usage(process_name, app_name, start_time, end_time, duration) VALUES ($p, $p, $s, $e, $d);";
            cmd.Parameters.AddWithValue("$p", proc);
            cmd.Parameters.AddWithValue("$s", start);
            cmd.Parameters.AddWithValue("$e", end);
            cmd.Parameters.AddWithValue("$d", ms);
            cmd.ExecuteNonQuery();
        }
    }

    private enum CorruptionMode { CorruptHeader, CorruptBTreePage, TruncateFile, NonSqliteGarbage }

    private sealed record CorruptionSpec(CorruptionMode Mode, int OffsetSeed, int CorruptLength);

    [TestMethod]
    public void DamagedDatabase_PreservesExactBytesOnDiskAndRefusesReadsWritesAndWipe()
    {
        PropertyCheck.ForAll(
            generate: rng => new CorruptionSpec(
                Mode: rng.Pick<CorruptionMode>(Enum.GetValues<CorruptionMode>()),
                OffsetSeed: rng.NextInt(0, 1000),
                CorruptLength: rng.EdgeOrRange(4, 256, [4, 16, 64, 128, 256], 0.5)),
            property: spec =>
            {
                string dbPath = CreateTrialDbPath();
                try
                {
                    // Build a valid populated ledger first, then force a checkpoint so bytes live in the main db file.
                    using (var seedDb = OpenDatabaseAt(dbPath))
                    {
                        for (int i = 0; i < 10; i++)
                            Assert.AreEqual(PersistenceResult.Saved, seedDb.SaveSliceWithResult(CreateSlice("fixture-editor", Start.AddMinutes(i), 30)));
                    }
                    SqliteConnection.ClearAllPools();
                    using (var ckpt = new SqliteConnection($"Data Source={dbPath}"))
                    {
                        ckpt.Open();
                        using var cmd = ckpt.CreateCommand();
                        cmd.CommandText = "PRAGMA journal_mode = DELETE;";
                        cmd.ExecuteNonQuery();
                    }
                    SqliteConnection.ClearAllPools();

                    byte[] bytes = File.ReadAllBytes(dbPath);
                    switch (spec.Mode)
                    {
                        case CorruptionMode.CorruptHeader:
                            for (int i = 0; i < Math.Min(16, bytes.Length); i++)
                                bytes[i] ^= 0xFF;
                            break;
                        case CorruptionMode.CorruptBTreePage:
                            // Corrupt a page past the 100-byte header so SQLite opens the file but integrity_check catches page damage.
                            int pageOffset = bytes.Length > 4096 ? 4096 : Math.Min(bytes.Length - 16, 128);
                            int len = Math.Min(spec.CorruptLength, bytes.Length - pageOffset);
                            for (int i = 0; i < len; i++)
                                bytes[pageOffset + i] = (byte)((i * 37 + spec.OffsetSeed) ^ 0xA5);
                            break;
                        case CorruptionMode.TruncateFile:
                            bytes = bytes[..Math.Max(32, Math.Min(bytes.Length - 1, 100 + (spec.OffsetSeed % 512)))];
                            break;
                        case CorruptionMode.NonSqliteGarbage:
                            bytes = new byte[Math.Max(32, spec.CorruptLength)];
                            for (int i = 0; i < bytes.Length; i++)
                                bytes[i] = (byte)((i * 17 + spec.OffsetSeed) & 0xFF);
                            break;
                    }
                    File.WriteAllBytes(dbPath, bytes);
                    byte[] snapshotBefore = (byte[])bytes.Clone();

                    using (var damaged = new DatabaseService(dbPath))
                    {
                        Assert.IsFalse(damaged.IsDatabaseInitialized(), "Damaged ledger must not report initialized.");
                        Assert.IsTrue(damaged.HasDamagedHistory, $"Damaged ledger ({spec.Mode}) must set HasDamagedHistory.");
                        Assert.AreEqual(PersistenceResult.FatalFailure,
                            damaged.SaveSliceWithResult(CreateSlice("fixture-new", Start.AddHours(1), 15)),
                            "Damaged ledger must refuse writes with FatalFailure.");
                        Assert.IsFalse(damaged.WipeDatabase(), "Damaged ledger must refuse WipeDatabase.");
                        Assert.ThrowsExactly<InvalidOperationException>(() =>
                            damaged.GetRawRecordsForDateRange(Start.Date, Start.Date));
                    }

                    SqliteConnection.ClearAllPools();
                    byte[] snapshotAfter = File.ReadAllBytes(dbPath);
                    CollectionAssert.AreEqual(snapshotBefore, snapshotAfter,
                        "Opening, writing to, or wiping a damaged database must preserve its exact bytes on disk.");
                }
                finally
                {
                    CleanupTrialDb(dbPath);
                }
            },
            trials: 35);
    }

    private sealed record WriterBatchSpec(int UniqueCount, int DuplicateReplays, bool HoldBusyLock, bool ResetAfterDrain);

    [TestMethod]
    public async Task UsageSliceWriter_BusyLocksDuplicatesAndReset_PreserveOrderAndNeverDropOrDuplicate()
    {
        await PropertyCheck.ForAllAsync(
            generate: rng => new WriterBatchSpec(
                UniqueCount: rng.NextInt(2, 8),
                DuplicateReplays: rng.NextInt(1, 4),
                HoldBusyLock: rng.NextBool(0.75),
                ResetAfterDrain: rng.NextBool(0.5)),
            property: async spec =>
            {
                string dbPath = CreateTrialDbPath();
                try
                {
                    using var db = OpenDatabaseAt(dbPath);
                    var retryObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var healthHistory = new List<PersistenceHealthStatus>();
                    var gate = new object();

                    var writer = new UsageSliceWriter(db, (health, _, _) =>
                    {
                        lock (gate) healthHistory.Add(health);
                        if (health == PersistenceHealthStatus.RetryableIssue)
                            retryObserved.TrySetResult(true);
                    });

                    var uniqueSlices = Enumerable.Range(0, spec.UniqueCount)
                        .Select(i => CreateSlice($"fixture-app-{i % 3}", Start.AddMinutes(i * 2), 10 + i))
                        .ToList();

                    SqliteConnection? locker = null;
                    try
                    {
                        if (spec.HoldBusyLock)
                        {
                            locker = new SqliteConnection(new SqliteConnectionStringBuilder
                            {
                                DataSource = dbPath,
                                Mode = SqliteOpenMode.ReadWrite,
                                Pooling = false
                            }.ToString());
                            locker.Open();
                            using var begin = locker.CreateCommand();
                            begin.CommandText = "BEGIN IMMEDIATE;";
                            begin.ExecuteNonQuery();
                        }

                        foreach (var slice in uniqueSlices)
                            writer.Enqueue(slice);
                        for (int r = 0; r < spec.DuplicateReplays; r++)
                            writer.Enqueue(uniqueSlices[r % uniqueSlices.Count]);

                        if (spec.HoldBusyLock)
                        {
                            Assert.IsTrue(await retryObserved.Task.WaitAsync(TimeSpan.FromSeconds(5)),
                                "Busy SQLite lock must report RetryableIssue.");
                            using var end = locker!.CreateCommand();
                            end.CommandText = "ROLLBACK;";
                            end.ExecuteNonQuery();
                            locker.Dispose();
                            locker = null;
                        }

                        Assert.IsTrue(await writer.WaitForDrainAsync(), "Writer must drain all queued slices once SQLite is free.");
                        var saved = db.GetRawRecordsForDateRange(Start.Date, Start.Date);
                        Assert.HasCount(spec.UniqueCount, saved,
                            "All unique slices must persist in order with duplicate replays ignored.");
                        CollectionAssert.AreEqual(
                            uniqueSlices.Select(s => (s.ProcessName, s.StartTime.DateTime, s.Duration)).ToArray(),
                            saved.Select(r => (r.ProcessName, r.StartTime, r.Duration)).ToArray());

                        lock (gate)
                            Assert.AreEqual(PersistenceHealthStatus.Healthy, healthHistory[^1]);

                        if (spec.ResetAfterDrain)
                        {
                            Assert.IsTrue(writer.Reset());
                            Assert.IsEmpty(db.GetRawRecordsForDateRange(Start.Date, Start.Date));
                        }
                    }
                    finally
                    {
                        locker?.Dispose();
                        writer.Stop();
                    }
                }
                finally
                {
                    CleanupTrialDb(dbPath);
                }
            },
            trials: 6);
    }

    [TestMethod]
    public async Task UsageSliceWriter_TemporaryReadOnlyAndFatalRefusal_RecoversAccessAndKeepsIncompleteSticky()
    {
        await PropertyCheck.ForAllAsync(
            generate: rng => (BatchSize: rng.NextInt(1, 5), ExtraAfterRecovery: rng.NextInt(1, 3)),
            property: async spec =>
            {
                string dbPath = CreateTrialDbPath();
                try
                {
                    using var db = OpenDatabaseAt(dbPath);
                    var seed = CreateSlice("fixture-seed", Start, 5);
                    Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(seed));
                    SqliteConnection.ClearAllPools();

                    var retryHit = new TaskCompletionSource<PersistenceHealthStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var writer = new UsageSliceWriter(db, (health, _, _) =>
                    {
                        if (health == PersistenceHealthStatus.RetryableIssue)
                            retryHit.TrySetResult(health);
                    });

                    var queued = Enumerable.Range(0, spec.BatchSize)
                        .Select(i => CreateSlice($"fixture-ro-{i}", Start.AddMinutes(i + 1), 10 + i))
                        .ToList();
                    var later = Enumerable.Range(0, spec.ExtraAfterRecovery)
                        .Select(i => CreateSlice($"fixture-after-{i}", Start.AddMinutes(20 + i), 12 + i))
                        .ToList();

                    File.SetAttributes(dbPath, FileAttributes.ReadOnly);
                    try
                    {
                        foreach (var s in queued) writer.Enqueue(s);
                        Assert.AreEqual(PersistenceHealthStatus.RetryableIssue,
                            await retryHit.Task.WaitAsync(TimeSpan.FromSeconds(5)));

                        RestoreWritable(dbPath);
                        Assert.IsTrue(await writer.WaitForDrainAsync());
                        foreach (var s in later) writer.Enqueue(s);
                        Assert.IsTrue(await writer.WaitForDrainAsync());

                        var allSaved = db.GetRawRecordsForDateRange(Start.Date, Start.Date);
                        Assert.HasCount(1 + spec.BatchSize + spec.ExtraAfterRecovery, allSaved);
                    }
                    finally
                    {
                        RestoreWritable(dbPath);
                        writer.Stop();
                    }

                    // Fatal refusal on an uninitialized/damaged ledger must mark HistoryIncomplete and WasTerminallyRefused.
                    string badPath = CreateTrialDbPath();
                    try
                    {
                        File.WriteAllBytes(badPath, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
                        using var badDb = new DatabaseService(badPath);
                        Assert.IsFalse(badDb.IsDatabaseInitialized());

                        var refusedTcs = new TaskCompletionSource<(PersistenceHealthStatus Health, UsageSlice? Refused)>(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        var badWriter = new UsageSliceWriter(badDb, (health, _, refused) =>
                        {
                            if (refused != null) refusedTcs.TrySetResult((health, refused));
                        });
                        try
                        {
                            var victim = CreateSlice("fixture-victim", Start.AddHours(2), 15);
                            badWriter.Enqueue(victim);
                            var (health, refused) = await refusedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                            Assert.AreEqual(PersistenceHealthStatus.HistoryIncomplete, health);
                            Assert.AreSame(victim, refused);
                            Assert.IsTrue(badWriter.WasTerminallyRefused(victim));
                        }
                        finally
                        {
                            badWriter.Stop();
                        }
                    }
                    finally
                    {
                        CleanupTrialDb(badPath);
                    }
                }
                finally
                {
                    CleanupTrialDb(dbPath);
                }
            },
            trials: 4);

        static void RestoreWritable(string dbPath)
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                if (File.Exists(dbPath + suffix)) File.SetAttributes(dbPath + suffix, FileAttributes.Normal);
        }
    }

    private sealed record ResetLifecycleSpec(
        int InitialSlices,
        int SlicesDuringReset,
        bool FailReset,
        bool StopBeforeUnlock,
        bool SecondConcurrentReset);

    [TestMethod]
    public async Task UsageSliceWriter_ConcurrentResetWaitAndStop_NeverWritesAfterStopOrDeadlocks()
    {
        await PropertyCheck.ForAllAsync(
            generate: rng => new ResetLifecycleSpec(
                InitialSlices: rng.NextInt(1, 4),
                SlicesDuringReset: rng.NextInt(1, 4),
                FailReset: rng.NextBool(0.5),
                StopBeforeUnlock: rng.NextBool(0.5),
                SecondConcurrentReset: rng.NextBool(0.35)),
            property: async spec =>
            {
                string dbPath = CreateTrialDbPath();
                try
                {
                    var db = OpenDatabaseAt(dbPath);
                    int postStopHealthEvents = 0;
                    int stoppedFlag = 0;
                    var writer = new UsageSliceWriter(db, (_, _, _) =>
                    {
                        if (Volatile.Read(ref stoppedFlag) != 0)
                            Interlocked.Increment(ref postStopHealthEvents);
                    });

                    for (int i = 0; i < spec.InitialSlices; i++)
                        Assert.AreEqual(PersistenceResult.Saved,
                            db.SaveSliceWithResult(CreateSlice($"fixture-init-{i}", Start.AddMinutes(i), 10 + i)));

                    if (spec.FailReset)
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
                            CREATE TRIGGER abort_prop_delete BEFORE DELETE ON app_usage
                            BEGIN SELECT RAISE(ABORT, 'fixture prop reset failure'); END;
                            """;
                        cmd.ExecuteNonQuery();
                    }

                    SqliteConnection? locker = null;
                    SqliteTransaction? lockTx = null;
                    try
                    {
                        locker = new SqliteConnection(new SqliteConnectionStringBuilder
                        {
                            DataSource = dbPath,
                            Mode = SqliteOpenMode.ReadWrite,
                            Pooling = false
                        }.ToString());
                        locker.Open();
                        lockTx = locker.BeginTransaction(deferred: false);

                        using var reset1Started = new ManualResetEventSlim();
                        var reset1 = Task.Run(() => { reset1Started.Set(); return writer.Reset(); });
                        reset1Started.Wait();
                        await Task.Delay(100);
                        Task<bool>? reset2 = null;
                        if (spec.SecondConcurrentReset)
                        {
                            using var reset2Started = new ManualResetEventSlim();
                            reset2 = Task.Run(() => { reset2Started.Set(); return writer.Reset(); });
                            reset2Started.Wait();
                        }

                        for (int i = 0; i < spec.SlicesDuringReset; i++)
                            writer.Enqueue(CreateSlice($"fixture-during-{i}", Start.AddMinutes(20 + i), 12 + i));

                        var waitTask = writer.WaitForDrainAsync();
                        await Task.Delay(80);
                        Assert.IsFalse(waitTask.IsCompleted, "WaitForDrainAsync must not return immediately during a paused Reset.");

                        if (spec.StopBeforeUnlock)
                        {
                            var (pendingAtStop, _) = writer.Stop();
                            Volatile.Write(ref stoppedFlag, 1);
                            Assert.AreEqual(spec.SlicesDuringReset, pendingAtStop);
                            Assert.IsFalse(await waitTask.WaitAsync(TimeSpan.FromSeconds(2)));
                            if (reset2 != null)
                                Assert.IsFalse(await reset2.WaitAsync(TimeSpan.FromSeconds(2)),
                                    "Queued second Reset must wake immediately and return false after Stop().");
                            db.Dispose();

                            lockTx.Rollback();
                            lockTx.Dispose();
                            lockTx = null;
                            locker.Close();
                            locker.Dispose();
                            locker = null;
                            bool r1 = await reset1.WaitAsync(TimeSpan.FromSeconds(5));
                            if (spec.FailReset) Assert.IsFalse(r1);

                            await Task.Delay(150);
                            Assert.AreEqual(0, Volatile.Read(ref postStopHealthEvents),
                                "No health callback may fire after Stop().");
                            if (!r1)
                            {
                                Assert.HasCount(spec.SlicesDuringReset, writer.SnapshotPending(Start.Date, Start.Date),
                                    "Stopped writer must never restart draining after a failed Reset.");
                            }
                        }
                        else
                        {
                            lockTx.Rollback();
                            lockTx.Dispose();
                            lockTx = null;
                            locker.Close();
                            locker.Dispose();
                            locker = null;

                            Assert.AreEqual(!spec.FailReset, await reset1.WaitAsync(TimeSpan.FromSeconds(5)));
                            if (reset2 != null)
                                Assert.AreEqual(!spec.FailReset, await reset2.WaitAsync(TimeSpan.FromSeconds(5)));

                            Assert.IsTrue(await waitTask.WaitAsync(TimeSpan.FromSeconds(5)),
                                "WaitForDrainAsync must wait across Reset and drain remaining slices.");
                            Assert.IsEmpty(writer.SnapshotPending(Start.Date, Start.Date));

                            var rows = db.GetRawRecordsForDateRange(Start.Date, Start.Date);
                            int expectedRows = spec.FailReset ? spec.InitialSlices + spec.SlicesDuringReset : 0;
                            Assert.HasCount(expectedRows, rows);
                        }
                    }
                    finally
                    {
                        lockTx?.Dispose();
                        locker?.Dispose();
                        writer.Stop();
                        db.Dispose();
                    }
                }
                finally
                {
                    CleanupTrialDb(dbPath);
                }
            },
            trials: 12);
    }

    private string CreateTrialDbPath() => Path.Combine(Path.GetDirectoryName(DatabasePath)!, $"prop-{Guid.NewGuid():N}.db");

    private static DatabaseService OpenDatabaseAt(string path)
    {
        var db = new DatabaseService(path);
        Assert.IsTrue(db.IsDatabaseInitialized(), $"Expected valid ledger at {path}.");
        return db;
    }

    private static void CleanupTrialDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var f = dbPath + suffix;
            if (File.Exists(f)) File.Delete(f);
        }
    }

    private static void SetCulture(string locale)
    {
        var culture = new CultureInfo(locale, useUserOverride: false);
        if (locale == "ja-JP") culture.DateTimeFormat.Calendar = new JapaneseCalendar();
        CultureInfo.CurrentCulture = culture;
    }
}
