using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using SQLitePCL;
using ScreenTimeTracker.Tests;

[assembly: DoNotParallelize]

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class UsageLedgerTests : LedgerFixture
{
    [TestMethod]
    public async Task StopTracking_OpenVisit_PersistsOnlyAfterFinalization()
    {
        using var db = OpenDatabase();
        var now = Start;
        using var tracker = new WindowTrackingService { ClockForTest = () => new(now, now - Start) };
        var writer = new UsageSliceWriter(db, (_, _, _) => { });
        tracker.UsageSliceFinalized += (_, slice) => writer.Enqueue(slice);

        try
        {
            tracker.StartTracking();
            tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Fixture document");
            now = Start.AddSeconds(4);
            tracker.UpdateFocusedRecordForTest();

            var live = tracker.GetRecords().Single();
            Assert.IsTrue(live.IsFocused);
            Assert.IsNull(live.EndTime);
            Assert.IsTrue(await writer.WaitForDrainAsync());
            Assert.IsEmpty(db.GetRawRecordsForDateRange(Start, Start));

            now = Start.AddSeconds(8);
            tracker.StopTracking();
            tracker.StopTracking();

            Assert.IsTrue(await writer.WaitForDrainAsync());
            var committed = db.GetRawRecordsForDateRange(Start, Start);
            Assert.HasCount(1, committed);
            Assert.AreEqual("fixture-editor", committed[0].ProcessName);
            Assert.AreEqual(Start, committed[0].StartTime);
            Assert.AreEqual(Start.AddSeconds(8), committed[0].EndTime);
            Assert.AreEqual(TimeSpan.FromSeconds(8), committed[0].Duration);
            Assert.IsFalse(committed[0].IsFocused);
        }
        finally
        {
            writer.Stop();
        }
    }

    [TestMethod]
    public void SaveSliceWithResult_ReofferedAfterReopen_KeepsOriginalRow()
    {
        var slice = CreateSlice("fixture-editor", Start, 8);
        using (var db = OpenDatabase())
        {
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice));
        }
        SqliteConnection.ClearAllPools();

        using var reopened = OpenDatabase();
        var reoffered = slice with { ApplicationName = "New fixture label", WindowTitle = "Other fixture document" };
        Assert.AreEqual(PersistenceResult.DuplicateIgnored, reopened.SaveSliceWithResult(reoffered));

        var committed = reopened.GetRawRecordsForDateRange(Start, Start);
        Assert.HasCount(1, committed);
        Assert.AreEqual("Fixture app", committed[0].ApplicationName);
        Assert.AreEqual(TimeSpan.FromSeconds(8), committed[0].Duration);
    }

    [TestMethod]
    public void DashboardUsage_ShortVisits_CountsOnlySelectedDay()
    {
        using var db = OpenDatabase();
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(CreateSlice("fixture-editor", Start.AddDays(-1), 9)));
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(CreateSlice("fixture-editor", Start, 4)));
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(CreateSlice("fixture-editor", Start.AddMinutes(1), 7)));
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(CreateSlice("fixture-editor", Start.AddDays(1), 12)));

        var visits = db.GetRawRecordsForDateRange(Start.Date, Start.Date);
        Assert.HasCount(2, visits);
        Assert.IsTrue(visits.All(visit => visit.Date == Start.Date));

        var report = DashboardUsage.Calculate(visits, Start.Date, Start.Date, Start.AddDays(2));
        Assert.AreEqual(TimeSpan.FromSeconds(11), report.Total);
        CollectionAssert.AreEqual(
            new[] { TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(7) },
            report.Visits.Select(visit => visit.Duration).ToArray());
    }

    [TestMethod]
    public void FriendlyName_ProductName_DescribesOnlyGenericWindowsTools()
    {
        const string generic = "Microsoft® Windows® Operating System";
        CollectionAssert.AreEqual(
            new[] { "Notepad", "Windows Command Processor", "Windows Terminal", "Microsoft Edge", "Google Chrome", "Spotify", null },
            new[]
            {
                ApplicationProcessingHelper.FriendlyName(generic, "Notepad"),
                ApplicationProcessingHelper.FriendlyName(generic, "Windows Command Processor"),
                ApplicationProcessingHelper.FriendlyName("Windows Terminal", "Windows Terminal Host"),
                ApplicationProcessingHelper.FriendlyName("Microsoft Edge", "Microsoft Edge"),
                ApplicationProcessingHelper.FriendlyName("Google Chrome", "Google Chrome"),
                ApplicationProcessingHelper.FriendlyName(" ", "Spotify"),
                ApplicationProcessingHelper.FriendlyName(null, "")
            });
    }

    [TestMethod]
    public void ToString_ListRow_NamesAppAndDuration()
    {
        var row = new AppUsageRecord
        {
            ProcessName = "msedge",
            ApplicationName = "Microsoft Edge",
            IsAggregate = true,
            _accumulatedDuration = new TimeSpan(1, 2, 3)
        };

        Assert.AreEqual("Microsoft Edge, 1h 2m 3s", row.ToString());
    }

    [TestMethod]
    public async Task Enqueue_BusyLedger_CommitsFailedHeadBeforeNextOffer()
    {
        using var db = OpenDatabase();
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new UsageSliceWriter(db, (health, _, _) =>
        {
            if (health == PersistenceHealthStatus.RetryableIssue)
                retry.TrySetResult();
        });

        try
        {
            using (var blocker = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString()))
            {
                blocker.Open();
                using var reservation = blocker.BeginTransaction(deferred: false);
                writer.Enqueue(CreateSlice("fixture-editor", Start.AddMinutes(1), 8));
                await retry.Task.WaitAsync(TimeSpan.FromSeconds(10));
                writer.Enqueue(CreateSlice("fixture-browser", Start, 5));
                reservation.Commit();
            }

            Assert.IsTrue(await writer.WaitForDrainAsync());
            var committed = db.GetRawRecordsForDateRange(Start, Start).OrderBy(row => row.Id);
            CollectionAssert.AreEqual(
                new[] { "fixture-editor", "fixture-browser" },
                committed.Select(row => row.ProcessName).ToArray());
        }
        finally
        {
            writer.Stop();
        }
    }

    [TestMethod]
    public void DatabaseService_PathIsDirectory_LogsInitializationFailure()
    {
        Directory.CreateDirectory(DatabasePath);
        int before = Logged("Database initialization failed: SqliteException");

        using var db = new DatabaseService(DatabasePath);

        Assert.IsFalse(db.IsDatabaseInitialized());
        Assert.AreEqual(before + 1, Logged("Database initialization failed: SqliteException"));
    }

    [TestMethod]
    public void DatabaseService_DamagedPage_PreservesLedgerAndLogsFailure()
    {
        using (var db = OpenDatabase())
        {
            for (int i = 0; i < 2000; i++)
                Assert.AreEqual(PersistenceResult.Saved,
                    db.SaveSliceWithResult(CreateSlice($"App{i % 7}", Start.AddSeconds(i * 20), 10)));
            Assert.HasCount(2000, db.GetRawRecordsForDateRange(Start, Start));
        }
        SqliteConnection.ClearAllPools();
        using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=DELETE;";
            Assert.AreEqual("delete", command.ExecuteScalar());
        }
        byte[] damaged = File.ReadAllBytes(DatabasePath);
        for (int i = 0; i < 64; i++)
            damaged[damaged.Length - 2048 + i] ^= 0x5A;
        File.WriteAllBytes(DatabasePath, damaged);

        const string message = "Usage history database is damaged. The file was kept in place; usage cannot be saved.";
        int before = Logged(message);
        using (var reopened = new DatabaseService(DatabasePath))
        {
            Assert.IsFalse(reopened.IsDatabaseInitialized(), "A damaged ledger must not be replaced by an empty one.");
            Assert.AreEqual(PersistenceResult.FatalFailure,
                reopened.SaveSliceWithResult(CreateSlice("fixture-editor", Start, 8)));
            Assert.IsFalse(reopened.WipeDatabase());
        }
        Assert.AreEqual(before + 1, Logged(message));
        CollectionAssert.AreEqual(damaged, File.ReadAllBytes(DatabasePath));
        Assert.IsEmpty(Directory.GetFiles(Path.GetDirectoryName(DatabasePath)!, "*.corrupt.*"));

        using var readable = new SqliteConnection($"Data Source={DatabasePath};Mode=ReadOnly;Pooling=False");
        readable.Open();
        using var count = readable.CreateCommand();
        count.CommandText = "SELECT count(*) FROM app_usage NOT INDEXED WHERE id < 1500;";
        Assert.AreEqual(1499L, count.ExecuteScalar());
    }

    [TestMethod]
    public void SaveSliceWithResult_CorruptLedger_LogsFatalCause()
    {
        using var db = OpenDatabase();
        CorruptLedger();
        int before = Logged("Saving a usage slice failed: SqliteException");

        Assert.AreEqual(PersistenceResult.FatalFailure, db.SaveSliceWithResult(CreateSlice("fixture-editor", Start, 8)));
        Assert.AreEqual(before + 1, Logged("Saving a usage slice failed: SqliteException"));
    }

    [TestMethod]
    public void WipeDatabase_CorruptLedger_RefusesAndLogsCause()
    {
        using var db = OpenDatabase();
        CorruptLedger();
        int before = Logged("Deleting usage data failed: SqliteException");

        Assert.IsFalse(db.WipeDatabase());
        Assert.AreEqual(before + 1, Logged("Deleting usage data failed: SqliteException"));
    }

    [TestMethod]
    public void GetRawRecordsForDateRange_CorruptLedger_ThrowsStorageError()
    {
        using var db = OpenDatabase();
        CorruptLedger();

        Assert.ThrowsExactly<SqliteException>(() => db.GetRawRecordsForDateRange(Start, Start));
    }

    [TestMethod]
    public void ProcessApplicationRecord_ExitedProcess_KeepsProcessName()
    {
        var record = new AppUsageRecord { ProcessName = "fixture-editor", ProcessId = int.MaxValue };

        ApplicationProcessingHelper.ProcessApplicationRecord(record);

        Assert.AreEqual("fixture-editor", record.ApplicationName);
    }

    [TestMethod]
    public void IsForegroundMediaPlaying_MediaCheckUnavailable_LogsOnce()
    {
        using var tracker = new WindowTrackingService();
        int before = Logged("Media playback check failed: PlatformNotSupportedException");

        for (int tick = 0; tick < 3; tick++)
            Assert.IsFalse(tracker.IsForegroundMediaPlayingForTest());

        Assert.AreEqual(before + 1, Logged("Media playback check failed: PlatformNotSupportedException"));
    }

    private void CorruptLedger()
    {
        SqliteConnection.ClearAllPools();
        File.WriteAllBytes(DatabasePath, Enumerable.Repeat((byte)0x5A, 4096).ToArray());
    }

    private static int Logged(string entry) => App.Log.Count(logged => logged == entry);
}
