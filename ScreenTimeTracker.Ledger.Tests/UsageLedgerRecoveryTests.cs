using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using SQLitePCL;

namespace ScreenTimeTracker.Ledger.Tests;

[TestClass]
[DoNotParallelize]
public sealed class UsageLedgerRecoveryTests
{
    private static readonly DateTime Start = new(2026, 5, 20, 9, 0, 0);
    private DirectoryInfo _directory = null!;
    private string DatabasePath => Path.Combine(_directory.FullName, "fixture.db");

    [ClassInitialize]
    public static void Initialize(TestContext _) => Batteries_V2.Init();

    [TestInitialize]
    public void CreateTempDirectory() => _directory = Directory.CreateTempSubdirectory("screeny-ledger-");

    [TestCleanup]
    public void DeleteTempDirectory()
    {
        SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }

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
        var writer = new UsageSliceWriter(db, (health, drained) =>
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
