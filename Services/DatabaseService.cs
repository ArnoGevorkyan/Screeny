using Microsoft.Data.Sqlite;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using SQLitePCL;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenTimeTracker.Services
{
    public class DatabaseService : IDisposable
    {
        private const int LatestSchemaVersion = 2;
        private const int BusyTimeoutMilliseconds = 5000;
        private const string JournalMode = "WAL";
        private const string FinalizedSliceIndex = "idx_app_usage_finalized_slice_unique";
        private static readonly (string Name, string Sql)[] LedgerObjects =
        [
            ("idx_app_usage_date", "CREATE INDEX idx_app_usage_date ON app_usage(date)"),
            ("idx_app_usage_process_name", "CREATE INDEX idx_app_usage_process_name ON app_usage(process_name)"),
            (FinalizedSliceIndex, """
                CREATE UNIQUE INDEX idx_app_usage_finalized_slice_unique
                ON app_usage(date, process_name, start_time, end_time)
                WHERE end_time IS NOT NULL
                """),
            ("vw_daily_app_usage", """
                CREATE VIEW vw_daily_app_usage AS
                SELECT date, process_name, SUM(duration) AS total_duration_ms
                FROM app_usage
                GROUP BY date, process_name
                """)
        ];
        private readonly string _dbPath;
        internal static string DefaultDatabasePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ScreenTimeTracker", "screentime.db");
        private const int ReadCacheSizeKiB = 1024;
        private const int ShrinkMemoryRowThreshold = 2048;
        private const int MaxCachedDays = 1096;
        private const string SqlRangeAll =
            "SELECT id, process_name, app_name, start_time, end_time, duration, is_focused, date FROM app_usage WHERE date >= ?1 AND date <= ?2 ORDER BY date ASC;";
        private const string SqlRangeReportable =
            "SELECT id, process_name, app_name, start_time, end_time, duration, is_focused, date FROM app_usage WHERE date >= ?1 AND date <= ?2 AND end_time IS NOT NULL ORDER BY date ASC;";
        private const string SqlRangeAllWithUpdated =
            "SELECT id, process_name, app_name, start_time, end_time, duration, is_focused, date, last_updated FROM app_usage WHERE date >= ?1 AND date <= ?2 ORDER BY date ASC;";

        private readonly SqliteConnection _connection;
        private LedgerFileId? _ledgerFileId;
        private volatile bool _initializedSuccessfully = false;
        private bool _disposed = false;
        internal bool HasDamagedHistory { get; }

        private readonly object _readLock = new();
        private SqliteConnection? _readConnection;
        private sqlite3_stmt? _stmtDataVersion;
        private sqlite3_stmt? _stmtShrinkMemory;
        private sqlite3_stmt? _stmtRangeAll;
        private sqlite3_stmt? _stmtRangeReportable;
        private sqlite3_stmt? _stmtRangeAllWithUpdated;
        private Utf8StringInterner _sharedInterner = new();
        private readonly Dictionary<string, string?> _reportableProcessCache = new(64, StringComparer.Ordinal);
        private long _lastDataVersion = -1;
        private TimeZoneInfo? _cachedTimeZone;
        private readonly Dictionary<long, (FinalizedDaySummary Summary, LinkedListNode<long> Node)> _dayCache = new();
        private readonly LinkedList<long> _dayCacheLru = new();
        private volatile bool _hasCachedDays;

        public DatabaseService() : this(DefaultDatabasePath) { }

        internal DatabaseService(string dbPath)
        {
            _dbPath = dbPath;

            try
            {
                var dataDirectory = Path.GetDirectoryName(_dbPath);
                if (!string.IsNullOrEmpty(dataDirectory) && !Directory.Exists(dataDirectory))
                    Directory.CreateDirectory(dataDirectory);

                var databaseExists = DatabaseFileExists(_dbPath);
                if (databaseExists && IsDatabaseCorrupt())
                {
                    HasDamagedHistory = true;
                    _connection = new SqliteConnection();
                    App.WriteToLog("Usage history database is damaged. The file was kept in place; usage cannot be saved.");
                    return;
                }

                var createDatabase = !databaseExists;
                if (createDatabase && HasDatabaseSidecars())
                    throw new IOException("Cannot create a database while its journal files are present.");

                var mode = createDatabase ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite;
                _connection = new SqliteConnection(CreateConnectionString(_dbPath, mode, pooling: !createDatabase));
                InitializeDatabase();
                if (createDatabase)
                    _connection.ConnectionString = CreateConnectionString(_dbPath, SqliteOpenMode.ReadWrite);

                _initializedSuccessfully = true;
            }
            catch (Exception ex)
            {
                _connection = new SqliteConnection();
                _initializedSuccessfully = false;
                App.LogException("Database initialization failed", ex);
            }
        }

        private static string CreateConnectionString(
            string dataSource,
            SqliteOpenMode mode,
            bool pooling = true,
            SqliteCacheMode cache = SqliteCacheMode.Shared) =>
            new SqliteConnectionStringBuilder
            {
                DataSource = dataSource,
                Mode = mode,
                Cache = cache,
                Pooling = pooling
            }.ToString();

        private SqliteConnection CreateConnection() => new(_connection.ConnectionString);

        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct LedgerFileId(ulong Volume, Guid FileId);

        [DllImport("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_file_control(SafeHandle db, string name, int operation, out IntPtr file);

        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandleEx(IntPtr file, int informationClass, out LedgerFileId id, uint size);

        private static LedgerFileId? ReadFileId(SqliteConnection connection)
        {
            const int SqliteFcntlWin32GetHandle = 29;
            const int FileIdInfo = 18;
            return OperatingSystem.IsWindows()
                && sqlite3_file_control(connection.Handle!, "main", SqliteFcntlWin32GetHandle, out var file) == raw.SQLITE_OK
                && GetFileInformationByHandleEx(file, FileIdInfo, out var id, (uint)Marshal.SizeOf<LedgerFileId>())
                ? id : null;
        }

        private void OpenConnection(SqliteConnection connection, int busyTimeoutMilliseconds = BusyTimeoutMilliseconds)
        {
            connection.Open();
            var handle = connection.Handle!;
            if (_ledgerFileId.HasValue && ReadFileId(connection) != _ledgerFileId)
            {
                SqliteConnection.ClearPool(connection);
                throw new IOException("The opened database is not the initialized ledger.");
            }

            int rc = raw.sqlite3_busy_timeout(handle, busyTimeoutMilliseconds);
            if (rc != raw.SQLITE_OK)
                ThrowSqliteError(handle, rc);
        }

        private static void ThrowSqliteError(sqlite3 db, int rc)
        {
            int extended = raw.sqlite3_extended_errcode(db);
            string message = raw.sqlite3_errmsg(db).utf8_to_string() ?? $"SQLite Error {rc}.";
            throw new SqliteException($"SQLite Error {rc}: '{message}'.", rc, extended);
        }

        private static bool DatabaseFileExists(string path)
        {
            try
            {
                File.GetAttributes(path);
                return true;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
        }

        private bool HasDatabaseSidecars() =>
            DatabaseFileExists(_dbPath + "-wal") ||
            DatabaseFileExists(_dbPath + "-shm") ||
            DatabaseFileExists(_dbPath + "-journal");

        private bool IsDatabaseCorrupt()
        {
            try
            {
                return IntegrityCheckReportsCorruption(SqliteOpenMode.ReadOnly);
            }
            catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == raw.SQLITE_READONLY_ROLLBACK)
            {
                return IntegrityCheckReportsCorruption(SqliteOpenMode.ReadWrite);
            }
        }

        private bool IntegrityCheckReportsCorruption(SqliteOpenMode mode)
        {
            using var checkConnection = new SqliteConnection(CreateConnectionString(_dbPath, mode, pooling: false));
            try
            {
                OpenConnection(checkConnection);
                using var command = checkConnection.CreateCommand();
                ReadSupportedSchemaVersion(command);
                command.CommandText = "PRAGMA integrity_check(1);";
                var result = command.ExecuteScalar() as string
                    ?? throw new InvalidDataException("Database integrity check returned no result.");
                return !result.Equals("ok", StringComparison.OrdinalIgnoreCase);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is raw.SQLITE_CORRUPT or raw.SQLITE_NOTADB)
            {
                return true;
            }
        }

        public bool IsDatabaseInitialized() => _initializedSuccessfully;

        private void InitializeDatabase()
        {
            try
            {
                OpenConnection(_connection);
                _ledgerFileId = ReadFileId(_connection);
                InitializeLedger();
                ConfigureDatabasePragmas();
            }
            finally
            {
                _connection.Close();
            }
        }

        private void InitializeLedger()
        {
            using var transaction = _connection.BeginTransaction(deferred: true);
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            int version = ReadSupportedSchemaVersion(command);

            command.CommandText = "SELECT name, sql FROM main.sqlite_schema WHERE name NOT GLOB 'sqlite_*';";
            var objects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                    objects.Add(reader.GetString(0), NormalizeSchemaSql(reader.GetString(1)));
            }

            bool existingLedger = objects.Remove("app_usage", out var table);
            if (!existingLedger && (version != 0 || objects.Count != 0))
                throw new InvalidDataException("The database does not have a recognized Screeny ledger.");

            foreach (var (name, sql) in LedgerObjects)
            {
                if (objects.TryGetValue(name, out var definition) && definition != NormalizeSchemaSql(sql))
                    throw new InvalidDataException($"Unexpected definition for ledger object {name}.");
            }

            if (objects.Keys.Any(name => !LedgerObjects.Any(obj => name.Equals(obj.Name, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("The database contains unrecognized schema objects.");

            bool backfilledDates = false;
            bool originalV0 = false;
            if (!existingLedger)
            {
                Execute("""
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
                    """);
            }
            else
            {
                var (hasDate, hasNotNullDate, hasV2Columns) = ReadLedgerLayout(table!);
                if ((version == 1 && !hasDate) || (version == LatestSchemaVersion && !hasV2Columns))
                    throw new InvalidDataException($"Unrecognized ledger layout for schema version {version}.");

                originalV0 = version == 0 && !hasDate && !hasV2Columns;
                if (!hasDate)
                    Execute("ALTER TABLE app_usage ADD COLUMN date TEXT;");

                if (!hasNotNullDate)
                {
                    command.CommandText = "SELECT 1 FROM app_usage WHERE date IS NULL LIMIT 1;";
                    if (command.ExecuteScalar() != null)
                    {
                        command.CommandText = """
                            SELECT 1 FROM app_usage
                            WHERE date IS NULL
                              AND (datetime(start_time) IS NULL
                                   OR substr(start_time, 1, 4) = '0000'
                                   OR date(substr(start_time, 1, 10), '+0 days') IS NOT substr(start_time, 1, 10))
                            LIMIT 1;
                            """;
                        if (command.ExecuteScalar() != null)
                            throw new InvalidDataException("A legacy ledger row has no usable start date.");

                        Execute("UPDATE app_usage SET date = substr(start_time, 1, 10) WHERE date IS NULL;");
                        backfilledDates = true;
                    }

                    command.CommandText = "SELECT 1 FROM app_usage WHERE date IS NULL LIMIT 1;";
                    if (command.ExecuteScalar() != null)
                        throw new InvalidDataException("The ledger contains a missing date.");
                }

                // Uses SEARCH on idx_app_usage_date (O(log N)) instead of a full covering-index scan.
                command.CommandText = "SELECT 1 FROM app_usage WHERE date = '' LIMIT 1;";
                if (command.ExecuteScalar() != null)
                    throw new InvalidDataException("The ledger contains a missing date.");

                if (!hasV2Columns)
                {
                    Execute("ALTER TABLE app_usage ADD COLUMN is_focused INTEGER DEFAULT 0;");
                    Execute("ALTER TABLE app_usage ADD COLUMN last_updated TEXT;");
                }
            }

            foreach (var (name, sql) in LedgerObjects)
            {
                if (objects.ContainsKey(name))
                    continue;

                if (name == FinalizedSliceIndex && existingLedger && (!backfilledDates || originalV0))
                {
                    Execute("""
                        DELETE FROM app_usage
                        WHERE end_time IS NOT NULL
                          AND id NOT IN (
                              SELECT MIN(id)
                              FROM app_usage
                              WHERE end_time IS NOT NULL
                              GROUP BY date, process_name, start_time, end_time
                          );
                        """);
                }

                Execute(sql);
            }

            if (version != LatestSchemaVersion)
                Execute($"PRAGMA user_version = {LatestSchemaVersion};");

            transaction.Commit();

            void Execute(string sql)
            {
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
        }

        private static (bool HasDate, bool HasNotNullDate, bool HasV2Columns) ReadLedgerLayout(string table)
        {
            const string prefix = "CREATE TABLE APP_USAGE ( ";
            const string suffix = " )";
            if (!table.StartsWith(prefix, StringComparison.Ordinal) || !table.EndsWith(suffix, StringComparison.Ordinal))
                throw new InvalidDataException("Unrecognized app_usage table definition.");

            var columns = table[prefix.Length..^suffix.Length].Split(" , ").ToHashSet();
            string[] required = ["PROCESS_NAME TEXT NOT NULL", "APP_NAME TEXT", "START_TIME TEXT NOT NULL", "END_TIME TEXT", "DURATION INTEGER"];
            bool hasId = columns.Remove("ID INTEGER PRIMARY KEY") || columns.Remove("ID INTEGER PRIMARY KEY AUTOINCREMENT");
            bool hasNotNullDate = columns.Remove("DATE TEXT NOT NULL");
            bool hasDate = hasNotNullDate || columns.Remove("DATE TEXT");
            bool hasFocus = columns.Remove("IS_FOCUSED INTEGER DEFAULT 0") || columns.Remove("IS_FOCUSED INTEGER");
            bool hasLastUpdated = columns.Remove("LAST_UPDATED TEXT");
            if (!hasId || !required.All(columns.Remove) || hasFocus != hasLastUpdated || columns.Count != 0)
                throw new InvalidDataException("Unrecognized fields in the app_usage table.");

            return (hasDate, hasNotNullDate, hasFocus);
        }

        private static string NormalizeSchemaSql(string sql) =>
            string.Join(" ", Regex.Matches(sql, @"[A-Za-z_][A-Za-z0-9_]*|[0-9]+|[^ \t\r\n\f]")).ToUpperInvariant();

        private static int ReadSupportedSchemaVersion(SqliteCommand command)
        {
            command.CommandText = "PRAGMA user_version;";
            int version = (int)(long)(command.ExecuteScalar() ?? throw new InvalidDataException("Missing schema version."));
            if (version < 0 || version > LatestSchemaVersion)
                throw new InvalidDataException($"Unsupported database schema version {version}.");

            return version;
        }

        private void ConfigureDatabasePragmas()
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode;";
            if (string.Equals(command.ExecuteScalar() as string, JournalMode, StringComparison.OrdinalIgnoreCase))
                return;

            command.CommandText = $"PRAGMA journal_mode = {JournalMode};";
            if (!string.Equals(command.ExecuteScalar() as string, JournalMode, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Could not enable WAL for the Screeny database.");
        }

        public PersistenceResult SaveSliceWithResult(UsageSlice slice)
        {
            if (!_initializedSuccessfully)
            {
                return PersistenceResult.FatalFailure;
            }

            using var connection = CreateConnection();
            try
            {
                connection.DefaultTimeout = 1;
                OpenConnection(connection, busyTimeoutMilliseconds: 0);

                const string insertSql = @"INSERT INTO app_usage (date, process_name, app_name, start_time, end_time, duration, is_focused, last_updated)
                                   VALUES (@Date, @ProcessName, @ApplicationName, @StartTime, @EndTime, @Duration, @IsFocused, @LastUpdated)
                                   ON CONFLICT(date, process_name, start_time, end_time) WHERE end_time IS NOT NULL DO NOTHING;";

                using var command = new SqliteCommand(insertSql, connection);
                var key = slice.StorageKey;
                command.Parameters.AddWithValue("@Date", key.Date);
                command.Parameters.AddWithValue("@ProcessName", key.Process);
                command.Parameters.AddWithValue("@ApplicationName", slice.ApplicationName);
                command.Parameters.AddWithValue("@StartTime", key.Start);
                command.Parameters.AddWithValue("@EndTime", key.End);
                command.Parameters.AddWithValue("@Duration", slice.Duration.TotalMilliseconds);
                command.Parameters.AddWithValue("@IsFocused", 0);
                command.Parameters.AddWithValue("@LastUpdated", DateTime.UtcNow.ToString("o"));

                if (_hasCachedDays)
                {
                    using var tx = connection.BeginTransaction(deferred: false);
                    command.Transaction = tx;

                    lock (_readLock)
                    {
                        if (_readConnection != null)
                        {
                            long preVersion = ReadDataVersionLocked(_readConnection.Handle!);
                            if (preVersion != _lastDataVersion)
                            {
                                ClearDayCacheLocked();
                                _lastDataVersion = preVersion;
                            }
                        }
                    }

                    int affected = command.ExecuteNonQuery();
                    tx.Commit();
                    if (affected > 0)
                    {
                        lock (_readLock)
                        {
                            if (_dayCache.Remove(slice.Date.Ticks, out var removed))
                                _dayCacheLru.Remove(removed.Node);
                            _hasCachedDays = _dayCache.Count > 0;
                            if (_readConnection != null)
                                _lastDataVersion = ReadDataVersionLocked(_readConnection.Handle!);
                        }
                        return PersistenceResult.Saved;
                    }
                    return PersistenceResult.DuplicateIgnored;
                }

                return command.ExecuteNonQuery() == 0 ? PersistenceResult.DuplicateIgnored : PersistenceResult.Saved;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is raw.SQLITE_READONLY or raw.SQLITE_CANTOPEN)
            {
                if (ex.SqliteErrorCode == raw.SQLITE_READONLY)
                    SqliteConnection.ClearPool(connection);
                lock (_readLock) CloseReadConnectionLocked();
                return PersistenceResult.AccessFailure;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is raw.SQLITE_BUSY or raw.SQLITE_LOCKED)
            {
                return PersistenceResult.RetryableFailure;
            }
            catch (Exception ex)
            {
                App.LogException("Saving a usage slice failed", ex);
                return PersistenceResult.FatalFailure;
            }
        }

        private static AppUsageRecord MergeGroupedRecord(
            Dictionary<string, AppUsageRecord> groups,
            string normalizedProcess,
            string applicationName,
            DateTime date,
            DateTime startTime,
            DateTime? endTime,
            TimeSpan duration,
            List<StoredUsageSliceKey>? pendingKeys)
        {
            if (!groups.TryGetValue(normalizedProcess, out var app))
            {
                app = new AppUsageRecord
                {
                    ProcessName = normalizedProcess,
                    IsAggregate = true,
                    ApplicationName = applicationName,
                    Date = date,
                    StartTime = startTime,
                    EndTime = endTime
                };
                groups.Add(normalizedProcess, app);
            }
            else
            {
                if (startTime < app.StartTime) app.StartTime = startTime;
                if (endTime is { } et && (!app.EndTime.HasValue || et > app.EndTime.Value)) app.EndTime = et;
            }

            app._accumulatedDuration += duration;
            if (pendingKeys is { Count: > 0 })
                (app.PendingReportKeys ??= []).AddRange(pendingKeys);
            return app;
        }

        public void PerformDatabaseMaintenance()
        {
            if (!_initializedSuccessfully) return;

            using var connection = CreateConnection();
            OpenConnection(connection);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA optimize;";
            command.ExecuteNonQuery();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_readLock)
                CloseReadConnectionLocked();
            _connection?.Dispose();
        }

        private sqlite3 EnsureReadConnectionLocked()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_readConnection == null)
            {
                var conn = new SqliteConnection(CreateConnectionString(
                    _dbPath, SqliteOpenMode.ReadWrite, pooling: false, cache: SqliteCacheMode.Private));
                try
                {
                    OpenConnection(conn);
                    var db = conn.Handle!;
                    ExecutePragma(db, $"PRAGMA cache_size = -{ReadCacheSizeKiB};");
                    int rc = raw.sqlite3_prepare_v2(db, "PRAGMA data_version;", out var dvStmt);
                    if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);
                    rc = raw.sqlite3_prepare_v2(db, "PRAGMA shrink_memory;", out var shrinkStmt);
                    if (rc != raw.SQLITE_OK)
                    {
                        dvStmt.Dispose();
                        ThrowSqliteError(db, rc);
                    }

                    _readConnection = conn;
                    _stmtDataVersion = dvStmt;
                    _stmtShrinkMemory = shrinkStmt;
                    _lastDataVersion = -1;
                    _cachedTimeZone = TimeZoneInfo.Local;
                    ClearDayCacheLocked();
                }
                catch
                {
                    conn.Dispose();
                    throw;
                }
            }

            var handle = _readConnection.Handle!;
            long dataVersion = ReadDataVersionLocked(handle);
            if (dataVersion != _lastDataVersion)
            {
                ClearDayCacheLocked();
                _lastDataVersion = dataVersion;
            }

            var currentTz = TimeZoneInfo.Local;
            if (!ReferenceEquals(currentTz, _cachedTimeZone))
            {
                ClearDayCacheLocked();
                _cachedTimeZone = currentTz;
            }

            if (_sharedInterner.Count > 1024)
            {
                _sharedInterner = new Utf8StringInterner();
                ClearDayCacheLocked();
            }
            if (_reportableProcessCache.Count > 1024)
                _reportableProcessCache.Clear();

            return handle;
        }

        private static void ExecutePragma(sqlite3 db, string sql)
        {
            int rc = raw.sqlite3_prepare_v2(db, sql, out var stmt);
            if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);
            try
            {
                rc = raw.sqlite3_step(stmt);
                if (rc is not (raw.SQLITE_DONE or raw.SQLITE_ROW))
                    ThrowSqliteError(db, rc);
            }
            finally
            {
                stmt.Dispose();
            }
        }

        private long ReadDataVersionLocked(sqlite3 db)
        {
            var stmt = _stmtDataVersion!;
            try
            {
                int rc = raw.sqlite3_step(stmt);
                if (rc != raw.SQLITE_ROW) ThrowSqliteError(db, rc);
                return raw.sqlite3_column_int64(stmt, 0);
            }
            finally
            {
                raw.sqlite3_reset(stmt);
            }
        }

        private static sqlite3_stmt GetPreparedStatementLocked(sqlite3 db, ref sqlite3_stmt? slot, string sql)
        {
            if (slot == null)
            {
                int rc = raw.sqlite3_prepare_v2(db, sql, out slot);
                if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);
            }
            return slot;
        }

        private static void ResetStatement(sqlite3_stmt stmt)
        {
            raw.sqlite3_reset(stmt);
            raw.sqlite3_clear_bindings(stmt);
        }

        private void ShrinkMemoryIfLargeScanLocked(int rowsStepped)
        {
            if (rowsStepped <= ShrinkMemoryRowThreshold || _stmtShrinkMemory == null) return;
            raw.sqlite3_step(_stmtShrinkMemory);
            raw.sqlite3_reset(_stmtShrinkMemory);
        }

        private void CloseReadConnectionLocked()
        {
            _stmtDataVersion?.Dispose();
            _stmtDataVersion = null;
            _stmtShrinkMemory?.Dispose();
            _stmtShrinkMemory = null;
            _stmtRangeAll?.Dispose();
            _stmtRangeAll = null;
            _stmtRangeReportable?.Dispose();
            _stmtRangeReportable = null;
            _stmtRangeAllWithUpdated?.Dispose();
            _stmtRangeAllWithUpdated = null;
            _readConnection?.Dispose();
            _readConnection = null;
            ClearDayCacheLocked();
            _lastDataVersion = -1;
        }

        private void ClearDayCacheLocked()
        {
            _dayCache.Clear();
            _dayCacheLru.Clear();
            _hasCachedDays = false;
        }

        public List<AppUsageRecord> GetRawRecordsForDateRange(DateTime startDate, DateTime endDate)
            => ReadRawRecordsForDateRange(startDate, endDate, out _, includeLastUpdated: true)
                ?? throw new InvalidOperationException("History storage is unavailable.");

        private struct RowSortKey
        {
            public long WallTicks;
            public string? RawStartTime;
            public int OffsetSortKey;
            public string ProcessName;
            public int Id;
            public string? DateText;
        }

        private readonly struct DayRowSortComparer : IComparer<RowSortKey>
        {
            public int Compare(RowSortKey a, RowSortKey b) => CompareWithinDay(in a, in b);
        }

        private readonly struct FullRowSortComparer : IComparer<RowSortKey>
        {
            public int Compare(RowSortKey a, RowSortKey b)
            {
                int cmp = string.CompareOrdinal(a.DateText, b.DateText);
                return cmp != 0 ? cmp : CompareWithinDay(in a, in b);
            }
        }

        private static int CompareWithinDay(in RowSortKey a, in RowSortKey b)
        {
            if (a.WallTicks != long.MinValue && b.WallTicks != long.MinValue)
            {
                int cmp = a.WallTicks.CompareTo(b.WallTicks);
                if (cmp != 0) return cmp;

                if (a.RawStartTime == null && b.RawStartTime == null)
                {
                    cmp = a.OffsetSortKey.CompareTo(b.OffsetSortKey);
                    if (cmp != 0) return cmp;
                }
                else
                {
                    string sa = a.RawStartTime ?? ReconstructCanonicalStart(a.WallTicks, a.OffsetSortKey);
                    string sb = b.RawStartTime ?? ReconstructCanonicalStart(b.WallTicks, b.OffsetSortKey);
                    cmp = string.CompareOrdinal(sa, sb);
                    if (cmp != 0) return cmp;
                }
            }
            else
            {
                string sa = a.RawStartTime ?? ReconstructCanonicalStart(a.WallTicks, a.OffsetSortKey);
                string sb = b.RawStartTime ?? ReconstructCanonicalStart(b.WallTicks, b.OffsetSortKey);
                int cmp = CompareExoticStartTimes(sa, sb);
                if (cmp != 0) return cmp;
            }

            int procCmp = string.CompareOrdinal(a.ProcessName, b.ProcessName);
            if (procCmp != 0) return procCmp;

            long idA = a.Id == -1 ? long.MaxValue : a.Id;
            long idB = b.Id == -1 ? long.MaxValue : b.Id;
            return idA.CompareTo(idB);
        }

        private static string ReconstructCanonicalStart(long wallTicks, int offsetSortKey)
        {
            var wall = new DateTime(wallTicks, DateTimeKind.Unspecified);
            int prefix = offsetSortKey >> 16;
            if (prefix == 'Z')
                return wall.ToString("yyyy-MM-ddTHH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

            int oh = (offsetSortKey >> 8) & 0xFF;
            int om = offsetSortKey & 0xFF;
            char sign = (char)prefix;
            return string.Create(CultureInfo.InvariantCulture, $"{wall:yyyy-MM-ddTHH:mm:ss.fffffff}{sign}{oh:00}:{om:00}");
        }

        private static int CompareExoticStartTimes(string a, string b)
        {
            string headA = (a.Length >= 19 ? a[..19] : a).Replace('T', ' ');
            string headB = (b.Length >= 19 ? b[..19] : b).Replace('T', ' ');
            int cmp = string.CompareOrdinal(headA, headB);
            if (cmp != 0) return cmp;

            double fracA = ParseSqliteLeadingDouble(a.Length > 19 ? a.AsSpan(19) : ReadOnlySpan<char>.Empty);
            double fracB = ParseSqliteLeadingDouble(b.Length > 19 ? b.AsSpan(19) : ReadOnlySpan<char>.Empty);
            cmp = fracA.CompareTo(fracB);
            if (cmp != 0) return cmp;

            return string.CompareOrdinal(a, b);
        }

        private static double ParseSqliteLeadingDouble(ReadOnlySpan<char> tail)
        {
            // Mirrors SQLite CAST('0' || substr(start_time, 20) AS REAL).
            if (tail.IsEmpty || tail[0] != '.') return 0.0;
            int end = 1;
            while (end < tail.Length && (uint)(tail[end] - '0') <= 9) end++;
            if (end == 1) return 0.0;
            Span<char> buf = stackalloc char[Math.Min(end + 1, 32)];
            buf[0] = '0';
            int copyLen = Math.Min(end, buf.Length - 1);
            tail[..copyLen].CopyTo(buf[1..]);
            return double.TryParse(buf[..(copyLen + 1)], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var val)
                ? val : 0.0;
        }

        private List<AppUsageRecord>? ReadRawRecordsForDateRange(
            DateTime startDate,
            DateTime endDate,
            out bool liveRepresentedOnChart,
            UsageSlice[]? pending = null,
            UsageReportSnapshot.LiveVisit? live = null,
            UsageReportEvidence? evidence = null,
            bool filterReportable = false,
            bool includeLastUpdated = false,
            bool requirePositiveInterval = true)
        {
            liveRepresentedOnChart = false;
            if (!IsDatabaseInitialized()) return null;

            string startDateStr = StoredUsageSliceKey.FormatDay(startDate);
            string endDateStr = StoredUsageSliceKey.FormatDay(endDate);

            List<UsageSlice>? pendingInRange = null;
            Dictionary<StoredUsageSliceKey, int>? pendingMap = null;
            bool[]? pendingMatched = null;
            HashSet<string>? pendingDates = null;

            if (pending is { Length: > 0 })
            {
                foreach (var slice in pending)
                {
                    var key = slice.StorageKey;
                    if (string.CompareOrdinal(key.Date, startDateStr) < 0 ||
                        string.CompareOrdinal(key.Date, endDateStr) > 0)
                        continue;

                    pendingMap ??= new Dictionary<StoredUsageSliceKey, int>();
                    if (pendingMap.TryAdd(key, pendingInRange?.Count ?? 0))
                    {
                        (pendingInRange ??= []).Add(slice);
                        (pendingDates ??= new HashSet<string>(StringComparer.Ordinal)).Add(key.Date);
                    }
                }
                if (pendingInRange != null)
                    pendingMatched = new bool[pendingInRange.Count];
            }

            var finalizedKey = live?.FinalizedKey;
            bool checkFinalized = finalizedKey is { } fk &&
                string.CompareOrdinal(fk.Date, startDateStr) >= 0 &&
                string.CompareOrdinal(fk.Date, endDateStr) <= 0;
            string? finalizedDateStr = checkFinalized ? finalizedKey!.Value.Date : null;

            int daySpan = Math.Max(1, (endDate.Date - startDate.Date).Days + 1);
            int initialCapacity = Math.Clamp(daySpan * 64, 64, 16384);
            var records = new List<AppUsageRecord>(initialCapacity);
            var sortKeys = ArrayPool<RowSortKey>.Shared.Rent(initialCapacity);

            try
            {
                lock (_readLock)
                {
                    sqlite3 db;
                    sqlite3_stmt stmt;
                    try
                    {
                        db = EnsureReadConnectionLocked();
                        // Uses idx_app_usage_date directly in date order without a SQLite temp B-tree.
                        stmt = includeLastUpdated
                            ? GetPreparedStatementLocked(db, ref _stmtRangeAllWithUpdated, SqlRangeAllWithUpdated)
                            : filterReportable
                                ? GetPreparedStatementLocked(db, ref _stmtRangeReportable, SqlRangeReportable)
                                : GetPreparedStatementLocked(db, ref _stmtRangeAll, SqlRangeAll);
                    }
                    catch (Exception ex) when (ex is SqliteException or IOException)
                    {
                        CloseReadConnectionLocked();
                        throw;
                    }

                    int rowsStepped = 0;
                    bool readFailed = false;
                    try
                    {
                        int rc = raw.sqlite3_bind_text(stmt, 1, startDateStr);
                        if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);
                        rc = raw.sqlite3_bind_text(stmt, 2, endDateStr);
                        if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);

                        ref var interner = ref _sharedInterner;
                        var parseCache = new TimestampParseCache();

                        long lastDateKey = -1;
                        DateTime lastDateVal = default;
                        string lastDateString = string.Empty;
                        bool lastDateNeedsKey = false;
                        int dayStartIdx = 0;
                        bool dayOutOfOrder = false;

                        while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                        {
                            rowsStepped++;
                        var dateSpan = raw.sqlite3_column_blob(stmt, 7);
                        DateTime rowDate;
                        if (dateSpan.Length == 10 && TryMakeDateKey10(dateSpan, out long dk))
                        {
                            if (dk == lastDateKey)
                            {
                                rowDate = lastDateVal;
                            }
                            else
                            {
                                if (dayOutOfOrder && records.Count - dayStartIdx > 1)
                                    SortSlice(sortKeys, records, dayStartIdx, records.Count - dayStartIdx);
                                dayStartIdx = records.Count;
                                dayOutOfOrder = false;

                                rowDate = ParseDate10OrFallback(dateSpan, out var rowDateText);
                                lastDateKey = dk;
                                lastDateVal = rowDate;
                                parseCache.SeedDateKey(dk, rowDate.Ticks);
                                if (evidence != null || checkFinalized || pendingDates != null)
                                {
                                    lastDateString = rowDateText ?? Encoding.UTF8.GetString(dateSpan);
                                    lastDateNeedsKey = evidence != null ||
                                        (checkFinalized && string.Equals(lastDateString, finalizedDateStr, StringComparison.Ordinal)) ||
                                        (pendingDates != null && pendingDates.Contains(lastDateString));
                                }
                            }
                        }
                        else
                        {
                            var rowDateText = Encoding.UTF8.GetString(dateSpan);
                            if (string.Equals(rowDateText, lastDateString, StringComparison.Ordinal))
                            {
                                rowDate = lastDateVal;
                            }
                            else
                            {
                                if (dayOutOfOrder && records.Count - dayStartIdx > 1)
                                    SortSlice(sortKeys, records, dayStartIdx, records.Count - dayStartIdx);
                                dayStartIdx = records.Count;
                                dayOutOfOrder = false;

                                rowDate = DateTime.Parse(rowDateText, CultureInfo.InvariantCulture);
                                lastDateKey = -1;
                                lastDateVal = rowDate;
                                lastDateString = rowDateText;
                                lastDateNeedsKey = evidence != null ||
                                    (checkFinalized && string.Equals(lastDateString, finalizedDateStr, StringComparison.Ordinal)) ||
                                    (pendingDates != null && pendingDates.Contains(lastDateString));
                            }
                        }

                        var processName = interner.Intern(raw.sqlite3_column_blob(stmt, 1));

                        // Fast skip for non-reportable rows when filtering and no evidence/live tracking needs the row.
                        bool reportable = !filterReportable || GetNormalizedReportableLocked(processName) != null;
                        if (!reportable && !lastDateNeedsKey)
                            continue;

                        var startSpan = raw.sqlite3_column_blob(stmt, 3);
                        ParseTimestampUtf8(startSpan, ref parseCache, out var dbStartTime, out var capturedStart,
                            out long startWallTicks, out int startOffsetKey, out var rawStart, needRawText: true);

                        var endSpan = raw.sqlite3_column_blob(stmt, 4);
                        bool endIsNull = endSpan.IsEmpty && !filterReportable && raw.sqlite3_column_type(stmt, 4) == raw.SQLITE_NULL;

                        DateTime? dbEndTime = null;
                        DateTimeOffset? capturedEnd = null;
                        string? rawEnd = null;
                        if (!endIsNull)
                        {
                            ParseTimestampUtf8(endSpan, ref parseCache, out var parsedEnd, out capturedEnd, out _, out _, out rawEnd, needRawText: lastDateNeedsKey);
                            dbEndTime = parsedEnd;
                        }

                        (DateTimeOffset Start, DateTimeOffset End)? captured = !endIsNull && capturedStart.HasValue && capturedEnd.HasValue
                            ? (capturedStart.Value, capturedEnd.Value)
                            : null;

                        bool hasPositiveInterval = captured is { } interval
                            ? interval.End > interval.Start
                            : dbEndTime > dbStartTime;

                        bool isFocused = endIsNull && raw.sqlite3_column_int(stmt, 6) == 1;

                        if (!endIsNull && lastDateNeedsKey)
                        {
                            var rowKey = new StoredUsageSliceKey(
                                lastDateString,
                                processName,
                                rawStart ?? Encoding.UTF8.GetString(startSpan),
                                rawEnd ?? Encoding.UTF8.GetString(endSpan));
                            if (pendingMap != null && pendingMap.TryGetValue(rowKey, out int pIdx))
                                pendingMatched![pIdx] = true;
                            if (checkFinalized && rowKey == finalizedKey!.Value && !isFocused &&
                                (hasPositiveInterval || !requirePositiveInterval))
                            {
                                live!.MarkRepresented();
                                if (reportable && hasPositiveInterval)
                                    liveRepresentedOnChart = true;
                            }
                            evidence?.Observe(rowKey, pending: false);
                        }

                        if (filterReportable && (!reportable || isFocused || (requirePositiveInterval && !hasPositiveInterval)))
                            continue;

                        int id = raw.sqlite3_column_int(stmt, 0);
                        var appSpan = raw.sqlite3_column_blob(stmt, 2);
                        var applicationName = !appSpan.IsEmpty
                            ? interner.Intern(appSpan)
                            : (raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_NULL ? processName : string.Empty);
                        double durationMs = raw.sqlite3_column_double(stmt, 5);
                        var duration = ComputeVisitDuration(durationMs, VisitSpan(captured, dbStartTime, dbEndTime));

                        DateTime? lastUpdated = null;
                        if (includeLastUpdated && raw.sqlite3_column_type(stmt, 8) != raw.SQLITE_NULL)
                        {
                            ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 8), ref parseCache, out var parsedUpd, out _, out _, out _, out _, needRawText: false);
                            lastUpdated = parsedUpd;
                        }

                        var record = new AppUsageRecord
                        {
                            Id = id,
                            ProcessName = processName,
                            ApplicationName = applicationName,
                            StartTime = dbStartTime,
                            EndTime = dbEndTime,
                            CapturedInterval = captured,
                            _accumulatedDuration = duration,
                            IsFocused = isFocused,
                            LastUpdated = lastUpdated,
                            Date = rowDate
                        };

                        int idx = records.Count;
                        if (idx >= sortKeys.Length) sortKeys = GrowSortKeys(sortKeys, idx);

                        var sortKey = new RowSortKey
                        {
                            WallTicks = startWallTicks,
                            RawStartTime = rawStart,
                            OffsetSortKey = startOffsetKey,
                            ProcessName = processName,
                            Id = id,
                            DateText = pendingInRange != null ? (lastDateString.Length > 0 ? lastDateString : Encoding.UTF8.GetString(dateSpan)) : null
                        };
                        sortKeys[idx] = sortKey;
                        records.Add(record);

                        if (!dayOutOfOrder && idx > dayStartIdx && CompareWithinDay(in sortKeys[idx - 1], in sortKey) > 0)
                            dayOutOfOrder = true;
                    }

                    if (rc != raw.SQLITE_DONE) ThrowSqliteError(db, rc);

                    if (dayOutOfOrder && records.Count - dayStartIdx > 1)
                        SortSlice(sortKeys, records, dayStartIdx, records.Count - dayStartIdx);

                    if (pendingInRange != null)
                    {
                        bool anyPendingAppended = false;
                        bool needFullSort = false;
                        string tailDateStr = records.Count > 0 ? (sortKeys[records.Count - 1].DateText ?? string.Empty) : string.Empty;

                        for (int i = 0; i < pendingInRange.Count; i++)
                        {
                            if (pendingMatched![i]) continue;
                            var slice = pendingInRange[i];
                            var key = slice.StorageKey;
                            bool reportable = !filterReportable || GetNormalizedReportableLocked(key.Process) != null;
                            bool hasPositivePending = slice.EndTime > slice.StartTime;

                            evidence?.Observe(key, pending: true);
                            if (checkFinalized && key == finalizedKey!.Value &&
                                (hasPositivePending || !requirePositiveInterval))
                            {
                                live!.MarkRepresented();
                                if (reportable && hasPositivePending)
                                    liveRepresentedOnChart = true;
                            }
                            if (!reportable || (filterReportable && requirePositiveInterval && !hasPositivePending))
                                continue;

                            var dbStartTime = slice.StartTime.LocalDateTime;
                            var dbEndTime = slice.EndTime.LocalDateTime;
                            (DateTimeOffset Start, DateTimeOffset End) captured = (slice.StartTime, slice.EndTime);
                            var duration = ComputeVisitDuration(slice.Duration.TotalMilliseconds, slice.EndTime - slice.StartTime);

                            var record = new AppUsageRecord
                            {
                                Id = -1,
                                ProcessName = key.Process,
                                ApplicationName = slice.ApplicationName,
                                StartTime = dbStartTime,
                                EndTime = dbEndTime,
                                CapturedInterval = captured,
                                _accumulatedDuration = duration,
                                IsFocused = false,
                                Date = slice.Date
                            };
                            if (evidence != null)
                                record.PendingReportKeys = [key];

                            int idx = records.Count;
                            if (idx >= sortKeys.Length) sortKeys = GrowSortKeys(sortKeys, idx);

                            var offset = slice.StartTime.Offset;
                            int offSign = offset < TimeSpan.Zero ? '-' : '+';
                            var absOff = offset < TimeSpan.Zero ? -offset : offset;
                            int offKey = (offSign << 16) | (absOff.Hours << 8) | absOff.Minutes;

                            sortKeys[idx] = new RowSortKey
                            {
                                WallTicks = slice.StartTime.DateTime.Ticks,
                                RawStartTime = key.Start,
                                OffsetSortKey = offKey,
                                ProcessName = key.Process,
                                Id = -1,
                                DateText = key.Date
                            };
                            records.Add(record);

                            if (!anyPendingAppended)
                            {
                                anyPendingAppended = true;
                                if (records.Count > 1 && string.CompareOrdinal(key.Date, tailDateStr) < 0)
                                    needFullSort = true;
                                else if (records.Count > 1 && string.CompareOrdinal(key.Date, tailDateStr) > 0)
                                    dayStartIdx = idx;
                            }
                            else if (string.CompareOrdinal(key.Date, sortKeys[idx - 1].DateText) != 0)
                            {
                                needFullSort = true;
                            }
                        }

                        if (anyPendingAppended)
                        {
                            if (needFullSort)
                            {
                                sortKeys.AsSpan(0, records.Count).Sort(CollectionsMarshal.AsSpan(records), default(FullRowSortComparer));
                            }
                            else if (records.Count - dayStartIdx > 1)
                            {
                                SortSlice(sortKeys, records, dayStartIdx, records.Count - dayStartIdx);
                            }
                        }
                    }
                    }
                    catch (Exception ex) when (ex is SqliteException or IOException)
                    {
                        readFailed = true;
                        CloseReadConnectionLocked();
                        throw;
                    }
                    finally
                    {
                        if (!readFailed)
                        {
                            ResetStatement(stmt);
                            ShrinkMemoryIfLargeScanLocked(rowsStepped);
                        }
                    }

                    return records;
                }
            }
            finally
            {
                ArrayPool<RowSortKey>.Shared.Return(sortKeys, clearArray: true);
            }
        }

        private static RowSortKey[] GrowSortKeys(RowSortKey[] sortKeys, int count)
        {
            var grown = ArrayPool<RowSortKey>.Shared.Rent(sortKeys.Length * 2);
            sortKeys.AsSpan(0, count).CopyTo(grown);
            ArrayPool<RowSortKey>.Shared.Return(sortKeys, clearArray: true);
            return grown;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string? GetNormalizedReportableLocked(string processName)
        {
            if (!_reportableProcessCache.TryGetValue(processName, out var normalized))
            {
                normalized = DashboardUsage.GetReportableProcessName(processName);
                _reportableProcessCache[processName] = normalized;
            }
            return normalized;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsReportable(Dictionary<string, bool> cache, string processName)
        {
            if (!cache.TryGetValue(processName, out bool reportable))
            {
                reportable = DashboardUsage.GetReportableProcessName(processName) != null;
                cache[processName] = reportable;
            }
            return reportable;
        }

        private static void SortSlice(RowSortKey[] keys, List<AppUsageRecord> records, int start, int length)
        {
            keys.AsSpan(start, length).Sort(CollectionsMarshal.AsSpan(records).Slice(start, length), default(DayRowSortComparer));
        }

        private struct Utf8StringInterner
        {
            private struct Entry
            {
                public int Hash;
                public byte[]? Bytes;
                public string? Value;
                public byte ProcessFlags; // 0 = unset, 1 = resolved, 2 = reportable, 4 = idle
                public string? NormalizedProcess;
                public int NormId;
            }

            private Entry[] _entries;
            private int _count;
            private Dictionary<string, int>? _normIds;

            public int Count => _count;
            public int NormCount => _normIds?.Count ?? 0;

            public Utf8StringInterner()
            {
                _entries = new Entry[128];
                _count = 0;
                _normIds = null;
            }

            public string Intern(ReadOnlySpan<byte> utf8)
            {
                if (utf8.IsEmpty) return string.Empty;
                return _entries[FindOrAdd(utf8)].Value!;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public string InternProcess(ReadOnlySpan<byte> utf8, out string? normalized, out bool isIdle, out int normId)
            {
                if (utf8.IsEmpty)
                {
                    normalized = null;
                    isIdle = false;
                    normId = -1;
                    return string.Empty;
                }

                int slot = FindOrAdd(utf8);
                ref var entry = ref _entries[slot];
                if ((entry.ProcessFlags & 1) == 0)
                {
                    var rawName = entry.Value!;
                    var norm = DashboardUsage.GetReportableProcessName(rawName);
                    bool idle = norm != null && string.Equals(rawName, AppUsageRecord.IdleProcessName, StringComparison.OrdinalIgnoreCase);
                    entry.NormalizedProcess = norm;
                    if (norm != null)
                    {
                        _normIds ??= new Dictionary<string, int>(32, StringComparer.OrdinalIgnoreCase);
                        if (!_normIds.TryGetValue(norm, out int id))
                        {
                            id = _normIds.Count;
                            _normIds[norm] = id;
                        }
                        entry.NormId = id;
                    }
                    else
                    {
                        entry.NormId = -1;
                    }
                    entry.ProcessFlags = (byte)(1 | (norm != null ? 2 : 0) | (idle ? 4 : 0));
                }

                normalized = entry.NormalizedProcess;
                isIdle = (entry.ProcessFlags & 4) != 0;
                normId = entry.NormId;
                return entry.Value!;
            }

            public int GetOrAddNormId(string normalized)
            {
                _normIds ??= new Dictionary<string, int>(32, StringComparer.OrdinalIgnoreCase);
                if (!_normIds.TryGetValue(normalized, out int id))
                {
                    id = _normIds.Count;
                    _normIds[normalized] = id;
                }
                return id;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private int FindOrAdd(ReadOnlySpan<byte> utf8)
            {
                int hash = ComputeHash(utf8);
                var entries = _entries;
                int mask = entries.Length - 1;
                int slot = hash & mask;

                while (true)
                {
                    ref var entry = ref entries[slot];
                    if (entry.Bytes == null)
                    {
                        var bytes = utf8.ToArray();
                        var text = Encoding.UTF8.GetString(bytes);
                        entry.Hash = hash;
                        entry.Bytes = bytes;
                        entry.Value = text;
                        if (++_count * 2 >= entries.Length)
                        {
                            Grow();
                            return FindExisting(utf8, hash);
                        }
                        return slot;
                    }

                    if (entry.Hash == hash && utf8.SequenceEqual(entry.Bytes))
                        return slot;

                    slot = (slot + 1) & mask;
                }
            }

            private int FindExisting(ReadOnlySpan<byte> utf8, int hash)
            {
                var entries = _entries;
                int mask = entries.Length - 1;
                int slot = hash & mask;
                while (true)
                {
                    ref var entry = ref entries[slot];
                    if (entry.Hash == hash && utf8.SequenceEqual(entry.Bytes))
                        return slot;
                    slot = (slot + 1) & mask;
                }
            }

            private void Grow()
            {
                var old = _entries;
                var next = new Entry[old.Length * 2];
                int mask = next.Length - 1;
                for (int i = 0; i < old.Length; i++)
                {
                    if (old[i].Bytes == null) continue;
                    int slot = old[i].Hash & mask;
                    while (next[slot].Bytes != null) slot = (slot + 1) & mask;
                    next[slot] = old[i];
                }
                _entries = next;
            }

            private static int ComputeHash(ReadOnlySpan<byte> data)
            {
                uint h = 2166136261u;
                for (int i = 0; i < data.Length; i++)
                    h = (h ^ data[i]) * 16777619u;
                return (int)h;
            }
        }

        private struct TimestampParseCache
        {
            private readonly TimeZoneInfo _zone;
            private readonly bool _supportsDst;
            private readonly long _baseOffsetTicks;
            private int _lastYmd;
            private long _lastDayTicks;
            private long _lastDateKey;
            private long _lastDateKeyTicks;
            private long _cachedUtcHour;
            private bool _cachedHourSafe;
            private long _cachedHourOffsetTicks;

            public TimestampParseCache()
            {
                _zone = TimeZoneInfo.Local;
                _supportsDst = _zone.SupportsDaylightSavingTime;
                _baseOffsetTicks = _zone.BaseUtcOffset.Ticks;
                _lastYmd = -1;
                _lastDayTicks = 0;
                _lastDateKey = -1;
                _lastDateKeyTicks = 0;
                _cachedUtcHour = long.MinValue;
                _cachedHourSafe = false;
                _cachedHourOffsetTicks = 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void SeedDateKey(long dateKey, long dayTicks)
            {
                _lastDateKey = dateKey;
                _lastDateKeyTicks = dayTicks;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool TryGetCachedDayTicks(ReadOnlySpan<byte> s, out long dayTicks)
            {
                if (s[4] == '-' && s[7] == '-')
                {
                    long dk = ((long)s[0] << 56) | ((long)s[1] << 48) | ((long)s[2] << 40) | ((long)s[3] << 32)
                        | ((long)s[5] << 24) | ((long)s[6] << 16) | ((long)s[8] << 8) | s[9];
                    if (dk == _lastDateKey)
                    {
                        dayTicks = _lastDateKeyTicks;
                        return true;
                    }
                }
                dayTicks = 0;
                return false;
            }

            public long GetDayTicks(int year, int month, int day)
            {
                int ymd = (year << 9) | (month << 5) | day;
                if (ymd == _lastYmd) return _lastDayTicks;
                long ticks = new DateTime(year, month, day).Ticks;
                _lastYmd = ymd;
                _lastDayTicks = ticks;
                return ticks;
            }

            public DateTime ToLocalDateTime(DateTimeOffset dto)
            {
                if (!_supportsDst)
                {
                    long localTicks = dto.UtcTicks + _baseOffsetTicks;
                    return (ulong)localTicks <= (ulong)DateTime.MaxValue.Ticks
                        ? new DateTime(localTicks, DateTimeKind.Local)
                        : dto.LocalDateTime;
                }

                long utcTicks = dto.UtcTicks;
                long utcHour = utcTicks / TimeSpan.TicksPerHour;
                if (utcHour != _cachedUtcHour)
                {
                    _cachedUtcHour = utcHour;
                    long hourTicks = utcHour * TimeSpan.TicksPerHour;
                    long prevTicks = hourTicks >= TimeSpan.TicksPerHour ? hourTicks - TimeSpan.TicksPerHour : 0;
                    long nextTicks = hourTicks <= DateTime.MaxValue.Ticks - TimeSpan.TicksPerHour
                        ? hourTicks + TimeSpan.TicksPerHour
                        : DateTime.MaxValue.Ticks;
                    var offPrev = _zone.GetUtcOffset(new DateTime(prevTicks, DateTimeKind.Utc));
                    var offCur = _zone.GetUtcOffset(new DateTime(hourTicks, DateTimeKind.Utc));
                    var offNext = _zone.GetUtcOffset(new DateTime(nextTicks, DateTimeKind.Utc));
                    _cachedHourSafe = offPrev == offCur && offCur == offNext;
                    _cachedHourOffsetTicks = offCur.Ticks;
                }

                if (_cachedHourSafe)
                {
                    long localTicks = utcTicks + _cachedHourOffsetTicks;
                    if ((ulong)localTicks <= (ulong)DateTime.MaxValue.Ticks)
                        return new DateTime(localTicks, DateTimeKind.Local);
                }

                return dto.LocalDateTime;
            }
        }

        private static bool TryMakeDateKey10(ReadOnlySpan<byte> s, out long key)
        {
            if (s[4] == '-' && s[7] == '-')
            {
                key = ((long)s[0] << 56) | ((long)s[1] << 48) | ((long)s[2] << 40) | ((long)s[3] << 32)
                    | ((long)s[5] << 24) | ((long)s[6] << 16) | ((long)s[8] << 8) | s[9];
                return true;
            }
            key = -1;
            return false;
        }

        private static DateTime ParseDate10OrFallback(ReadOnlySpan<byte> s, out string? rawText)
        {
            if (TryParseDigits4(s, 0, out int y) &&
                TryParseDigits2(s, 5, out int m) &&
                TryParseDigits2(s, 8, out int d) &&
                y is >= 1 and <= 9999 &&
                m is >= 1 and <= 12 &&
                d >= 1 && d <= DateTime.DaysInMonth(y, m))
            {
                rawText = null;
                return new DateTime(y, m, d);
            }

            rawText = Encoding.UTF8.GetString(s);
            return DateTime.Parse(rawText, CultureInfo.InvariantCulture);
        }

        private static void ParseTimestampUtf8(
            ReadOnlySpan<byte> s,
            ref TimestampParseCache cache,
            out DateTime parsedDateTime,
            out DateTimeOffset? capturedOffset,
            out long wallTicks,
            out int offsetSortKey,
            out string? rawText,
            bool needRawText = true,
            bool computeLocalTime = true)
        {
            // Fast path for canonical 33-byte ISO-8601 ("yyyy-MM-ddTHH:mm:ss.fffffff±HH:MM") with zero divisions.
            if (s.Length == 33 && s[10] == 'T' && s[13] == ':' && s[16] == ':' && s[19] == '.' && s[30] == ':' &&
                (s[27] == '-' || s[27] == '+') &&
                cache.TryGetCachedDayTicks(s, out long fastDayTicks) &&
                TryParseDigits2(s, 11, out int fh) && fh <= 23 &&
                TryParseDigits2(s, 14, out int fmi) && fmi <= 59 &&
                TryParseDigits2(s, 17, out int fse) && fse <= 59 &&
                TryParseDigits7(s, 20, out long fFrac) &&
                TryParseDigits2(s, 28, out int foh) &&
                TryParseDigits2(s, 31, out int fom) &&
                (foh < 14 || (foh == 14 && fom == 0)) && fom <= 59)
            {
                long ticks = fastDayTicks
                    + fh * TimeSpan.TicksPerHour
                    + fmi * TimeSpan.TicksPerMinute
                    + fse * TimeSpan.TicksPerSecond
                    + fFrac;
                byte tz = s[27];
                long offTicks = (tz == '-' ? -1L : 1L) * (foh * TimeSpan.TicksPerHour + fom * TimeSpan.TicksPerMinute);
                long utcTicks = ticks - offTicks;
                if ((ulong)utcTicks <= (ulong)DateTime.MaxValue.Ticks)
                {
                    var dto = new DateTimeOffset(ticks, new TimeSpan(offTicks));
                    capturedOffset = dto;
                    parsedDateTime = computeLocalTime ? cache.ToLocalDateTime(dto) : default;
                    wallTicks = ticks;
                    offsetSortKey = (tz << 16) | (foh << 8) | fom;
                    rawText = null;
                    return;
                }
            }

            if (s.Length >= 19 &&
                s[4] == '-' && s[7] == '-' &&
                (s[10] == 'T' || s[10] == ' ') &&
                s[13] == ':' && s[16] == ':' &&
                TryParseDigits2(s, 11, out int h) &&
                TryParseDigits2(s, 14, out int mi) &&
                TryParseDigits2(s, 17, out int se) &&
                h <= 23 && mi <= 59 && se <= 59)
            {
                long dayTicks;
                if (!cache.TryGetCachedDayTicks(s, out dayTicks))
                {
                    if (!TryParseDigits4(s, 0, out int y) ||
                        !TryParseDigits2(s, 5, out int mo) ||
                        !TryParseDigits2(s, 8, out int d) ||
                        y is < 1 or > 9999 ||
                        mo is < 1 or > 12 ||
                        d < 1 || d > DateTime.DaysInMonth(y, mo))
                        goto Fallback;
                    dayTicks = cache.GetDayTicks(y, mo, d);
                }

                long fracTicks = 0;
                int fracDigits = 0;
                int idx = 19;
                bool fracValid = true;
                if (idx < s.Length && s[idx] == '.')
                {
                    idx++;
                    if (idx + 7 <= s.Length && TryParseDigits7(s, idx, out long f7) &&
                        (idx + 7 == s.Length || (uint)(s[idx + 7] - '0') > 9))
                    {
                        fracTicks = f7;
                        fracDigits = 7;
                        idx += 7;
                    }
                    else
                    {
                        int scale = 1_000_000;
                        while (idx < s.Length)
                        {
                            uint digit = (uint)(s[idx] - '0');
                            if (digit > 9) break;
                            fracDigits++;
                            if (fracDigits > 7)
                            {
                                fracValid = false;
                                break;
                            }
                            fracTicks += digit * scale;
                            scale /= 10;
                            idx++;
                        }
                        if (fracDigits == 0) fracValid = false;
                    }
                }

                if (fracValid)
                {
                    long ticks = dayTicks
                        + h * TimeSpan.TicksPerHour
                        + mi * TimeSpan.TicksPerMinute
                        + se * TimeSpan.TicksPerSecond
                        + fracTicks;

                    if (idx == s.Length)
                    {
                        parsedDateTime = new DateTime(ticks, DateTimeKind.Unspecified);
                        capturedOffset = null;
                        wallTicks = ticks;
                        offsetSortKey = 0;
                        rawText = needRawText ? Encoding.UTF8.GetString(s) : null;
                        return;
                    }

                    byte tz = s[idx];
                    if (tz == 'Z' && idx + 1 == s.Length)
                    {
                        var dto = new DateTimeOffset(ticks, TimeSpan.Zero);
                        capturedOffset = dto;
                        parsedDateTime = computeLocalTime ? cache.ToLocalDateTime(dto) : default;
                        wallTicks = ticks;
                        offsetSortKey = 'Z' << 16;
                        rawText = (needRawText && (s[10] != 'T' || fracDigits != 7)) ? Encoding.UTF8.GetString(s) : null;
                        return;
                    }

                    if ((tz == '+' || tz == '-') && idx + 6 == s.Length && s[idx + 3] == ':' &&
                        TryParseDigits2(s, idx + 1, out int oh) &&
                        TryParseDigits2(s, idx + 4, out int om) &&
                        (oh < 14 || (oh == 14 && om == 0)) && om <= 59)
                    {
                        int sign = tz == '-' ? -1 : 1;
                        long offTicks = sign * (oh * TimeSpan.TicksPerHour + om * TimeSpan.TicksPerMinute);
                        long utcTicks = ticks - offTicks;
                        if ((ulong)utcTicks <= (ulong)DateTime.MaxValue.Ticks)
                        {
                            var dto = new DateTimeOffset(ticks, new TimeSpan(offTicks));
                            capturedOffset = dto;
                            parsedDateTime = computeLocalTime ? cache.ToLocalDateTime(dto) : default;
                            wallTicks = ticks;
                            offsetSortKey = (tz << 16) | (oh << 8) | om;
                            rawText = (needRawText && (s[10] != 'T' || fracDigits != 7)) ? Encoding.UTF8.GetString(s) : null;
                            return;
                        }
                    }
                }
            }

            Fallback:
            rawText = Encoding.UTF8.GetString(s);
            parsedDateTime = DateTime.Parse(rawText, CultureInfo.InvariantCulture);
            capturedOffset = parsedDateTime.Kind != DateTimeKind.Unspecified &&
                DateTimeOffset.TryParse(rawText, CultureInfo.InvariantCulture, out var parsedDto)
                ? parsedDto
                : null;
            wallTicks = long.MinValue;
            offsetSortKey = 0;
        }

        private static bool TryParseDigits2(ReadOnlySpan<byte> s, int offset, out int value)
        {
            uint d0 = (uint)(s[offset] - '0');
            uint d1 = (uint)(s[offset + 1] - '0');
            if (d0 <= 9 && d1 <= 9)
            {
                value = (int)(d0 * 10 + d1);
                return true;
            }
            value = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryParseDigits7(ReadOnlySpan<byte> s, int offset, out long value)
        {
            uint d0 = (uint)(s[offset] - '0');
            uint d1 = (uint)(s[offset + 1] - '0');
            uint d2 = (uint)(s[offset + 2] - '0');
            uint d3 = (uint)(s[offset + 3] - '0');
            uint d4 = (uint)(s[offset + 4] - '0');
            uint d5 = (uint)(s[offset + 5] - '0');
            uint d6 = (uint)(s[offset + 6] - '0');
            if (d0 <= 9 && d1 <= 9 && d2 <= 9 && d3 <= 9 && d4 <= 9 && d5 <= 9 && d6 <= 9)
            {
                value = d0 * 1_000_000L + d1 * 100_000L + d2 * 10_000L + d3 * 1_000L + d4 * 100L + d5 * 10L + d6;
                return true;
            }
            value = 0;
            return false;
        }

        private static bool TryParseDigits4(ReadOnlySpan<byte> s, int offset, out int value)
        {
            uint d0 = (uint)(s[offset] - '0');
            uint d1 = (uint)(s[offset + 1] - '0');
            uint d2 = (uint)(s[offset + 2] - '0');
            uint d3 = (uint)(s[offset + 3] - '0');
            if (d0 <= 9 && d1 <= 9 && d2 <= 9 && d3 <= 9)
            {
                value = (int)(d0 * 1000 + d1 * 100 + d2 * 10 + d3);
                return true;
            }
            value = 0;
            return false;
        }

        private static TimeSpan? VisitSpan((DateTimeOffset Start, DateTimeOffset End)? captured, DateTime start, DateTime? end)
            => captured is { } interval ? interval.End - interval.Start
                : start.Kind == DateTimeKind.Unspecified && end is { Kind: DateTimeKind.Unspecified } wallEnd
                    ? wallEnd - start : null;

        private static TimeSpan ComputeVisitDuration(double milliseconds, TimeSpan? span)
        {
            if (milliseconds > AppUsageRecord.LegacyVisitLimit.TotalMilliseconds &&
                !(milliseconds <= span?.TotalMilliseconds))
                return AppUsageRecord.LegacyVisitLimit;

            return TimeSpan.FromTicks(checked((long)Math.Round(
                Math.Min(milliseconds, UsageSlice.MaximumDuration.TotalMilliseconds) * TimeSpan.TicksPerMillisecond)));
        }

        public bool WipeDatabase()
        {
            if (!_initializedSuccessfully)
            {
                return false;
            }

            lock (_readLock)
                CloseReadConnectionLocked();

            bool deleteCommitted = false;
            try
            {
                using var connection = CreateConnection();
                OpenConnection(connection);

                using (var tx = connection.BeginTransaction())
                using (var cmd = connection.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "DELETE FROM app_usage;";
                    cmd.ExecuteNonQuery();
                    tx.Commit();
                    deleteCommitted = true;
                }

                using var vacuumCmd = connection.CreateCommand();
                vacuumCmd.CommandText = "VACUUM;";
                vacuumCmd.ExecuteNonQuery();
            }
            catch (Exception ex) when (ex is SqliteException or IOException)
            {
                App.LogException(deleteCommitted ? "Usage data deleted, but database compaction failed" : "Deleting usage data failed", ex);
            }
            finally
            {
                lock (_readLock)
                {
                    ClearDayCacheLocked();
                }
            }

            return deleteCommitted;
        }

        private readonly record struct AppDaySummary(
            int NormId,
            string NormalizedProcess,
            string FirstRawProcess,
            string FirstAppName,
            long ActiveTicks,
            long IdleTicks,
            long MinStartTicks,
            long MaxEndTicks);

        private sealed class FinalizedDaySummary
        {
            public static readonly FinalizedDaySummary Empty = new([], 0, 0, false, 0, 0, null, hasDetailTimestamps: true);

            public FinalizedDaySummary(
                AppDaySummary[] apps,
                long activeTicks,
                long idleTicks,
                bool hasActiveUsage,
                long dailyCapturedTicks,
                long dailyWallTicks,
                AppDaySummary[]? nonPositiveApps,
                bool hasDetailTimestamps)
            {
                Apps = apps;
                ActiveTicks = activeTicks;
                IdleTicks = idleTicks;
                HasActiveUsage = hasActiveUsage;
                DailyCapturedTicks = dailyCapturedTicks;
                DailyWallTicks = dailyWallTicks;
                NonPositiveApps = nonPositiveApps;
                HasDetailTimestamps = hasDetailTimestamps;
            }

            public AppDaySummary[] Apps { get; }
            public long ActiveTicks { get; }
            public long IdleTicks { get; }
            public bool HasActiveUsage { get; }
            public long DailyCapturedTicks { get; }
            public long DailyWallTicks { get; }
            public AppDaySummary[]? NonPositiveApps { get; }
            public bool HasDetailTimestamps { get; }
            public TimeZoneInfo? HourlyZone { get; set; }
            public double[]? HourlyHours { get; set; }
            public bool[]? HasHourlySlot { get; set; }
        }

#if !UNIT_TEST || LEDGER_TEST
        private struct DayAppAcc
        {
            public int NormId;
            public string NormalizedProcess;
            public string FirstRawProcess;
            public string FirstAppName;
            public RowSortKey FirstSortKey;
            public long ActiveTicks;
            public long IdleTicks;
            public long MinStartTicks;
            public long MaxEndTicks;
            public List<StoredUsageSliceKey>? PendingKeys;
        }

        private struct RangeAppAcc
        {
            public string NormalizedProcess;
            public string FirstRawProcess;
            public string FirstAppName;
            public long ActiveTicks;
            public long IdleTicks;
            public IntPtr WindowHandle;
            public int ProcessId;
            public string? WindowTitle;
        }

        private sealed class DayStreamScratch
        {
            private int[] _posByNormId = new int[128];
            public readonly List<DayAppAcc> PosApps = new(32);
            public Dictionary<int, int>? NonPosByNormId;
            public List<DayAppAcc>? NonPosApps;

            public DayStreamScratch()
            {
                Array.Fill(_posByNormId, -1);
            }

            public void Clear()
            {
                var span = CollectionsMarshal.AsSpan(PosApps);
                for (int i = 0; i < span.Length; i++)
                {
                    int nid = span[i].NormId;
                    if ((uint)nid < (uint)_posByNormId.Length)
                        _posByNormId[nid] = -1;
                }
                PosApps.Clear();
                NonPosByNormId?.Clear();
                NonPosApps?.Clear();
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void EnsureCapacity(int normId)
            {
                if (normId < _posByNormId.Length) return;
                int oldLen = _posByNormId.Length;
                int newLen = Math.Max(oldLen * 2, normId + 32);
                Array.Resize(ref _posByNormId, newLen);
                Array.Fill(_posByNormId, -1, oldLen, newLen - oldLen);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void AddAppFast(
                sqlite3_stmt stmt,
                ref Utf8StringInterner interner,
                bool hasPositive,
                int normId,
                string normalized,
                string rawProcess,
                long startWallTicks,
                int startOffsetKey,
                string? rawStart,
                ReadOnlySpan<byte> startSpan,
                long durationTicks,
                bool isIdle,
                long startLocalTicks,
                long endLocalTicks)
            {
                if (hasPositive)
                {
                    EnsureCapacity(normId);
                    int idx = _posByNormId[normId];
                    if (idx >= 0)
                    {
                        ref var acc = ref CollectionsMarshal.AsSpan(PosApps)[idx];
                        if (isIdle) acc.IdleTicks += durationTicks;
                        else acc.ActiveTicks += durationTicks;

                        if (startLocalTicks < acc.MinStartTicks) acc.MinStartTicks = startLocalTicks;
                        if (endLocalTicks > acc.MaxEndTicks) acc.MaxEndTicks = endLocalTicks;

                        if (startWallTicks != long.MinValue && acc.FirstSortKey.WallTicks != long.MinValue &&
                            startWallTicks > acc.FirstSortKey.WallTicks)
                            return;

                        TryReplaceEarlier(ref acc, stmt, ref interner, normalized, rawProcess,
                            startWallTicks, startOffsetKey, rawStart, startSpan);
                        return;
                    }

                    _posByNormId[normId] = PosApps.Count;
                    PosApps.Add(CreateEntry(normId, stmt, ref interner, normalized, rawProcess,
                        startWallTicks, startOffsetKey, rawStart, startSpan,
                        durationTicks, isIdle, startLocalTicks, endLocalTicks));
                    return;
                }

                AddNonPositive(stmt, ref interner, normId, normalized, rawProcess,
                    startWallTicks, startOffsetKey, rawStart, startSpan,
                    durationTicks, isIdle, startLocalTicks, endLocalTicks);
            }

            private void AddNonPositive(
                sqlite3_stmt stmt,
                ref Utf8StringInterner interner,
                int normId,
                string normalized,
                string rawProcess,
                long startWallTicks,
                int startOffsetKey,
                string? rawStart,
                ReadOnlySpan<byte> startSpan,
                long durationTicks,
                bool isIdle,
                long startLocalTicks,
                long endLocalTicks)
            {
                var map = NonPosByNormId ??= new Dictionary<int, int>(8);
                var list = NonPosApps ??= new List<DayAppAcc>(8);
                if (!map.TryGetValue(normId, out int idx))
                {
                    map[normId] = list.Count;
                    list.Add(CreateEntry(normId, stmt, ref interner, normalized, rawProcess,
                        startWallTicks, startOffsetKey, rawStart, startSpan,
                        durationTicks, isIdle, startLocalTicks, endLocalTicks));
                    return;
                }

                ref var acc = ref CollectionsMarshal.AsSpan(list)[idx];
                if (isIdle) acc.IdleTicks += durationTicks;
                else acc.ActiveTicks += durationTicks;
                if (startLocalTicks < acc.MinStartTicks) acc.MinStartTicks = startLocalTicks;
                if (endLocalTicks > acc.MaxEndTicks) acc.MaxEndTicks = endLocalTicks;
                if (startWallTicks != long.MinValue && acc.FirstSortKey.WallTicks != long.MinValue &&
                    startWallTicks > acc.FirstSortKey.WallTicks)
                    return;

                TryReplaceEarlier(ref acc, stmt, ref interner, normalized, rawProcess,
                    startWallTicks, startOffsetKey, rawStart, startSpan);
            }

            private static DayAppAcc CreateEntry(
                int normId,
                sqlite3_stmt stmt,
                ref Utf8StringInterner interner,
                string normalized,
                string rawProcess,
                long startWallTicks,
                int startOffsetKey,
                string? rawStart,
                ReadOnlySpan<byte> startSpan,
                long durationTicks,
                bool isIdle,
                long startLocalTicks,
                long endLocalTicks)
            {
                int id = raw.sqlite3_column_int(stmt, 0);
                var appSpan = raw.sqlite3_column_blob(stmt, 2);
                var appName = !appSpan.IsEmpty
                    ? interner.Intern(appSpan)
                    : (raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_NULL ? rawProcess : string.Empty);
                bool startIsNonCanonical = startSpan.Length < 27 || startSpan[10] != (byte)'T' || startSpan[19] != (byte)'.';
                return new DayAppAcc
                {
                    NormId = normId,
                    NormalizedProcess = normalized,
                    FirstRawProcess = rawProcess,
                    FirstAppName = appName,
                    FirstSortKey = new RowSortKey
                    {
                        WallTicks = startWallTicks,
                        RawStartTime = rawStart ?? (startIsNonCanonical && !startSpan.IsEmpty ? Encoding.UTF8.GetString(startSpan) : null),
                        OffsetSortKey = startOffsetKey,
                        ProcessName = rawProcess,
                        Id = id
                    },
                    ActiveTicks = isIdle ? 0 : durationTicks,
                    IdleTicks = isIdle ? durationTicks : 0,
                    MinStartTicks = startLocalTicks,
                    MaxEndTicks = endLocalTicks
                };
            }

            private static void TryReplaceEarlier(
                ref DayAppAcc acc,
                sqlite3_stmt stmt,
                ref Utf8StringInterner interner,
                string normalized,
                string rawProcess,
                long startWallTicks,
                int startOffsetKey,
                string? rawStart,
                ReadOnlySpan<byte> startSpan)
            {
                bool startIsNonCanonical = startSpan.Length < 27 || startSpan[10] != (byte)'T' || startSpan[19] != (byte)'.';
                var candidate = new RowSortKey
                {
                    WallTicks = startWallTicks,
                    RawStartTime = rawStart ?? (startIsNonCanonical && !startSpan.IsEmpty ? Encoding.UTF8.GetString(startSpan) : null),
                    OffsetSortKey = startOffsetKey,
                    ProcessName = rawProcess,
                    Id = raw.sqlite3_column_int(stmt, 0)
                };
                if (CompareWithinDay(in candidate, in acc.FirstSortKey) >= 0) return;

                var appSpan = raw.sqlite3_column_blob(stmt, 2);
                var appName = !appSpan.IsEmpty
                    ? interner.Intern(appSpan)
                    : (raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_NULL ? rawProcess : string.Empty);
                acc.FirstSortKey = candidate;
                acc.NormalizedProcess = normalized;
                acc.FirstRawProcess = rawProcess;
                acc.FirstAppName = appName;
            }

            public void AddAppDirect(
                bool hasPositive,
                int normId,
                string normalized,
                string rawProcess,
                string appName,
                in RowSortKey sortKey,
                long durationTicks,
                bool isIdle,
                long startLocalTicks,
                long endLocalTicks,
                StoredUsageSliceKey? pendingKey = null)
            {
                List<DayAppAcc> list;
                int idx;
                if (hasPositive)
                {
                    EnsureCapacity(normId);
                    list = PosApps;
                    idx = _posByNormId[normId];
                    if (idx < 0)
                    {
                        _posByNormId[normId] = list.Count;
                        list.Add(new DayAppAcc
                        {
                            NormId = normId,
                            NormalizedProcess = normalized,
                            FirstRawProcess = rawProcess,
                            FirstAppName = appName,
                            FirstSortKey = sortKey,
                            ActiveTicks = isIdle ? 0 : durationTicks,
                            IdleTicks = isIdle ? durationTicks : 0,
                            MinStartTicks = startLocalTicks,
                            MaxEndTicks = endLocalTicks,
                            PendingKeys = pendingKey is { } pk ? [pk] : null
                        });
                        return;
                    }
                }
                else
                {
                    var map = NonPosByNormId ??= new Dictionary<int, int>(8);
                    list = NonPosApps ??= new List<DayAppAcc>(8);
                    if (!map.TryGetValue(normId, out idx))
                    {
                        map[normId] = list.Count;
                        list.Add(new DayAppAcc
                        {
                            NormId = normId,
                            NormalizedProcess = normalized,
                            FirstRawProcess = rawProcess,
                            FirstAppName = appName,
                            FirstSortKey = sortKey,
                            ActiveTicks = isIdle ? 0 : durationTicks,
                            IdleTicks = isIdle ? durationTicks : 0,
                            MinStartTicks = startLocalTicks,
                            MaxEndTicks = endLocalTicks,
                            PendingKeys = pendingKey is { } pk ? [pk] : null
                        });
                        return;
                    }
                }

                ref var acc = ref CollectionsMarshal.AsSpan(list)[idx];
                if (isIdle) acc.IdleTicks += durationTicks;
                else acc.ActiveTicks += durationTicks;
                if (startLocalTicks < acc.MinStartTicks) acc.MinStartTicks = startLocalTicks;
                if (endLocalTicks > acc.MaxEndTicks) acc.MaxEndTicks = endLocalTicks;
                if (pendingKey is { } key) (acc.PendingKeys ??= []).Add(key);
                if (CompareWithinDay(in sortKey, in acc.FirstSortKey) < 0)
                {
                    acc.FirstSortKey = sortKey;
                    acc.NormalizedProcess = normalized;
                    acc.FirstRawProcess = rawProcess;
                    acc.FirstAppName = appName;
                }
            }

            public FinalizedDaySummary BuildSummary(
                long activeTicks,
                long idleTicks,
                bool hasActiveUsage,
                long dailyCapturedTicks,
                long dailyWallTicks,
                bool hasDetailTimestamps)
            {
                if (PosApps.Count == 0 && (NonPosApps == null || NonPosApps.Count == 0))
                    return FinalizedDaySummary.Empty;

                var apps = FreezeApps(PosApps);
                var nonPos = NonPosApps is { Count: > 0 } ? FreezeApps(NonPosApps) : null;
                return new FinalizedDaySummary(
                    apps, activeTicks, idleTicks, hasActiveUsage, dailyCapturedTicks, dailyWallTicks, nonPos, hasDetailTimestamps);
            }

            private static AppDaySummary[] FreezeApps(List<DayAppAcc> list)
            {
                if (list.Count == 0) return [];
                var arr = new AppDaySummary[list.Count];
                var span = CollectionsMarshal.AsSpan(list);
                for (int i = 0; i < span.Length; i++)
                {
                    ref readonly var a = ref span[i];
                    arr[i] = new AppDaySummary(
                        a.NormId, a.NormalizedProcess, a.FirstRawProcess, a.FirstAppName,
                        a.ActiveTicks, a.IdleTicks, a.MinStartTicks, a.MaxEndTicks);
                }
                return arr;
            }
        }

        private readonly DayStreamScratch _dayScratch = new();

        private bool TryGetCachedDayLocked(long dayTicks, out FinalizedDaySummary summary)
        {
            if (_dayCache.TryGetValue(dayTicks, out var entry))
            {
                if (entry.Node != _dayCacheLru.Last)
                {
                    _dayCacheLru.Remove(entry.Node);
                    _dayCacheLru.AddLast(entry.Node);
                }
                summary = entry.Summary;
                return true;
            }

            summary = null!;
            return false;
        }

        private void CacheDayLocked(long dayTicks, FinalizedDaySummary summary)
        {
            if (_dayCache.TryGetValue(dayTicks, out var existing))
            {
                if (existing.Node != _dayCacheLru.Last)
                {
                    _dayCacheLru.Remove(existing.Node);
                    _dayCacheLru.AddLast(existing.Node);
                }
                _dayCache[dayTicks] = (summary, existing.Node);
                _hasCachedDays = true;
                return;
            }

            LinkedListNode<long> node;
            if (_dayCache.Count >= MaxCachedDays && _dayCacheLru.First is { } oldest)
            {
                _dayCacheLru.RemoveFirst();
                _dayCache.Remove(oldest.Value);
                oldest.Value = dayTicks;
                node = oldest;
                _dayCacheLru.AddLast(node);
            }
            else
            {
                node = _dayCacheLru.AddLast(dayTicks);
            }

            _dayCache[dayTicks] = (summary, node);
            _hasCachedDays = true;
        }

        private void StreamFinalizedRangeLocked(
            sqlite3 db,
            DateTime missStart,
            DateTime missEnd,
            FinalizedDaySummary[] daySummaries,
            long queryStartTicks)
        {
            string startStr = StoredUsageSliceKey.FormatDay(missStart);
            string endStr = StoredUsageSliceKey.FormatDay(missEnd);
            var stmt = GetPreparedStatementLocked(db, ref _stmtRangeReportable, SqlRangeReportable);
            int rowsStepped = 0;
            bool failed = false;

            using var dailyAcc = new UsageIntervalEngine.DailyIntervalAccumulator();
            _dayScratch.Clear();

            long rangeStartTicks = missStart.Date.Ticks;
            long rangeEndTicks = missEnd.Date.Ticks;
            long nextEmptyDayTicks = rangeStartTicks;

            long currentDayTicks = long.MinValue;
            long lastDateKey = -1;
            string lastDateText = string.Empty;
            long dayActiveTicks = 0;
            long dayIdleTicks = 0;
            bool dayHasActive = false;

            try
            {
                int rc = raw.sqlite3_bind_text(stmt, 1, startStr);
                if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);
                rc = raw.sqlite3_bind_text(stmt, 2, endStr);
                if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);

                ref var interner = ref _sharedInterner;
                var parseCache = new TimestampParseCache();

                while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                {
                    rowsStepped++;
                    var dateSpan = raw.sqlite3_column_blob(stmt, 7);
                    long rowDayTicks;
                    if (dateSpan.Length == 10 && TryMakeDateKey10(dateSpan, out long dk))
                    {
                        if (dk == lastDateKey)
                        {
                            rowDayTicks = currentDayTicks;
                        }
                        else
                        {
                            FlushCurrentDay();
                            rowDayTicks = ParseDate10OrFallback(dateSpan, out _).Date.Ticks;
                            lastDateKey = dk;
                            currentDayTicks = rowDayTicks;
                            parseCache.SeedDateKey(dk, rowDayTicks);
                        }
                    }
                    else
                    {
                        var dateText = Encoding.UTF8.GetString(dateSpan);
                        if (string.Equals(dateText, lastDateText, StringComparison.Ordinal))
                        {
                            rowDayTicks = currentDayTicks;
                        }
                        else
                        {
                            FlushCurrentDay();
                            rowDayTicks = DateTime.Parse(dateText, CultureInfo.InvariantCulture).Date.Ticks;
                            lastDateKey = -1;
                            lastDateText = dateText;
                            currentDayTicks = rowDayTicks;
                        }
                    }

                    var processName = interner.InternProcess(raw.sqlite3_column_blob(stmt, 1), out var normalized, out bool isIdle, out int normId);
                    if (normalized == null) continue;

                    var startSpan = raw.sqlite3_column_blob(stmt, 3);
                    ParseTimestampUtf8(startSpan, ref parseCache, out var dbStartTime, out var capturedStart,
                        out long startWallTicks, out int startOffsetKey, out var rawStart,
                        needRawText: false, computeLocalTime: false);

                    var endSpan = raw.sqlite3_column_blob(stmt, 4);
                    ParseTimestampUtf8(endSpan, ref parseCache, out var dbEndTime, out var capturedEnd,
                        out _, out _, out _, needRawText: false, computeLocalTime: false);

                    (DateTimeOffset Start, DateTimeOffset End)? captured = capturedStart.HasValue && capturedEnd.HasValue
                        ? (capturedStart.Value, capturedEnd.Value)
                        : null;

                    bool hasPositive = captured is { } ci
                        ? ci.End > ci.Start
                        : dbEndTime > dbStartTime;

                    double durationMs = raw.sqlite3_column_double(stmt, 5);
                    var duration = ComputeVisitDuration(durationMs, VisitSpan(captured, dbStartTime, dbEndTime));
                    long durationTicks = duration.Ticks;
                    if (durationTicks <= 0) continue;

                    _dayScratch.AddAppFast(
                        stmt, ref interner, hasPositive, normId, normalized, processName,
                        startWallTicks, startOffsetKey, rawStart, startSpan, durationTicks, isIdle,
                        startLocalTicks: 0, endLocalTicks: 0);

                    if (!hasPositive) continue;

                    if (isIdle)
                    {
                        dayIdleTicks += durationTicks;
                    }
                    else
                    {
                        dayActiveTicks += durationTicks;
                        dayHasActive = true;
                        if (captured is { } cap)
                            dailyAcc.AddCaptured(cap.Start.UtcTicks, cap.End.UtcTicks, durationTicks);
                        else
                            dailyAcc.AddWall(dbStartTime.Ticks, dbEndTime.Ticks, durationTicks);
                    }
                }

                if (rc != raw.SQLITE_DONE) ThrowSqliteError(db, rc);
                FlushCurrentDay();

                for (long d = nextEmptyDayTicks; d <= rangeEndTicks; d += TimeSpan.TicksPerDay)
                {
                    daySummaries[(int)((d - queryStartTicks) / TimeSpan.TicksPerDay)] = FinalizedDaySummary.Empty;
                    if (!_dayCache.ContainsKey(d))
                        CacheDayLocked(d, FinalizedDaySummary.Empty);
                }
            }
            catch (Exception ex) when (ex is SqliteException or IOException)
            {
                failed = true;
                CloseReadConnectionLocked();
                throw;
            }
            finally
            {
                _dayScratch.Clear();
                if (!failed)
                {
                    ResetStatement(stmt);
                    ShrinkMemoryIfLargeScanLocked(rowsStepped);
                }
            }

            void FlushCurrentDay()
            {
                if (currentDayTicks == long.MinValue) return;

                var (capTicks, wallTicks) = dailyAcc.CompleteDay();
                var summary = _dayScratch.BuildSummary(
                    dayActiveTicks, dayIdleTicks, dayHasActive, capTicks, wallTicks, hasDetailTimestamps: false);

                if (currentDayTicks >= rangeStartTicks && currentDayTicks <= rangeEndTicks)
                {
                    for (long d = nextEmptyDayTicks; d < currentDayTicks; d += TimeSpan.TicksPerDay)
                    {
                        daySummaries[(int)((d - queryStartTicks) / TimeSpan.TicksPerDay)] = FinalizedDaySummary.Empty;
                        if (!_dayCache.ContainsKey(d))
                            CacheDayLocked(d, FinalizedDaySummary.Empty);
                    }
                    daySummaries[(int)((currentDayTicks - queryStartTicks) / TimeSpan.TicksPerDay)] = summary;
                    CacheDayLocked(currentDayTicks, summary);
                    if (currentDayTicks >= nextEmptyDayTicks)
                        nextEmptyDayTicks = currentDayTicks + TimeSpan.TicksPerDay;
                }

                _dayScratch.Clear();
                dayActiveTicks = 0;
                dayIdleTicks = 0;
                dayHasActive = false;
            }
        }

        private FinalizedDaySummary StreamSingleDayLocked(
            sqlite3 db,
            DateTime day,
            UsageSlice[]? pending,
            UsageReportSnapshot.LiveVisit? live,
            UsageReportEvidence? evidence,
            TimeZoneInfo? hourlyZone,
            bool requirePositiveForLiveRep,
            bool cacheResult,
            out bool liveRepresentedOnChart,
            out Dictionary<string, List<StoredUsageSliceKey>>? pendingKeysByProcess,
            AppUsageRecord? foldLiveRecord = null,
            DateTime foldLiveEnd = default)
        {
            liveRepresentedOnChart = false;
            pendingKeysByProcess = null;
            string dayStr = StoredUsageSliceKey.FormatDay(day);
            long dayTicks = day.Date.Ticks;

            List<UsageSlice>? pendingForDay = null;
            Dictionary<StoredUsageSliceKey, int>? pendingMap = null;
            bool[]? pendingMatched = null;
            if (pending is { Length: > 0 })
            {
                foreach (var slice in pending)
                {
                    var key = slice.StorageKey;
                    if (!string.Equals(key.Date, dayStr, StringComparison.Ordinal)) continue;
                    pendingMap ??= new Dictionary<StoredUsageSliceKey, int>();
                    if (pendingMap.TryAdd(key, pendingForDay?.Count ?? 0))
                        (pendingForDay ??= []).Add(slice);
                }
                if (pendingForDay != null)
                    pendingMatched = new bool[pendingForDay.Count];
            }

            var finalizedKey = live?.FinalizedKey;
            bool checkFinalized = finalizedKey is { } fk && string.Equals(fk.Date, dayStr, StringComparison.Ordinal);
            bool needKey = pendingMap != null || checkFinalized || (evidence != null && (evidence.HasShown || evidence.HasMissing));

            var stmt = GetPreparedStatementLocked(db, ref _stmtRangeReportable, SqlRangeReportable);
            int rowsStepped = 0;
            bool failed = false;

            using var dailyAcc = new UsageIntervalEngine.DailyIntervalAccumulator();
            var hourlyAcc = hourlyZone != null ? new UsageIntervalEngine.HourlyIntervalAccumulator(hourlyZone) : default;
            _dayScratch.Clear();

            long dayActiveTicks = 0;
            long dayIdleTicks = 0;
            bool dayHasActive = false;

            try
            {
                int rc = raw.sqlite3_bind_text(stmt, 1, dayStr);
                if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);
                rc = raw.sqlite3_bind_text(stmt, 2, dayStr);
                if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);

                ref var interner = ref _sharedInterner;
                var parseCache = new TimestampParseCache();
                if (dayStr.Length == 10 && TryMakeDateKey10(Encoding.UTF8.GetBytes(dayStr), out long seedDk))
                    parseCache.SeedDateKey(seedDk, dayTicks);

                while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                {
                    rowsStepped++;
                    var processName = interner.InternProcess(raw.sqlite3_column_blob(stmt, 1), out var normalized, out bool isIdle, out int normId);
                    bool reportable = normalized != null;
                    if (!reportable && !needKey) continue;

                    var startSpan = raw.sqlite3_column_blob(stmt, 3);
                    ParseTimestampUtf8(startSpan, ref parseCache, out var dbStartTime, out var capturedStart,
                        out long startWallTicks, out int startOffsetKey, out var rawStart,
                        needRawText: needKey, computeLocalTime: true);

                    var endSpan = raw.sqlite3_column_blob(stmt, 4);
                    ParseTimestampUtf8(endSpan, ref parseCache, out var dbEndTime, out var capturedEnd,
                        out _, out _, out var rawEnd, needRawText: needKey, computeLocalTime: true);

                    (DateTimeOffset Start, DateTimeOffset End)? captured = capturedStart.HasValue && capturedEnd.HasValue
                        ? (capturedStart.Value, capturedEnd.Value)
                        : null;

                    bool hasPositive = captured is { } ci
                        ? ci.End > ci.Start
                        : dbEndTime > dbStartTime;

                    if (needKey)
                    {
                        var rowKey = new StoredUsageSliceKey(
                            dayStr,
                            processName,
                            rawStart ?? Encoding.UTF8.GetString(startSpan),
                            rawEnd ?? Encoding.UTF8.GetString(endSpan));
                        if (pendingMap != null && pendingMap.TryGetValue(rowKey, out int pIdx))
                            pendingMatched![pIdx] = true;
                        if (checkFinalized && rowKey == finalizedKey!.Value &&
                            (hasPositive || !requirePositiveForLiveRep))
                        {
                            live!.MarkRepresented();
                            if (reportable && hasPositive)
                                liveRepresentedOnChart = true;
                        }
                        evidence?.Observe(rowKey, pending: false);
                    }

                    if (!reportable) continue;

                    double durationMs = raw.sqlite3_column_double(stmt, 5);
                    var duration = ComputeVisitDuration(durationMs, VisitSpan(captured, dbStartTime, dbEndTime));
                    long durationTicks = duration.Ticks;
                    if (durationTicks <= 0) continue;

                    _dayScratch.AddAppFast(
                        stmt, ref interner, hasPositive, normId, normalized!, processName,
                        startWallTicks, startOffsetKey, rawStart, startSpan, durationTicks, isIdle,
                        dbStartTime.Ticks, dbEndTime.Ticks);

                    if (!hasPositive) continue;

                    if (isIdle)
                    {
                        dayIdleTicks += durationTicks;
                    }
                    else
                    {
                        dayActiveTicks += durationTicks;
                        dayHasActive = true;
                        if (captured is { } cap)
                        {
                            dailyAcc.AddCaptured(cap.Start.UtcTicks, cap.End.UtcTicks, durationTicks);
                            if (hourlyZone != null) hourlyAcc.AddCaptured(cap.Start, cap.End);
                        }
                        else
                        {
                            dailyAcc.AddWall(dbStartTime.Ticks, dbEndTime.Ticks, durationTicks);
                            if (hourlyZone != null) hourlyAcc.AddWall(dbStartTime.Ticks, dbEndTime.Ticks);
                        }
                    }
                }

                if (rc != raw.SQLITE_DONE) ThrowSqliteError(db, rc);

                if (pendingForDay != null)
                {
                    for (int i = 0; i < pendingForDay.Count; i++)
                    {
                        if (pendingMatched![i]) continue;
                        var slice = pendingForDay[i];
                        var key = slice.StorageKey;
                        var normalized = GetNormalizedReportableLocked(key.Process);
                        bool reportable = normalized != null;
                        bool hasPositive = slice.EndTime > slice.StartTime;

                        evidence?.Observe(key, pending: true);
                        if (checkFinalized && key == finalizedKey!.Value &&
                            (hasPositive || !requirePositiveForLiveRep))
                        {
                            live!.MarkRepresented();
                            if (reportable && hasPositive)
                                liveRepresentedOnChart = true;
                        }
                        if (!reportable) continue;

                        var duration = ComputeVisitDuration(slice.Duration.TotalMilliseconds, slice.EndTime - slice.StartTime);
                        long durationTicks = duration.Ticks;
                        if (durationTicks <= 0) continue;

                        var dbStartTime = slice.StartTime.LocalDateTime;
                        var dbEndTime = slice.EndTime.LocalDateTime;
                        bool isIdle = string.Equals(key.Process, AppUsageRecord.IdleProcessName, StringComparison.OrdinalIgnoreCase);

                        var offset = slice.StartTime.Offset;
                        int offSign = offset < TimeSpan.Zero ? '-' : '+';
                        var absOff = offset < TimeSpan.Zero ? -offset : offset;
                        int offKey = (offSign << 16) | (absOff.Hours << 8) | absOff.Minutes;

                        var sortKey = new RowSortKey
                        {
                            WallTicks = slice.StartTime.DateTime.Ticks,
                            RawStartTime = key.Start,
                            OffsetSortKey = offKey,
                            ProcessName = key.Process,
                            Id = -1
                        };

                        _dayScratch.AddAppDirect(
                            hasPositive, interner.GetOrAddNormId(normalized!), normalized!, key.Process, slice.ApplicationName, in sortKey,
                            durationTicks, isIdle, dbStartTime.Ticks, dbEndTime.Ticks,
                            pendingKey: evidence != null ? key : null);

                        if (!hasPositive) continue;

                        if (isIdle)
                        {
                            dayIdleTicks += durationTicks;
                        }
                        else
                        {
                            dayActiveTicks += durationTicks;
                            dayHasActive = true;
                            dailyAcc.AddCaptured(slice.StartTime.UtcTicks, slice.EndTime.UtcTicks, durationTicks);
                            if (hourlyZone != null) hourlyAcc.AddCaptured(slice.StartTime, slice.EndTime);
                        }
                    }
                }

                if (foldLiveRecord != null)
                {
                    var liveNorm = GetNormalizedReportableLocked(foldLiveRecord.ProcessName)!;
                    long liveTicks = foldLiveRecord.Duration.Ticks;
                    bool liveIdle = foldLiveRecord.IsIdle;
                    var liveSortKey = new RowSortKey
                    {
                        WallTicks = long.MaxValue,
                        ProcessName = foldLiveRecord.ProcessName,
                        Id = int.MaxValue
                    };
                    _dayScratch.AddAppDirect(
                        true, interner.GetOrAddNormId(liveNorm), liveNorm,
                        foldLiveRecord.ProcessName, foldLiveRecord.ApplicationName, in liveSortKey,
                        liveTicks, liveIdle, foldLiveRecord.StartTime.Ticks, foldLiveEnd.Ticks);

                    if (liveIdle)
                    {
                        dayIdleTicks += liveTicks;
                    }
                    else
                    {
                        dayActiveTicks += liveTicks;
                        dayHasActive = true;
                        if (foldLiveRecord.CapturedInterval is { } lcap)
                        {
                            dailyAcc.AddCaptured(lcap.Start.UtcTicks, lcap.End.UtcTicks, liveTicks);
                            if (hourlyZone != null) hourlyAcc.AddCaptured(lcap.Start, lcap.End);
                        }
                        else
                        {
                            dailyAcc.AddWall(foldLiveRecord.StartTime.Ticks, foldLiveEnd.Ticks, liveTicks);
                            if (hourlyZone != null) hourlyAcc.AddWall(foldLiveRecord.StartTime.Ticks, foldLiveEnd.Ticks);
                        }
                    }
                }

                // Collect pending keys for detail rows if evidence is tracking them.
                if (evidence != null)
                {
                    CollectPendingKeys(_dayScratch.PosApps, ref pendingKeysByProcess);
                    if (_dayScratch.NonPosApps != null)
                        CollectPendingKeys(_dayScratch.NonPosApps, ref pendingKeysByProcess);
                }

                var (capTicks, wallTicks) = dailyAcc.CompleteDay();
                var summary = _dayScratch.BuildSummary(
                    dayActiveTicks, dayIdleTicks, dayHasActive, capTicks, wallTicks, hasDetailTimestamps: true);
                if (hourlyZone != null)
                {
                    var hours = hourlyAcc.Finish(out var hasSlot);
                    if (ReferenceEquals(summary, FinalizedDaySummary.Empty))
                    {
                        summary = new FinalizedDaySummary([], 0, 0, false, 0, 0, null, hasDetailTimestamps: true)
                        {
                            HourlyZone = hourlyZone,
                            HourlyHours = hours,
                            HasHourlySlot = hasSlot
                        };
                    }
                    else
                    {
                        summary.HourlyZone = hourlyZone;
                        summary.HourlyHours = hours;
                        summary.HasHourlySlot = hasSlot;
                    }
                }

                if (cacheResult)
                    CacheDayLocked(dayTicks, summary);

                return summary;
            }
            catch (Exception ex) when (ex is SqliteException or IOException)
            {
                failed = true;
                CloseReadConnectionLocked();
                throw;
            }
            finally
            {
                if (hourlyZone != null) hourlyAcc.Dispose();
                _dayScratch.Clear();
                if (!failed)
                {
                    ResetStatement(stmt);
                    ShrinkMemoryIfLargeScanLocked(rowsStepped);
                }
            }

            static void CollectPendingKeys(List<DayAppAcc> list, ref Dictionary<string, List<StoredUsageSliceKey>>? map)
            {
                var span = CollectionsMarshal.AsSpan(list);
                for (int i = 0; i < span.Length; i++)
                {
                    if (span[i].PendingKeys is not { Count: > 0 } keys) continue;
                    map ??= new Dictionary<string, List<StoredUsageSliceKey>>(StringComparer.OrdinalIgnoreCase);
                    if (!map.TryGetValue(span[i].NormalizedProcess, out var target))
                        map[span[i].NormalizedProcess] = target = [];
                    target.AddRange(keys);
                }
            }
        }

        internal DashboardReport? GetRangeReportWithLive(
            DateTime start,
            DateTime end,
            UsageReportSnapshot snapshot,
            DateTime now)
        {
            if (!IsDatabaseInitialized()) return null;

            DateTime startDay = start.Date;
            DateTime endDay = end.Date;
            long startTicks = startDay.Ticks;
            long endTicks = endDay.Ticks;
            if (endTicks < startTicks)
            {
                var emptyUsage = new DashboardUsage([], TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
                return new DashboardReport(emptyUsage, [], default, dailyHours: []);
            }

            int daysToShow = (int)((endTicks - startTicks) / TimeSpan.TicksPerDay) + 1;
            long nowDayTicks = now.Date.Ticks;
            long maxDayTicks = Math.Min(endTicks, nowDayTicks);
            long maxTotalTicks = (long)daysToShow * TimeSpan.TicksPerDay;
            var dailyHours = new double[daysToShow];

            // Collect volatile days (today, pending dates, finalized live date, unrepresented live date, evidence dates).
            HashSet<long>? volatileDays = null;
            if (nowDayTicks >= startTicks && nowDayTicks <= endTicks)
                (volatileDays ??= []).Add(nowDayTicks);

            if (snapshot.Pending is { Length: > 0 })
            {
                foreach (var slice in snapshot.Pending)
                {
                    long t = slice.Date.Date.Ticks;
                    if (t >= startTicks && t <= endTicks)
                        (volatileDays ??= []).Add(t);
                }
            }

            if (snapshot.Live?.FinalizedKey is { } fk &&
                DateTime.TryParseExact(fk.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fkDate))
            {
                long t = fkDate.Ticks;
                if (t >= startTicks && t <= endTicks)
                    (volatileDays ??= []).Add(t);
            }

            AppUsageRecord? liveCandidate = snapshot.Live?.UnrepresentedRecord;
            long liveDayTicks = long.MinValue;
            if (liveCandidate != null)
            {
                var rawDay = liveCandidate.Date == default ? liveCandidate.StartTime : liveCandidate.Date;
                liveDayTicks = rawDay.Date.Ticks;
                if (liveDayTicks >= startTicks && liveDayTicks <= maxDayTicks)
                    (volatileDays ??= []).Add(liveDayTicks);
            }

            bool hasEvidenceKeys = snapshot.Evidence is { } ev && (ev.HasShown || ev.HasMissing);
            if (hasEvidenceKeys)
            {
                for (long d = startTicks; d <= endTicks; d += TimeSpan.TicksPerDay)
                {
                    if (snapshot.Evidence!.NeedsDate(StoredUsageSliceKey.FormatDay(new DateTime(d))))
                        (volatileDays ??= []).Add(d);
                }
            }

            var daySummaries = new FinalizedDaySummary[daysToShow];
            List<StoredUsageSliceKey>? pendingReportKeys = null;
            int normCount;
            bool liveFolded = false;

            lock (_readLock)
            {
                sqlite3 db;
                try
                {
                    db = EnsureReadConnectionLocked();
                }
                catch (Exception ex) when (ex is SqliteException or IOException)
                {
                    CloseReadConnectionLocked();
                    throw;
                }

                // 1. Read cached non-volatile days directly into daySummaries and stream uncached runs directly into daySummaries.
                long runStart = long.MinValue;
                for (long d = startTicks; d <= maxDayTicks; d += TimeSpan.TicksPerDay)
                {
                    int idx = (int)((d - startTicks) / TimeSpan.TicksPerDay);
                    bool isVolatile = volatileDays != null && volatileDays.Contains(d);
                    if (!isVolatile)
                    {
                        if (TryGetCachedDayLocked(d, out var cached))
                        {
                            if (runStart != long.MinValue)
                            {
                                StreamFinalizedRangeLocked(db, new DateTime(runStart), new DateTime(d - TimeSpan.TicksPerDay), daySummaries, startTicks);
                                runStart = long.MinValue;
                            }
                            daySummaries[idx] = cached;
                        }
                        else if (runStart == long.MinValue)
                        {
                            runStart = d;
                        }
                    }
                    else if (runStart != long.MinValue)
                    {
                        StreamFinalizedRangeLocked(db, new DateTime(runStart), new DateTime(d - TimeSpan.TicksPerDay), daySummaries, startTicks);
                        runStart = long.MinValue;
                    }
                }
                if (runStart != long.MinValue)
                    StreamFinalizedRangeLocked(db, new DateTime(runStart), new DateTime(maxDayTicks), daySummaries, startTicks);

                // 2. Stream volatile days (including any beyond maxDayTicks for evidence/live observation).
                if (volatileDays != null)
                {
                    for (long d = startTicks; d <= endTicks; d += TimeSpan.TicksPerDay)
                    {
                        if (!volatileDays.Contains(d)) continue;
                        int idx = (int)((d - startTicks) / TimeSpan.TicksPerDay);
                        var summary = StreamSingleDayLocked(
                            db, new DateTime(d), snapshot.Pending, snapshot.Live, snapshot.Evidence,
                            hourlyZone: null, requirePositiveForLiveRep: true, cacheResult: false,
                            out _, out var dayPendingKeys);
                        if (d <= maxDayTicks)
                        {
                            daySummaries[idx] = summary;
                            if (dayPendingKeys != null)
                            {
                                pendingReportKeys ??= [];
                                foreach (var list in dayPendingKeys.Values)
                                    pendingReportKeys.AddRange(list);
                            }
                        }
                    }
                }

                // 3. If live visit is still unrepresented after checking all volatile days, fold it into its day.
                AppUsageRecord? unrepresentedLive = snapshot.Live?.UnrepresentedRecord;
                if (unrepresentedLive != null && liveDayTicks >= startTicks && liveDayTicks <= maxDayTicks)
                {
                    var liveDur = unrepresentedLive.Duration;
                    bool eligibleLive =
                        !(unrepresentedLive.EndTime == null && liveDur < DashboardUsage.ShortestListedVisit) &&
                        GetNormalizedReportableLocked(unrepresentedLive.ProcessName) != null &&
                        !(unrepresentedLive.Id != 0 && unrepresentedLive.IsFocused) &&
                        liveDur.Ticks > 0;
                    if (eligibleLive)
                    {
                        DateTime effectiveEnd = unrepresentedLive.EndTime ?? (unrepresentedLive.StartTime + liveDur);
                        bool hasPos = unrepresentedLive.CapturedInterval is { } lci
                            ? lci.End > lci.Start
                            : effectiveEnd > unrepresentedLive.StartTime;
                        if (hasPos)
                        {
                            // Re-stream live day with live interval included in daily accumulator so overlapping intervals merge exactly.
                            int liveIdx = (int)((liveDayTicks - startTicks) / TimeSpan.TicksPerDay);
                            daySummaries[liveIdx] = StreamSingleDayLocked(
                                db, new DateTime(liveDayTicks), snapshot.Pending, live: null, evidence: null,
                                hourlyZone: null, requirePositiveForLiveRep: true, cacheResult: false,
                                out _, out _, foldLiveRecord: unrepresentedLive, foldLiveEnd: effectiveEnd);
                            liveFolded = true;
                        }
                    }
                }

                normCount = _sharedInterner.NormCount;
            }

            // 4. Fold per-day summaries into DashboardUsage, ListedApps, MostUsed, and DailyHours using flat NormId indexing.
            long totalTicks = 0;
            long idleTotalTicks = 0;
            int activeDayCount = 0;
            var apps = new List<RangeAppAcc>(Math.Clamp(normCount, 16, 64));
            int[]? pooledMap = normCount > 256 ? ArrayPool<int>.Shared.Rent(normCount) : null;
            Span<int> normToApp = pooledMap != null
                ? pooledMap.AsSpan(0, normCount)
                : (normCount > 0 ? stackalloc int[normCount] : default);
            normToApp.Fill(-1);
            Dictionary<string, int>? fallbackAppIndex = null;

            try
            {
                for (int i = 0; i < daysToShow; i++)
                {
                    var day = daySummaries[i];
                    if (day == null || ReferenceEquals(day, FinalizedDaySummary.Empty)) continue;

                    if (day.HasActiveUsage)
                    {
                        activeDayCount++;
                        long nextTotal = totalTicks + day.ActiveTicks;
                        totalTicks = nextTotal < maxTotalTicks ? nextTotal : maxTotalTicks;
                    }
                    idleTotalTicks += day.IdleTicks;

                    long chartTicks = day.DailyCapturedTicks + day.DailyWallTicks;
                    if (chartTicks > 0)
                        dailyHours[i] = Math.Min(24.0, chartTicks / (double)TimeSpan.TicksPerHour);

                    var dayApps = day.Apps;
                    for (int j = 0; j < dayApps.Length; j++)
                    {
                        ref readonly var a = ref dayApps[j];
                        int idx;
                        if ((uint)a.NormId < (uint)normToApp.Length)
                        {
                            idx = normToApp[a.NormId];
                            if (idx < 0)
                            {
                                idx = apps.Count;
                                normToApp[a.NormId] = idx;
                                apps.Add(new RangeAppAcc
                                {
                                    NormalizedProcess = a.NormalizedProcess,
                                    FirstRawProcess = a.FirstRawProcess,
                                    FirstAppName = a.FirstAppName,
                                    ActiveTicks = a.ActiveTicks,
                                    IdleTicks = a.IdleTicks
                                });
                                continue;
                            }
                        }
                        else
                        {
                            fallbackAppIndex ??= new Dictionary<string, int>(16, StringComparer.OrdinalIgnoreCase);
                            if (!fallbackAppIndex.TryGetValue(a.NormalizedProcess, out idx))
                            {
                                idx = apps.Count;
                                fallbackAppIndex[a.NormalizedProcess] = idx;
                                apps.Add(new RangeAppAcc
                                {
                                    NormalizedProcess = a.NormalizedProcess,
                                    FirstRawProcess = a.FirstRawProcess,
                                    FirstAppName = a.FirstAppName,
                                    ActiveTicks = a.ActiveTicks,
                                    IdleTicks = a.IdleTicks
                                });
                                continue;
                            }
                        }

                        ref var acc = ref CollectionsMarshal.AsSpan(apps)[idx];
                        acc.ActiveTicks += a.ActiveTicks;
                        acc.IdleTicks += a.IdleTicks;
                    }
                }

                // Propagate live WindowHandle / ProcessId onto the winning app entry only when live visit was actually folded.
                if (liveFolded &&
                    snapshot.Live?.UnrepresentedRecord is { WindowHandle: var wh } liveRec &&
                    wh != IntPtr.Zero &&
                    DashboardUsage.GetReportableProcessName(liveRec.ProcessName) is { } liveNorm)
                {
                    var appSpan = CollectionsMarshal.AsSpan(apps);
                    for (int i = 0; i < appSpan.Length; i++)
                    {
                        if (string.Equals(appSpan[i].NormalizedProcess, liveNorm, StringComparison.OrdinalIgnoreCase))
                        {
                            appSpan[i].FirstRawProcess = liveRec.ProcessName;
                            appSpan[i].FirstAppName = liveRec.ApplicationName;
                            appSpan[i].WindowHandle = wh;
                            appSpan[i].ProcessId = liveRec.ProcessId;
                            appSpan[i].WindowTitle = liveRec.WindowTitle;
                            break;
                        }
                    }
                }
            }
            finally
            {
                if (pooledMap != null)
                    ArrayPool<int>.Shared.Return(pooledMap);
            }

            var (listedApps, mostUsed) = BuildRankedAppOutputs(apps, startDay);
            var usage = new DashboardUsage(
                [],
                TimeSpan.FromTicks(totalTicks),
                TimeSpan.FromTicks(totalTicks / Math.Max(1, activeDayCount)),
                TimeSpan.FromTicks(idleTotalTicks));
            return new DashboardReport(
                usage, listedApps, mostUsed,
                dailyHours: dailyHours, pendingReportKeys: pendingReportKeys);
        }

        internal DashboardReport? GetDailyReportWithLive(
            DateTime date,
            UsageReportSnapshot snapshot,
            DateTime now,
            TimeZoneInfo? chartZone = null,
            bool requireHistory = false,
            bool onlyListIfMissing = false,
            bool includeHourly = true)
        {
            var zone = includeHourly ? (chartZone ?? TimeZoneInfo.Local) : null;
            DateTime day = date.Date;
            long dayTicks = day.Ticks;
            long nowDayTicks = now.Date.Ticks;
            var open = snapshot.Live?.UnrepresentedRecord;

            if (!IsDatabaseInitialized())
            {
                if (requireHistory) throw new InvalidOperationException("History storage is unavailable.");
                return BuildDailyReportFromLiveOnly(day, snapshot, nowDayTicks, zone, onlyListIfMissing);
            }

            string dayStr = StoredUsageSliceKey.FormatDay(day);
            bool hasPendingForDay = false;
            if (snapshot.Pending is { Length: > 0 })
            {
                foreach (var slice in snapshot.Pending)
                {
                    if (string.Equals(slice.StorageKey.Date, dayStr, StringComparison.Ordinal))
                    {
                        hasPendingForDay = true;
                        break;
                    }
                }
            }

            bool hasFinalizedLive = snapshot.Live?.FinalizedKey is { } fk && string.Equals(fk.Date, dayStr, StringComparison.Ordinal);
            bool hasEvidence = snapshot.Evidence is { } ev && (ev.HasShown || ev.HasMissing);
            bool isFinalizedCacheEligible = dayTicks < nowDayTicks && !hasPendingForDay && !hasFinalizedLive && open == null && !hasEvidence;

            FinalizedDaySummary baseSummary;
            FinalizedDaySummary summary;
            bool representedOnChart = false;
            bool liveFolded = false;
            Dictionary<string, List<StoredUsageSliceKey>>? pendingKeysByProcess = null;

            lock (_readLock)
            {
                sqlite3 db;
                try
                {
                    db = EnsureReadConnectionLocked();
                }
                catch (Exception ex) when (ex is SqliteException or IOException)
                {
                    CloseReadConnectionLocked();
                    throw;
                }

                if (isFinalizedCacheEligible &&
                    TryGetCachedDayLocked(dayTicks, out var cached) &&
                    cached.HasDetailTimestamps &&
                    (!includeHourly || (cached.HourlyHours != null && ReferenceEquals(cached.HourlyZone, zone))))
                {
                    baseSummary = summary = cached;
                }
                else
                {
                    baseSummary = summary = StreamSingleDayLocked(
                        db, day, snapshot.Pending, snapshot.Live, snapshot.Evidence,
                        hourlyZone: zone, requirePositiveForLiveRep: false, cacheResult: isFinalizedCacheEligible,
                        out representedOnChart, out pendingKeysByProcess);

                    // If unrepresented live contributes to daily totals or hourly chart, re-stream with live interval included.
                    open = snapshot.Live?.UnrepresentedRecord;
                    if (!representedOnChart && open != null)
                    {
                        var liveDur = open.Duration;
                        bool eligibleLive =
                            !(open.EndTime == null && liveDur < DashboardUsage.ShortestListedVisit) &&
                            GetNormalizedReportableLocked(open.ProcessName) != null &&
                            !(open.Id != 0 && open.IsFocused) &&
                            liveDur.Ticks > 0;
                        if (eligibleLive)
                        {
                            DateTime effectiveEnd = open.EndTime ?? (open.StartTime + liveDur);
                            var liveDay = open.Date == default ? open.StartTime.Date : open.Date.Date;
                            bool hasPos = open.CapturedInterval is { } lci
                                ? lci.End > lci.Start
                                : effectiveEnd > open.StartTime;
                            if (hasPos && liveDay.Ticks == dayTicks && dayTicks <= nowDayTicks)
                            {
                                summary = StreamSingleDayLocked(
                                    db, day, snapshot.Pending, live: null, evidence: null,
                                    hourlyZone: zone, requirePositiveForLiveRep: false, cacheResult: false,
                                    out _, out _, foldLiveRecord: open, foldLiveEnd: effectiveEnd);
                                liveFolded = true;
                            }
                        }
                    }
                }
            }

            bool includeInTotals = dayTicks <= nowDayTicks;
            long totalTicks = includeInTotals ? Math.Min(summary.ActiveTicks, TimeSpan.TicksPerDay) : 0;
            long idleTicks = includeInTotals ? summary.IdleTicks : 0;
            var usage = new DashboardUsage(
                [],
                TimeSpan.FromTicks(totalTicks),
                TimeSpan.FromTicks(totalTicks),
                TimeSpan.FromTicks(idleTicks));

            var apps = new List<RangeAppAcc>(summary.Apps.Length + 1);
            var appIndex = new Dictionary<string, int>(summary.Apps.Length + 1, StringComparer.OrdinalIgnoreCase);
            if (includeInTotals)
            {
                for (int i = 0; i < summary.Apps.Length; i++)
                {
                    ref readonly var a = ref summary.Apps[i];
                    appIndex[a.NormalizedProcess] = apps.Count;
                    apps.Add(new RangeAppAcc
                    {
                        NormalizedProcess = a.NormalizedProcess,
                        FirstRawProcess = a.FirstRawProcess,
                        FirstAppName = a.FirstAppName,
                        ActiveTicks = a.ActiveTicks,
                        IdleTicks = a.IdleTicks
                    });
                }
                if (liveFolded &&
                    open is { WindowHandle: var wh } && wh != IntPtr.Zero &&
                    DashboardUsage.GetReportableProcessName(open.ProcessName) is { } liveNorm &&
                    appIndex.TryGetValue(liveNorm, out int idx))
                {
                    ref var acc = ref CollectionsMarshal.AsSpan(apps)[idx];
                    acc.FirstRawProcess = open.ProcessName;
                    acc.FirstAppName = open.ApplicationName;
                    acc.WindowHandle = wh;
                    acc.ProcessId = open.ProcessId;
                    acc.WindowTitle = open.WindowTitle;
                }
            }

            var (listedApps, mostUsed) = BuildRankedAppOutputs(apps, day);

            List<AppUsageRecord>? detailRows = null;
            if (!onlyListIfMissing || snapshot.Evidence?.HasMissing == true)
            {
                detailRows = BuildDetailRowsFromSummary(
                    day, baseSummary, snapshot.Live?.UnrepresentedRecord, snapshot.Evidence, pendingKeysByProcess);
            }

            double[]? hourlyHours = null;
            bool[]? hasHourlySlot = null;
            if (includeHourly)
            {
                hourlyHours = includeInTotals && summary.HourlyHours != null
                    ? (double[])summary.HourlyHours.Clone()
                    : new double[48];
                hasHourlySlot = includeInTotals && summary.HasHourlySlot != null
                    ? (bool[])summary.HasHourlySlot.Clone()
                    : new bool[48];
            }

            return new DashboardReport(
                usage, listedApps, mostUsed,
                hourlyHours: hourlyHours, hasHourlySlot: hasHourlySlot, detailRows: detailRows);
        }

        private static DashboardReport BuildDailyReportFromLiveOnly(
            DateTime day, UsageReportSnapshot snapshot, long nowDayTicks, TimeZoneInfo? zone, bool onlyListIfMissing)
        {
            var open = snapshot.Live?.UnrepresentedRecord;
            long activeTicks = 0;
            long idleTicks = 0;
            var apps = new List<RangeAppAcc>(1);
            double[]? hourlyHours = zone != null ? new double[48] : null;
            bool[]? hasHourlySlot = zone != null ? new bool[48] : null;
            List<AppUsageRecord>? detailRows = null;

            if (open != null)
            {
                var dur = open.Duration;
                var normalized = DashboardUsage.GetReportableProcessName(open.ProcessName);
                var effectiveEnd = open.EndTime ?? (open.StartTime + dur);
                var rawDay = open.Date == default ? open.StartTime.Date : open.Date.Date;
                bool hasPos = open.CapturedInterval is { } ci ? ci.End > ci.Start : effectiveEnd > open.StartTime;
                if (normalized != null && dur.Ticks > 0 && hasPos &&
                    !(open.EndTime == null && dur < DashboardUsage.ShortestListedVisit) &&
                    !(open.Id != 0 && open.IsFocused) &&
                    rawDay.Ticks == day.Ticks && day.Ticks <= nowDayTicks)
                {
                    if (open.IsIdle) idleTicks = dur.Ticks;
                    else
                    {
                        activeTicks = Math.Min(dur.Ticks, TimeSpan.TicksPerDay);
                        if (zone != null)
                        {
                            using var acc = new UsageIntervalEngine.HourlyIntervalAccumulator(zone);
                            if (open.CapturedInterval is { } cap) acc.AddCaptured(cap.Start, cap.End);
                            else acc.AddWall(open.StartTime.Ticks, effectiveEnd.Ticks);
                            hourlyHours = acc.Finish(out hasHourlySlot);
                        }
                    }
                    apps.Add(new RangeAppAcc
                    {
                        NormalizedProcess = normalized,
                        FirstRawProcess = open.ProcessName,
                        FirstAppName = open.ApplicationName,
                        ActiveTicks = open.IsIdle ? 0 : dur.Ticks,
                        IdleTicks = open.IsIdle ? dur.Ticks : 0,
                        WindowHandle = open.WindowHandle,
                        ProcessId = open.ProcessId,
                        WindowTitle = open.WindowTitle
                    });
                }

                if (!onlyListIfMissing || snapshot.Evidence?.HasMissing == true)
                {
                    detailRows = BuildDetailRowsFromSummary(
                        day, FinalizedDaySummary.Empty, open, snapshot.Evidence, null);
                }
            }
            else if (!onlyListIfMissing || snapshot.Evidence?.HasMissing == true)
            {
                detailRows = [];
            }

            var (listedApps, mostUsed) = BuildRankedAppOutputs(apps, day);
            var usage = new DashboardUsage([], TimeSpan.FromTicks(activeTicks), TimeSpan.FromTicks(activeTicks), TimeSpan.FromTicks(idleTicks));
            return new DashboardReport(usage, listedApps, mostUsed, hourlyHours: hourlyHours, hasHourlySlot: hasHourlySlot, detailRows: detailRows);
        }

        private static ((string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] Listed, (string ProcessName, AppUsageRecord Record, TimeSpan Duration) MostUsed)
            BuildRankedAppOutputs(List<RangeAppAcc> apps, DateTime date)
        {
            if (apps.Count == 0)
                return ([], default);

            long minListedTicks = DashboardUsage.ShortestListedVisit.Ticks;
            var span = CollectionsMarshal.AsSpan(apps);
            int listedCount = 0;
            int mostUsedIdx = -1;
            long mostUsedTicks = 0;

            for (int i = 0; i < span.Length; i++)
            {
                ref readonly var a = ref span[i];
                long combined = a.ActiveTicks + a.IdleTicks;
                if (combined >= minListedTicks) listedCount++;

                if (a.ActiveTicks > 0 &&
                    (mostUsedIdx < 0 ||
                     a.ActiveTicks > mostUsedTicks ||
                     (a.ActiveTicks == mostUsedTicks &&
                      StringComparer.OrdinalIgnoreCase.Compare(a.NormalizedProcess, span[mostUsedIdx].NormalizedProcess) < 0)))
                {
                    mostUsedIdx = i;
                    mostUsedTicks = a.ActiveTicks;
                }
            }

            (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] listed;
            if (listedCount == 0)
            {
                listed = [];
            }
            else
            {
                listed = new (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[listedCount];
                int dest = 0;
                for (int i = 0; i < span.Length; i++)
                {
                    ref readonly var a = ref span[i];
                    long combined = a.ActiveTicks + a.IdleTicks;
                    if (combined < minListedTicks) continue;
                    listed[dest++] = (a.NormalizedProcess, CreateSummaryRecord(in a, date, combined), TimeSpan.FromTicks(combined));
                }

                Array.Sort(listed, static (a, b) =>
                {
                    int cmp = b.Duration.CompareTo(a.Duration);
                    return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName, b.ProcessName);
                });
            }

            (string ProcessName, AppUsageRecord Record, TimeSpan Duration) mostUsed = default;
            if (mostUsedIdx >= 0)
            {
                ref readonly var best = ref span[mostUsedIdx];
                mostUsed = (best.NormalizedProcess, CreateSummaryRecord(in best, date, best.ActiveTicks), TimeSpan.FromTicks(best.ActiveTicks));
            }

            return (listed, mostUsed);

            static AppUsageRecord CreateSummaryRecord(in RangeAppAcc a, DateTime date, long ticks) => new()
            {
                ProcessName = a.FirstRawProcess,
                ApplicationName = a.FirstAppName,
                Date = date,
                WindowHandle = a.WindowHandle,
                ProcessId = a.ProcessId,
                WindowTitle = a.WindowTitle ?? string.Empty,
                IsAggregate = true,
                _accumulatedDuration = TimeSpan.FromTicks(ticks)
            };
        }

        private static List<AppUsageRecord> BuildDetailRowsFromSummary(
            DateTime date,
            FinalizedDaySummary summary,
            AppUsageRecord? unrepresentedLive,
            UsageReportEvidence? evidence,
            Dictionary<string, List<StoredUsageSliceKey>>? pendingKeysByProcess)
        {
            var aggregated = new Dictionary<string, AppUsageRecord>(
                summary.Apps.Length + (summary.NonPositiveApps?.Length ?? 0) + 1,
                StringComparer.OrdinalIgnoreCase);

            Fold(summary.Apps);
            if (summary.NonPositiveApps != null) Fold(summary.NonPositiveApps);

            if (unrepresentedLive != null && DashboardUsage.IsListed(unrepresentedLive))
            {
                if (DashboardUsage.GetReportableProcessName(unrepresentedLive.ProcessName) is { } normalizedLive)
                {
                    var app = MergeGroupedRecord(
                        aggregated, normalizedLive, unrepresentedLive.ApplicationName,
                        unrepresentedLive.Date != default ? unrepresentedLive.Date : date,
                        unrepresentedLive.StartTime, unrepresentedLive.EndTime,
                        unrepresentedLive.Duration, unrepresentedLive.PendingReportKeys);
                    if (unrepresentedLive.WindowHandle != IntPtr.Zero)
                    {
                        app.WindowHandle = unrepresentedLive.WindowHandle;
                        app.ProcessId = unrepresentedLive.ProcessId;
                    }
                    if (!string.IsNullOrEmpty(unrepresentedLive.WindowTitle)) app.WindowTitle = unrepresentedLive.WindowTitle;
                }

                if (evidence != null)
                    evidence.ListedOpenVisit = (ApplicationNameNormalizer.NormalizeProcessName(unrepresentedLive.ProcessName), unrepresentedLive.StartTime);
            }

            var result = new List<AppUsageRecord>(aggregated.Count);
            foreach (var app in aggregated.Values)
            {
                if (app.Duration >= DashboardUsage.ShortestListedVisit)
                    result.Add(app);
            }

            result.Sort(static (a, b) =>
            {
                int cmp = b.Duration.CompareTo(a.Duration);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName, b.ProcessName);
            });
            return result;

            void Fold(AppDaySummary[] items)
            {
                for (int i = 0; i < items.Length; i++)
                {
                    ref readonly var a = ref items[i];
                    long ticks = a.ActiveTicks + a.IdleTicks;
                    if (ticks <= 0) continue;
                    List<StoredUsageSliceKey>? pKeys = null;
                    if (pendingKeysByProcess != null && pendingKeysByProcess.TryGetValue(a.NormalizedProcess, out var found))
                    {
                        pKeys = found;
                        pendingKeysByProcess.Remove(a.NormalizedProcess);
                    }
                    MergeGroupedRecord(
                        aggregated, a.NormalizedProcess, a.FirstAppName, date,
                        new DateTime(a.MinStartTicks), new DateTime(a.MaxEndTicks),
                        TimeSpan.FromTicks(ticks), pKeys);
                }
            }
        }

        internal List<AppUsageRecord>? GetDetailRecordsWithLive(DateTime date, UsageReportSnapshot snapshot,
            List<AppUsageRecord>? hourlyRecords = null, bool requireHistory = false, bool onlyListIfMissing = false)
        {
            if (hourlyRecords == null)
            {
                var report = GetDailyReportWithLive(
                    date, snapshot, DateTime.Now, chartZone: null,
                    requireHistory: requireHistory, onlyListIfMissing: onlyListIfMissing, includeHourly: false);
                return report?.DetailRows;
            }

            var open = snapshot.Live?.UnrepresentedRecord;
            var rows = ReadRawRecordsForDateRange(
                date, date, out bool representedOnChart,
                snapshot.Pending, snapshot.Live, snapshot.Evidence,
                filterReportable: true,
                requirePositiveInterval: false);
            if (rows == null)
            {
                if (requireHistory) throw new InvalidOperationException("History storage is unavailable.");
                rows = [];
            }

            if (hourlyRecords != null)
            {
                foreach (var row in rows)
                {
                    if (row.HasPositiveInterval)
                        hourlyRecords.Add(row);
                }
            }

            if (onlyListIfMissing && snapshot.Evidence?.HasMissing != true)
            {
                if (hourlyRecords != null && !representedOnChart && open != null)
                    AddHourlyLiveRecord(hourlyRecords, open);
                return null;
            }

            var aggregated = new Dictionary<string, AppUsageRecord>(StringComparer.OrdinalIgnoreCase);
            var normalizedCache = new Dictionary<string, string>(32, StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (row.Duration <= TimeSpan.Zero) continue;
                if (!normalizedCache.TryGetValue(row.ProcessName, out var normalized))
                    normalizedCache[row.ProcessName] = normalized = ApplicationNameNormalizer.NormalizeProcessName(row.ProcessName);
                MergeGroupedRecord(aggregated, normalized, row.ApplicationName, date, row.StartTime, row.EndTime, row.Duration, row.PendingReportKeys);
            }

            if (snapshot.Live?.UnrepresentedRecord is { } live && DashboardUsage.IsListed(live))
            {
                if (DashboardUsage.GetReportableProcessName(live.ProcessName) is { } normalizedLive)
                {
                    var app = MergeGroupedRecord(
                        aggregated, normalizedLive, live.ApplicationName,
                        live.Date != default ? live.Date : date,
                        live.StartTime, live.EndTime, live.Duration, live.PendingReportKeys);
                    if (live.WindowHandle != IntPtr.Zero)
                    {
                        app.WindowHandle = live.WindowHandle;
                        app.ProcessId = live.ProcessId;
                    }
                    if (!string.IsNullOrEmpty(live.WindowTitle)) app.WindowTitle = live.WindowTitle;
                }

                if (snapshot.Evidence is { } evidence)
                    evidence.ListedOpenVisit = (ApplicationNameNormalizer.NormalizeProcessName(live.ProcessName), live.StartTime);
            }

            if (hourlyRecords != null && !representedOnChart && open != null)
                AddHourlyLiveRecord(hourlyRecords, open);

            var result = new List<AppUsageRecord>(aggregated.Count);
            foreach (var app in aggregated.Values)
            {
                if (app.Duration >= DashboardUsage.ShortestListedVisit)
                    result.Add(app);
            }

            result.Sort(static (a, b) =>
            {
                int cmp = b.Duration.CompareTo(a.Duration);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName, b.ProcessName);
            });
            return result;
        }

        internal List<AppUsageRecord>? GetDashboardRecordsWithLive(DateTime start, DateTime end, UsageReportSnapshot snapshot,
            bool includeAllStoredRows = false, bool onlyListIfMissing = false)
        {
            var records = ReadRawRecordsForDateRange(
                start, end, out _, snapshot.Pending, snapshot.Live, snapshot.Evidence,
                filterReportable: !includeAllStoredRows);
            if (records == null) return null;
            if (includeAllStoredRows && onlyListIfMissing && snapshot.Evidence?.HasMissing != true)
            {
                var reportableCache = new Dictionary<string, bool>(32, StringComparer.Ordinal);
                records.RemoveAll(r => r.IsFocused || !r.HasPositiveInterval || !IsReportable(reportableCache, r.ProcessName));
            }

            if (snapshot.Live?.UnrepresentedRecord is { } liveRecord)
                AddHourlyLiveRecord(records, liveRecord);

            return records;
        }

        private static void AddHourlyLiveRecord(List<AppUsageRecord> records, AppUsageRecord record)
        {
            var duration = record.Duration;
            if ((record.EndTime == null && duration < DashboardUsage.ShortestListedVisit) ||
                DashboardUsage.GetReportableProcessName(record.ProcessName) == null) return;

            record.EndTime ??= record.StartTime + duration;
            records.Add(record);
        }
#endif
    }
}
