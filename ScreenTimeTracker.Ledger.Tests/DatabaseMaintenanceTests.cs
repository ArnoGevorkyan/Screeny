using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Ledger.Tests;

[TestClass]
[DoNotParallelize]
public sealed class DatabaseMaintenanceTests : LedgerFixture
{
    [TestMethod]
    public void PerformDatabaseMaintenance_AnalyzedLedger_DoesNotWrite()
    {
        using var database = OpenDatabase();
        var visit = CreateSlice("fixture-editor", Start, 4);
        Assert.AreEqual(PersistenceResult.Saved, database.SaveSliceWithResult(visit));

        using var observer = OpenObserver();
        using var command = observer.CreateCommand();
        command.CommandText = "ANALYZE;";
        command.ExecuteNonQuery();
        command.CommandText = "PRAGMA data_version;";
        var before = command.ExecuteScalar();

        database.PerformDatabaseMaintenance();

        Assert.AreEqual(before, command.ExecuteScalar(), "Maintenance committed a write to an unchanged, analyzed ledger.");
        Assert.AreEqual(PersistenceResult.Saved,
            database.SaveSliceWithResult(CreateSlice("fixture-editor", Start.AddMinutes(1), 7)));
        using var reopened = OpenDatabase();
        Assert.AreEqual(PersistenceResult.DuplicateIgnored, reopened.SaveSliceWithResult(visit));
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(7) },
            reopened.GetRawRecordsForDateRange(Start, Start).Select(row => row.Duration).ToArray());
    }

    [TestMethod]
    public void PerformDatabaseMaintenance_MissingPlannerStats_AnalyzesLedger()
    {
        using var database = OpenDatabase();
        Assert.AreEqual(PersistenceResult.Saved, database.SaveSliceWithResult(CreateSlice("fixture-editor", Start, 4)));

        using var observer = OpenObserver();
        using var command = observer.CreateCommand();
        command.CommandText = "ANALYZE; DELETE FROM sqlite_stat1;";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT count(*) FROM sqlite_stat1 WHERE tbl = 'app_usage';";
        Assert.AreEqual(0L, command.ExecuteScalar());
        SqliteConnection.ClearAllPools();

        database.PerformDatabaseMaintenance();

        Assert.AreEqual(3L, command.ExecuteScalar());
        Assert.AreEqual(TimeSpan.FromSeconds(4), database.GetRawRecordsForDateRange(Start, Start).Single().Duration);
    }

    private SqliteConnection OpenObserver()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }
}
