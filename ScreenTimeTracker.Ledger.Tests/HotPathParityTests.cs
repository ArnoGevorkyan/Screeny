using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Ledger.Tests;

[TestClass]
public sealed class HotPathParityTests : LedgerFixture
{
    [TestMethod]
    public void ReadRange_MixedPendingAcrossDaysAndNonAsciiNames_PreservesOrderAndDedup()
    {
        using var db = OpenDatabase();
        var day1 = Start.Date.AddDays(-2);
        var day2 = Start.Date.AddDays(-1);
        var day3 = Start.Date;

        var saved1 = CreateSlice("editor", day1.AddHours(10), 20) with { ApplicationName = "Éditeur 日本語 — " + new string('x', 260) };
        var saved3 = CreateSlice("editor", day3.AddHours(9), 15);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(saved1));
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(saved3));

        var pendingEarly = CreateSlice("browser", day1.AddHours(8), 10);
        var pendingMid = CreateSlice("mail", day2.AddHours(12), 25);
        var pendingLate = CreateSlice("chat", day3.AddHours(11), 30);
        var snapshot = new UsageReportSnapshot([saved1, pendingEarly, pendingMid, pendingLate, pendingLate], null, null);

        var rows = db.GetDashboardRecordsWithLive(day1, day3, snapshot, includeAllStoredRows: true)!;
        CollectionAssert.AreEqual(
            new[] { "browser", "editor", "mail", "editor", "chat" },
            rows.Select(r => r.ProcessName).ToArray());
        Assert.AreEqual(saved1.ApplicationName, rows[1].ApplicationName);
        Assert.AreEqual(-1, rows[0].Id);
        Assert.IsTrue(rows[1].Id > 0);
    }

    [TestMethod]
    public void ReadRange_FilteredDashboardRead_SkipsIgnoredAndOpenRowsWhileObservingEvidence()
    {
        using var db = OpenDatabase();
        var good = CreateSlice("fixture-editor", Start, 30);
        var ignored = CreateSlice("dwm", Start.AddMinutes(1), 40);
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(good));
        Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(ignored));

        using (var conn = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused)
                VALUES ($date, 'fixture-open', 'Open', $start, NULL, 5000, 1);
                """;
            cmd.Parameters.AddWithValue("$date", Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$start", Start.AddMinutes(2).ToString("o", CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        }

        var evidence = new UsageReportEvidence([good.StorageKey, ignored.StorageKey]);
        var filtered = db.GetDashboardRecordsWithLive(Start.Date, Start.Date, new([], null, evidence), includeAllStoredRows: false)!;

        Assert.HasCount(1, filtered);
        Assert.AreEqual("fixture-editor", filtered[0].ProcessName);
        Assert.IsTrue(evidence.Committed.Contains(good.StorageKey));
        Assert.IsTrue(evidence.Committed.Contains(ignored.StorageKey));
    }

    [TestMethod]
    public void Reopen_EmptyDateStringInV2Ledger_RejectsInitialization()
    {
        using (var db = OpenDatabase())
            Assert.AreEqual(PersistenceResult.Saved, db.SaveSliceWithResult(CreateSlice("fixture-editor", Start, 10)));
        SqliteConnection.ClearAllPools();

        using (var conn = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused)
                VALUES ('', 'fixture-empty-date', 'Empty', '2026-05-20T09:00:00Z', '2026-05-20T09:00:10Z', 10000, 0);
                """;
            cmd.ExecuteNonQuery();
        }

        using var reopened = new DatabaseService(DatabasePath);
        Assert.IsFalse(reopened.IsDatabaseInitialized());
    }

    [TestMethod]
    public void ReadRange_UtcAndVariableFractionalTimestamps_PreservesExactOrderingAndCapturedOffsets()
    {
        using var db = OpenDatabase();
        using (var conn = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            var day = Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            cmd.CommandText = """
                INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused, last_updated) VALUES
                ($d, 'p-z', 'Z suffix', $d || 'T09:00:00.0000000Z', $d || 'T09:00:10.0000000Z', 10000, 0, $d || 'T09:00:10Z'),
                ($d, 'p-plus', '+05:30', $d || 'T09:00:00.0000000+05:30', $d || 'T09:00:10.0000000+05:30', 10000, 0, $d || 'T09:00:10+05:30'),
                ($d, 'p-minus', '-05:00', $d || 'T09:00:00.0000000-05:00', $d || 'T09:00:10.0000000-05:00', 10000, 0, $d || 'T09:00:10-05:00'),
                ($d, 'p-short', '3 frac digits', $d || 'T09:00:00.500Z', $d || 'T09:00:10.500Z', 10000, 0, $d || 'T09:00:10.500Z');
                """;
            cmd.Parameters.AddWithValue("$d", day);
            cmd.ExecuteNonQuery();
        }

        var rows = db.GetRawRecordsForDateRange(Start.Date, Start.Date);
        // '+' (0x2B) < '-' (0x2D) < 'Z' (0x5A) for identical wall time 09:00:00.0000000, then 09:00:00.500
        CollectionAssert.AreEqual(new[] { "p-plus", "p-minus", "p-z", "p-short" }, rows.Select(r => r.ProcessName).ToArray());
        Assert.IsTrue(rows.All(r => r.CapturedInterval.HasValue && r.LastUpdated.HasValue));
        Assert.AreEqual(TimeSpan.FromMinutes(330), rows[0].CapturedInterval!.Value.Start.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-5), rows[1].CapturedInterval!.Value.Start.Offset);
        Assert.AreEqual(TimeSpan.Zero, rows[2].CapturedInterval!.Value.Start.Offset);
    }
}
