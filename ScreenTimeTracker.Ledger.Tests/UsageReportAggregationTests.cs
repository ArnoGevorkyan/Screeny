using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Ledger.Tests;

[TestClass]
public sealed class UsageReportAggregationTests : LedgerFixture
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Reports_SavedVisitOverlapsLiveCopy_UsesSavedNameAndDuration(bool includeQueuedCopy)
    {
        using var db = OpenDatabase();
        var saved = CreateSlice("fixture-editor", Start, 23) with { ApplicationName = "Saved editor" };
        var queued = saved with { ApplicationName = "Queued editor" };
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(saved));

        var expected = new[] { ("fixture-editor", "Saved editor", 23d) };
        AssertReports(db, () => new(
            includeQueuedCopy ? [queued] : [],
            OpenVisit("fixture-editor", "Live editor", Start, 8, finalized: saved),
            null), expected, expected);
    }

    [TestMethod]
    public void Reports_DistinctQueuedAndOpenVisits_SumByProcessWithoutSavingOverlays()
    {
        using var db = OpenDatabase();
        var saved = CreateSlice("fixture-editor", Start, 11);
        var otherProcess = CreateSlice("fixture-viewer", Start.AddMinutes(1), 19);
        var queued = CreateSlice("fixture-editor", Start.AddMinutes(2), 17);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(saved));
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(otherProcess));

        AssertReports(db, () => new(
            [queued],
            OpenVisit("fixture-editor", "Fixture app", Start.AddMinutes(3), 29),
            null),
            [("fixture-editor", "Fixture app", 57d), ("fixture-viewer", "Fixture app", 19d)],
            [
                ("fixture-editor", "Fixture app", 11d),
                ("fixture-viewer", "Fixture app", 19d),
                ("fixture-editor", "Fixture app", 17d),
                ("fixture-editor", "Fixture app", 29d)
            ]);

        CollectionAssert.AreEquivalent(
            new[] { ("fixture-editor", "Fixture app", 11d), ("fixture-viewer", "Fixture app", 19d) },
            Rows(db.GetRawRecordsForDateRange(Start.Date, Start.Date)));
    }

    [TestMethod]
    public void Reports_UnfinishedLegacyRowAndOpenAwayVisit_OnlyCountCurrentAwayVisit()
    {
        using var db = OpenDatabase();
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused, last_updated)
                VALUES ($date, 'Idle / Away', 'Idle / Away', $start, NULL, 600000, 1, $updated)
                """;
            insert.Parameters.AddWithValue("$date", Start.ToString("yyyy-MM-dd"));
            insert.Parameters.AddWithValue("$start", Start.ToString("o"));
            insert.Parameters.AddWithValue("$updated", Start.AddMinutes(10).ToString("o"));
            Assert.AreEqual(1, insert.ExecuteNonQuery());
        }

        var expected = new[] { ("Idle / Away", "Idle / Away", 31d) };
        AssertReports(db, () => new(
            [],
            OpenVisit("Idle / Away", "Idle / Away", Start.AddHours(1), 31, focused: false),
            null), expected, expected);

        var stored = db.GetRawRecordsForDateRange(Start.Date, Start.Date).Single();
        Assert.IsNull(stored.EndTime);
    }

    private static void AssertReports(DatabaseService db, Func<UsageReportSnapshot> capture,
        (string, string, double)[] expectedApps, (string, string, double)[] expectedVisits)
    {
        var day = Start.Date;
        var hourly = new List<AppUsageRecord>();
        var apps = db.GetDetailRecordsWithLive(day, capture(), hourly, requireHistory: true);
        var range = db.GetDashboardRecordsWithLive(day.AddDays(-1), day, capture());

        Assert.IsNotNull(apps);
        Assert.IsNotNull(range);
        CollectionAssert.AreEquivalent(expectedApps, Rows(apps));
        CollectionAssert.AreEquivalent(expectedVisits, Rows(hourly));
        CollectionAssert.AreEquivalent(expectedVisits, Rows(range));
        Assert.IsTrue(hourly.Concat(range).All(visit => visit.EndTime > visit.StartTime));
    }

    private static (string, string, double)[] Rows(IEnumerable<AppUsageRecord> records) =>
        records.Select(record => (record.ProcessName, record.DisplayName, record.Duration.TotalSeconds)).ToArray();

    private static UsageReportSnapshot.LiveVisit OpenVisit(string process, string app, DateTime start, int seconds,
        bool focused = true, UsageSlice? finalized = null)
    {
        var snapshot = new AppUsageRecord
        {
            ProcessName = process,
            ApplicationName = app,
            WindowTitle = "Fixture live window",
            StartTime = start,
            Date = start.Date,
            _accumulatedDuration = TimeSpan.FromSeconds(seconds)
        }.CreateSnapshot();
        snapshot.IsFocused = focused;
        return new(snapshot, finalized == null
            ? new TaskCompletionSource<UsageSlice?>().Task
            : Task.FromResult<UsageSlice?>(finalized));
    }
}
