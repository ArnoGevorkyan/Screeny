using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using SQLitePCL;

namespace ScreenTimeTracker.Tests;

public abstract class LedgerFixture
{
    protected static readonly DateTime Start = new(2026, 5, 20, 9, 0, 0);
    private DirectoryInfo _directory = null!;
    protected string DatabasePath => Path.Combine(_directory.FullName, "fixture.db");

    [ClassInitialize(InheritanceBehavior.BeforeEachDerivedClass)]
    public static void Initialize(TestContext _) => Batteries_V2.Init();

    [TestInitialize]
    public void CreateTempDirectory() => _directory = Directory.CreateTempSubdirectory("screeny-test-");

    [TestCleanup]
    public void DeleteTempDirectory()
    {
        SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }

    protected DatabaseService OpenDatabase()
    {
        var database = new DatabaseService(DatabasePath);
        if (database.IsDatabaseInitialized())
            return database;

        database.Dispose();
        throw new InvalidOperationException("Could not open the temporary SQLite ledger.");
    }

    protected static UsageSlice CreateSlice(string processName, DateTime start, int seconds)
    {
        Assert.IsTrue(UsageSlice.TryCreate(
            processName, "Fixture app", "Fixture document", start, start.AddSeconds(seconds), TimeSpan.FromSeconds(seconds), out var slice));
        Assert.IsNotNull(slice);
        return slice;
    }
}
