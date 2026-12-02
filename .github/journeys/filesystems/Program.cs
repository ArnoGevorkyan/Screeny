using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using SQLitePCL;

try
{
    Batteries_V2.Init();
    string path = Path.Combine(args[0], "ledger.db");
    Directory.CreateDirectory(args[0]);
    var start = new DateTimeOffset(2026, 5, 20, 9, 0, 0, TimeSpan.Zero);
    UsageSlice Slice(string name, int minute)
    {
        var opened = start.AddMinutes(minute);
        var duration = TimeSpan.FromSeconds(30);
        if (!UsageSlice.TryCreate(name, "Synthetic app", "Synthetic window", opened, opened + duration, duration, out var slice))
            throw new InvalidOperationException("Synthetic slice creation failed");
        return slice!;
    }
    void Expect(string name, object expected, object? found)
    {
        Console.WriteLine($"CHECK {name} expected={expected} found={found}");
        if (!Equals(expected, found)) throw new InvalidOperationException($"{name}: expected={expected} found={found}");
    }
    void Until(Func<bool> done)
    {
        var end = DateTime.UtcNow.AddSeconds(15);
        while (!done())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException("expected=condition reached found=timeout");
            Thread.Sleep(50);
        }
    }
    using var db = new DatabaseService(path);
    Expect("initialized", true, db.IsDatabaseInitialized());
    Expect("ledger-id", "unavailable", typeof(DatabaseService).GetField("_ledgerFileId", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(db) is null ? "unavailable" : "available");
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
    {
        connection.Open();
        int rc = Native.sqlite3_file_control(connection.Handle!, "main", 29, out var handle);
        Expect("sqlite-file-control", 0, rc);
        bool available = Native.GetFileInformationByHandleEx(handle, 18, out _, 24);
        Expect("native-file-id", false, available);
        Console.WriteLine($"NATIVE fileIdError={Marshal.GetLastPInvokeError()}");
    }
    Expect("seed", PersistenceResult.Saved, db.SaveSliceWithResult(Slice("probe-seed", 0)));
    var health = new List<PersistenceHealthStatus>();
    var writer = new UsageSliceWriter(db, (status, _, _) => { lock (health) health.Add(status); });
    SqliteConnection.ClearAllPools();
    using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        Expect("access-failure", PersistenceResult.AccessFailure, db.SaveSliceWithResult(Slice("probe-fault-check", 3)));
        writer.Enqueue(Slice("probe-during-lock", 1));
        Until(() => { lock (health) return health.Count > 0; });
        lock (health) Expect("fault-health", PersistenceHealthStatus.RetryableIssue, health[0]);
    }
    Until(() => writer.WaitForDrainAsync().GetAwaiter().GetResult());
    Expect("initialized-after-fault", true, db.IsDatabaseInitialized());
    writer.Enqueue(Slice("probe-after-lock", 2));
    Until(() => writer.WaitForDrainAsync().GetAwaiter().GetResult());
    var stopped = writer.Stop();
    Expect("writer-stop", (0, false), stopped);
    lock (health) Expect("final-health", PersistenceHealthStatus.Healthy, health[^1]);
    SqliteConnection.ClearAllPools();
    using var read = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    read.Open();
    using var command = read.CreateCommand();
    command.CommandText = "SELECT date, process_name, app_name, start_time, end_time, duration, is_focused FROM app_usage ORDER BY id";
    using var reader = command.ExecuteReader();
    var found = new List<string>();
    while (reader.Read()) found.Add(string.Join("|", Enumerable.Range(0, 7).Select(i => reader.GetValue(i).ToString())));
    var expected = Enumerable.Range(0, 3).Select(i => $"2026-05-20|{new[] { "probe-seed", "probe-during-lock", "probe-after-lock" }[i]}|Synthetic app|{start.AddMinutes(i):o}|{start.AddMinutes(i).AddSeconds(30):o}|30000|0").ToArray();
    Expect("rows", string.Join(";", expected), string.Join(";", found));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"FAIL {ex.Message}");
    return 1;
}

[StructLayout(LayoutKind.Sequential)]
record struct FileIdInfo(ulong Volume, Guid FileId);

static class Native
{
    [DllImport("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
    public static extern int sqlite3_file_control(SafeHandle db, string name, int operation, out IntPtr file);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetFileInformationByHandleEx(IntPtr file, int informationClass, out FileIdInfo id, uint size);
}
