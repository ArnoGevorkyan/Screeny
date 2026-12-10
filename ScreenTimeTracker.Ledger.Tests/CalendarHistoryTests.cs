using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Ledger.Tests;

[TestClass]
public sealed class CalendarHistoryTests : LedgerFixture
{
    [TestMethod]
    [DataRow("th-TH")]
    [DataRow("fa-IR")]
    [DataRow("ar-SA")]
    public void Reports_CalendarChanges_ReadAndReplayTheSameLeapDayVisit(string locale)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            var culture = new CultureInfo(locale, useUserOverride: false);
            var start = new DateTimeOffset(2024, 2, 29, 23, 59, 30, TimeSpan.FromHours(-8));
            var day = start.Date;
            var duration = TimeSpan.FromSeconds(12);
            CultureInfo.CurrentCulture = culture;
            Assert.IsTrue(UsageSlice.TryCreate("fixture-editor", "Editor", "", start, start + duration, duration, out var saved));
            using (var db = OpenDatabase())
                Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(saved!));

            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            using var reopened = OpenDatabase();
            var raw = reopened.GetRawRecordsForDateRange(day, day).SingleOrDefault();
            Assert.IsTrue(UsageSlice.TryCreate("fixture-editor", "Editor", "", start, start + duration, duration, out var replay));
            var replayResult = reopened.SaveSliceWithResult(replay!);
            Assert.IsNotNull(raw, $"Gregorian lookup missed the visit; replay returned {replayResult}.");
            Assert.AreEqual(day, raw.Date);
            Assert.AreEqual(PersistenceResult.DuplicateIgnored, replayResult);
            foreach (var readerCulture in new[] { culture, CultureInfo.InvariantCulture })
            {
                CultureInfo.CurrentCulture = readerCulture;
                var snapshot = new UsageReportSnapshot([replay!], null, null);
                var hourly = new List<AppUsageRecord>();
                Assert.AreEqual(duration, reopened.GetDetailRecordsWithLive(day, snapshot, hourly, requireHistory: true)!.Single().Duration);
                var range = reopened.GetDashboardRecordsWithLive(day.AddDays(-1), day, snapshot)!.Single();
                Assert.AreEqual(duration, range.Duration);
                Assert.AreEqual(day, range.Date);
                Assert.AreEqual(raw.Id, range.Id, "The committed row must win over its queued copy.");
                var hourlyVisit = hourly.Single();
                Assert.AreEqual(raw.Id, hourlyVisit.Id);
                Assert.AreEqual((start, start + duration), hourlyVisit.CapturedInterval);
                Assert.IsEmpty(reopened.GetRawRecordsForDateRange(day.AddDays(1), day.AddDays(1)));
            }

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT date FROM app_usage ORDER BY id;";
            using var rows = command.ExecuteReader();
            Assert.IsTrue(rows.Read());
            Assert.AreEqual("2024-02-29", rows.GetString(0));
            Assert.IsFalse(rows.Read(), "Replaying a visit in another calendar must not insert another row.");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [TestMethod]
    public void Reopen_AmbiguousLegacyKey_PreservesBothStoredRows()
    {
        const string key = "2567-03-01";
        using (var initialized = OpenDatabase()) { }
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO app_usage(date, process_name, start_time, end_time, duration) VALUES
            ('2567-03-01', 'fixture-old-thai', '2024-03-01T08:00:00', '2024-03-01T08:00:12', 12000),
            ('2567-03-01', 'fixture-literal', '2567-03-01T08:00:00', '2567-03-01T08:00:12', 12000);
            """;
        Assert.AreEqual(2, command.ExecuteNonQuery());
        using var reopened = OpenDatabase();
        command.CommandText = "SELECT date, start_time, duration FROM app_usage ORDER BY id;";
        using var rows = command.ExecuteReader();
        foreach (var start in new[] { "2024-03-01T08:00:00", "2567-03-01T08:00:00" })
        {
            Assert.IsTrue(rows.Read());
            Assert.AreEqual((key, start, 12000L), (rows.GetString(0), rows.GetString(1), rows.GetInt64(2)));
        }
        Assert.IsFalse(rows.Read());
    }
}
