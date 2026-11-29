using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using SQLitePCL;

[assembly: DoNotParallelize]

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class UsageLedgerTests
{
    private static readonly DateTime Start = new(2026, 5, 20, 9, 0, 0);
    private DirectoryInfo _directory = null!;
    private string DatabasePath => Path.Combine(_directory.FullName, "fixture.db");

    [ClassInitialize]
    public static void Initialize(TestContext _) => Batteries_V2.Init();

    [TestInitialize]
    public void CreateTempDirectory() => _directory = Directory.CreateTempSubdirectory("screeny-core-");

    [TestCleanup]
    public void DeleteTempDirectory()
    {
        SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }

    [TestMethod]
    public async Task StopTracking_OpenVisit_PersistsOnlyAfterFinalization()
    {
        using var db = OpenDatabase();
        using var tracker = new WindowTrackingService();
        var writer = new UsageSliceWriter(db, (_, _) => { });
        tracker.UsageSliceFinalized += (_, slice) => writer.Enqueue(slice);

        try
        {
            tracker.ClockForTest = () => Start;
            tracker.SetOpenRecordsForTest(null, null);
            tracker.ProcessWindowChangeForTest((IntPtr)1, 0, "fixture-editor", "Fixture document");
            tracker.UpdateFocusedRecordForTest(Start.AddSeconds(4));

            var live = tracker.GetRecords().Single();
            Assert.IsTrue(live.IsFocused);
            Assert.IsNull(live.EndTime);
            Assert.IsTrue(await writer.WaitForDrainAsync());
            Assert.IsEmpty(db.GetRawRecordsForDateRange(Start, Start));

            tracker.ClockForTest = () => Start.AddSeconds(8);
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
    public void GetDetailRecordsWithLive_StoredFriendlyNames_DisplaysThemByProcess()
    {
        using var db = OpenDatabase();
        foreach (var (start, seconds) in new[] { (Start, 60), (Start.AddMinutes(5), 30) })
        {
            Assert.IsTrue(UsageSlice.TryCreate("msedge", "Microsoft Edge", "Fixture page", start, start.AddSeconds(seconds), out var slice));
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
        var apps = db.GetDetailRecordsWithLive(Start.Date, null, visits, requireHistory: true);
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
    public void FriendlyName_InboxTool_UsesFileDescription()
    {
        Assert.AreEqual("Notepad", ApplicationProcessingHelper.FriendlyName("Notepad", "Microsoft® Windows® Operating System"));
        Assert.AreEqual("Spotify", ApplicationProcessingHelper.FriendlyName(" ", "Spotify"));
        Assert.IsNull(ApplicationProcessingHelper.FriendlyName(null, ""));
    }

    [TestMethod]
    public void GetDetailRecordsWithLive_LegacyGenericWindowsName_ShowsProcessName()
    {
        using var db = OpenDatabase();
        Assert.IsTrue(UsageSlice.TryCreate("cmd", "Microsoft® Windows® Operating System", "Fixture shell", Start, Start.AddSeconds(30), out var slice));
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(slice!));

        var visits = new List<AppUsageRecord>();
        var apps = db.GetDetailRecordsWithLive(Start.Date, null, visits, requireHistory: true);
        var range = db.GetRawRecordsForDateRange(Start.Date, Start.Date);

        CollectionAssert.AreEqual(new[] { "cmd", "cmd", "cmd" },
            apps.Concat(visits).Concat(range).Select(record => record.DisplayName).ToArray());
        Assert.AreEqual("Microsoft® Windows® Operating System", range.Single().ApplicationName);
    }

    [TestMethod]
    public async Task Enqueue_BusyLedger_CommitsFailedHeadBeforeNextOffer()
    {
        using var db = OpenDatabase();
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new UsageSliceWriter(db, (health, _) =>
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

    private DatabaseService OpenDatabase()
    {
        var database = new DatabaseService(DatabasePath);
        if (database.IsDatabaseInitialized())
            return database;

        database.Dispose();
        throw new InvalidOperationException("Could not open the temporary SQLite ledger.");
    }

    private static UsageSlice CreateSlice(string processName, DateTime start, int seconds)
    {
        Assert.IsTrue(UsageSlice.TryCreate(
            processName, "Fixture app", "Fixture document", start, start.AddSeconds(seconds), out var slice));
        Assert.IsNotNull(slice);
        return slice;
    }
}
