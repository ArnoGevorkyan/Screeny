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
        private Utf8StringInterner _sharedInterner = new();
        private readonly Dictionary<string, string?> _reportableProcessCache = new(64, StringComparer.Ordinal);
        private long _lastDataVersion = -1;
        private TimeZoneInfo? _cachedTimeZone;
        private readonly Dictionary<long, FinalizedDaySummary> _dayCache = new();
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
                            _dayCache.Remove(slice.Date.Ticks);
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
                }
                catch
                {
                    conn.Dispose();
                    throw;
                }
            }

            var handle = _readConnection.Handle!;
            long dataVersion = ReadDataVersionLocked(handle);
            var currentTz = TimeZoneInfo.Local;
            if (dataVersion != _lastDataVersion || !ReferenceEquals(currentTz, _cachedTimeZone) || _sharedInterner.Count > 1024)
            {
                ClearDayCacheLocked();
                _lastDataVersion = dataVersion;
                _cachedTimeZone = currentTz;
                if (_sharedInterner.Count > 1024)
                    _sharedInterner = new Utf8StringInterner();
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
            _readConnection?.Dispose();
            _readConnection = null;
            ClearDayCacheLocked();
            _lastDataVersion = -1;
        }

        private void ClearDayCacheLocked()
        {
            _dayCache.Clear();
            _hasCachedDays = false;
        }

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

        private static RowSortKey PendingSortKey(UsageSlice slice)
        {
            var offset = slice.StartTime.Offset;
            var absOffset = offset.Duration();
            return new RowSortKey
            {
                WallTicks = slice.StartTime.DateTime.Ticks,
                RawStartTime = slice.StorageKey.Start,
                OffsetSortKey = ((offset < TimeSpan.Zero ? '-' : '+') << 16) | (absOffset.Hours << 8) | absOffset.Minutes,
                ProcessName = slice.StorageKey.Process,
                Id = -1,
                DateText = slice.StorageKey.Date
            };
        }

        private static RowSortKey StoredSortKey(
            sqlite3_stmt stmt, ReadOnlySpan<byte> startSpan, long startWallTicks, int startOffsetKey, string? rawStart, string processName)
        {
            bool startIsNonCanonical = startSpan.Length < 27 || startSpan[10] != (byte)'T' || startSpan[19] != (byte)'.';
            return new RowSortKey
            {
                WallTicks = startWallTicks,
                RawStartTime = rawStart ?? (startIsNonCanonical && !startSpan.IsEmpty ? Encoding.UTF8.GetString(startSpan) : null),
                OffsetSortKey = startOffsetKey,
                ProcessName = processName,
                Id = raw.sqlite3_column_int(stmt, 0)
            };
        }

        private static string ReadAppName(sqlite3_stmt stmt, ref Utf8StringInterner interner, string processName)
        {
            var appSpan = raw.sqlite3_column_blob(stmt, 2);
            return !appSpan.IsEmpty
                ? interner.Intern(appSpan)
                : (raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_NULL ? processName : string.Empty);
        }

        private sealed class SnapshotOverlay
        {
            private readonly List<UsageSlice>? _pending;
            private readonly Dictionary<StoredUsageSliceKey, int>? _pendingIndex;
            private readonly bool[]? _pendingMatched;
            private readonly HashSet<string>? _pendingDates;
            private readonly UsageReportSnapshot.LiveVisit? _live;
            private readonly StoredUsageSliceKey? _finalizedKey;
            private readonly bool _requirePositiveLive;

            public SnapshotOverlay(UsageReportSnapshot snapshot, string startDate, string endDate, bool requirePositiveLive = true)
            {
                foreach (var slice in snapshot.Pending ?? [])
                {
                    var key = slice.StorageKey;
                    if (string.CompareOrdinal(key.Date, startDate) < 0 || string.CompareOrdinal(key.Date, endDate) > 0)
                        continue;
                    if ((_pendingIndex ??= []).TryAdd(key, _pending?.Count ?? 0))
                    {
                        (_pending ??= []).Add(slice);
                        (_pendingDates ??= new HashSet<string>(StringComparer.Ordinal)).Add(key.Date);
                    }
                }
                if (_pending != null)
                    _pendingMatched = new bool[_pending.Count];

                _live = snapshot.Live;
                if (_live?.FinalizedKey is { } finalized &&
                    string.CompareOrdinal(finalized.Date, startDate) >= 0 &&
                    string.CompareOrdinal(finalized.Date, endDate) <= 0)
                    _finalizedKey = finalized;
                _requirePositiveLive = requirePositiveLive;
                Evidence = snapshot.Evidence;
            }

            public UsageReportEvidence? Evidence { get; }
            public bool HasPending => _pending != null;
            public bool NeedsDates => _pending != null || _finalizedKey != null || Evidence is { HasShown: true } or { HasMissing: true };
            public bool LiveRepresentedOnChart { get; private set; }
            public AppUsageRecord? FoldLive { get; init; }
            public DateTime FoldLiveEnd { get; init; }
            public Dictionary<string, List<StoredUsageSliceKey>>? PendingKeysByProcess { get; set; }

            public bool NeedsKey(string date) =>
                Evidence is { HasShown: true } or { HasMissing: true } ||
                string.Equals(_finalizedKey?.Date, date, StringComparison.Ordinal) ||
                _pendingDates?.Contains(date) == true;

            public void ObserveStored(StoredUsageSliceKey key, bool hasPositiveInterval)
            {
                if (_pendingIndex != null && _pendingIndex.TryGetValue(key, out int index))
                    _pendingMatched![index] = true;
                ObserveLive(key, hasPositiveInterval);
                Evidence?.Observe(key, pending: false);
            }

            public IEnumerable<UsageSlice> UnmatchedPending()
            {
                if (_pending == null) yield break;
                for (int i = 0; i < _pending.Count; i++)
                {
                    if (_pendingMatched![i]) continue;
                    var slice = _pending[i];
                    Evidence?.Observe(slice.StorageKey, pending: true);
                    ObserveLive(slice.StorageKey, hasPositiveInterval: true);
                    yield return slice;
                }
            }

            private void ObserveLive(StoredUsageSliceKey key, bool hasPositiveInterval)
            {
                if (_finalizedKey is not { } finalized || key != finalized || (_requirePositiveLive && !hasPositiveInterval))
                    return;
                _live!.MarkRepresented();
                if (hasPositiveInterval && DashboardUsage.GetReportableProcessName(key.Process) != null)
                    LiveRepresentedOnChart = true;
            }
        }

        private struct DateCursor
        {
            private long _key = -1;
            private string _text = string.Empty;

            public DateCursor() { }

            public DateTime Date { get; private set; }
            public string? Text { get; private set; }

            public bool Advance(ReadOnlySpan<byte> span, ref TimestampParseCache cache, bool needText)
            {
                if (span.Length == 10 && TryMakeDateKey10(span, out long key))
                {
                    if (key == _key) return false;
                    Date = ParseDate10OrFallback(span, out var parsedText);
                    _key = key;
                    _text = string.Empty;
                    cache.SeedDateKey(key, Date.Ticks);
                    Text = needText ? parsedText ?? Encoding.UTF8.GetString(span) : null;
                    return true;
                }

                var text = Encoding.UTF8.GetString(span);
                if (string.Equals(text, _text, StringComparison.Ordinal)) return false;
                Date = DateTime.Parse(text, CultureInfo.InvariantCulture);
                _key = -1;
                _text = text;
                Text = text;
                return true;
            }
        }

        private static void BindDateRange(sqlite3 db, sqlite3_stmt stmt, string startDate, string endDate)
        {
            int rc = raw.sqlite3_bind_text(stmt, 1, startDate);
            if (rc == raw.SQLITE_OK) rc = raw.sqlite3_bind_text(stmt, 2, endDate);
            if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);
        }

        private List<AppUsageRecord>? ReadRawRecordsForDateRange(DateTime startDate, DateTime endDate, UsageReportSnapshot snapshot)
        {
            if (!IsDatabaseInitialized()) return null;

            string startDateStr = StoredUsageSliceKey.FormatDay(startDate);
            string endDateStr = StoredUsageSliceKey.FormatDay(endDate);
            var overlay = new SnapshotOverlay(snapshot, startDateStr, endDateStr);

            int daySpan = Math.Max(1, (endDate.Date - startDate.Date).Days + 1);
            int initialCapacity = Math.Clamp(daySpan * 64, 64, 16384);
            var records = new List<AppUsageRecord>(initialCapacity);
            var sortKeys = ArrayPool<RowSortKey>.Shared.Rent(initialCapacity);

            try
            {
                lock (_readLock)
                {
                    var db = OpenReadConnectionLocked();
                    sqlite3_stmt stmt;
                    try
                    {
                        // Uses idx_app_usage_date directly in date order without a SQLite temp B-tree.
                        stmt = GetPreparedStatementLocked(db, ref _stmtRangeAll, SqlRangeAll);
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
                        BindDateRange(db, stmt, startDateStr, endDateStr);
                        ref var interner = ref _sharedInterner;
                        var parseCache = new TimestampParseCache();
                        var date = new DateCursor();
                        bool needsKey = false;
                        int dayStartIdx = 0;
                        bool dayOutOfOrder = false;
                        int rc;

                        while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                        {
                            rowsStepped++;
                            var dateSpan = raw.sqlite3_column_blob(stmt, 7);
                            if (date.Advance(dateSpan, ref parseCache, overlay.NeedsDates))
                            {
                                if (dayOutOfOrder && records.Count - dayStartIdx > 1)
                                    SortSlice(sortKeys, records, dayStartIdx, records.Count - dayStartIdx);
                                dayStartIdx = records.Count;
                                dayOutOfOrder = false;
                                needsKey = date.Text != null && overlay.NeedsKey(date.Text);
                            }

                            var processName = interner.Intern(raw.sqlite3_column_blob(stmt, 1));
                            var startSpan = raw.sqlite3_column_blob(stmt, 3);
                            ParseTimestampUtf8(startSpan, ref parseCache, out var dbStartTime, out var capturedStart,
                                out long startWallTicks, out int startOffsetKey, out var rawStart, needRawText: true);

                            var endSpan = raw.sqlite3_column_blob(stmt, 4);
                            bool endIsNull = endSpan.IsEmpty && raw.sqlite3_column_type(stmt, 4) == raw.SQLITE_NULL;
                            DateTime? dbEndTime = null;
                            DateTimeOffset? capturedEnd = null;
                            string? rawEnd = null;
                            if (!endIsNull)
                            {
                                ParseTimestampUtf8(endSpan, ref parseCache, out var parsedEnd, out capturedEnd, out _, out _, out rawEnd, needRawText: needsKey);
                                dbEndTime = parsedEnd;
                            }

                            (DateTimeOffset Start, DateTimeOffset End)? captured = !endIsNull && capturedStart.HasValue && capturedEnd.HasValue
                                ? (capturedStart.Value, capturedEnd.Value)
                                : null;

                            if (!endIsNull && needsKey)
                            {
                                overlay.ObserveStored(
                                    new StoredUsageSliceKey(
                                        date.Text!,
                                        processName,
                                        rawStart ?? Encoding.UTF8.GetString(startSpan),
                                        rawEnd ?? Encoding.UTF8.GetString(endSpan)),
                                    captured is { } interval ? interval.End > interval.Start : dbEndTime > dbStartTime);
                            }

                            int id = raw.sqlite3_column_int(stmt, 0);
                            double durationMs = raw.sqlite3_column_double(stmt, 5);
                            var record = new AppUsageRecord
                            {
                                Id = id,
                                ProcessName = processName,
                                ApplicationName = ReadAppName(stmt, ref interner, processName),
                                StartTime = dbStartTime,
                                EndTime = dbEndTime,
                                CapturedInterval = captured,
                                _accumulatedDuration = ComputeVisitDuration(durationMs, VisitSpan(captured, dbStartTime, dbEndTime)),
                                IsFocused = endIsNull && raw.sqlite3_column_int(stmt, 6) == 1,
                                Date = date.Date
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
                                DateText = overlay.HasPending ? date.Text ?? Encoding.UTF8.GetString(dateSpan) : null
                            };
                            sortKeys[idx] = sortKey;
                            records.Add(record);

                            if (!dayOutOfOrder && idx > dayStartIdx && CompareWithinDay(in sortKeys[idx - 1], in sortKey) > 0)
                                dayOutOfOrder = true;
                        }

                        if (rc != raw.SQLITE_DONE) ThrowSqliteError(db, rc);

                        if (dayOutOfOrder && records.Count - dayStartIdx > 1)
                            SortSlice(sortKeys, records, dayStartIdx, records.Count - dayStartIdx);

                        bool anyPendingAppended = false;
                        bool needFullSort = false;
                        string tailDateStr = records.Count > 0 ? (sortKeys[records.Count - 1].DateText ?? string.Empty) : string.Empty;
                        foreach (var slice in overlay.UnmatchedPending())
                        {
                            var key = slice.StorageKey;
                            var record = new AppUsageRecord
                            {
                                Id = -1,
                                ProcessName = key.Process,
                                ApplicationName = slice.ApplicationName,
                                StartTime = slice.StartTime.LocalDateTime,
                                EndTime = slice.EndTime.LocalDateTime,
                                CapturedInterval = (slice.StartTime, slice.EndTime),
                                _accumulatedDuration = ComputeVisitDuration(slice.Duration.TotalMilliseconds, slice.EndTime - slice.StartTime),
                                Date = slice.Date
                            };
                            if (overlay.Evidence != null)
                                record.PendingReportKeys = [key];

                            int idx = records.Count;
                            if (idx >= sortKeys.Length) sortKeys = GrowSortKeys(sortKeys, idx);
                            sortKeys[idx] = PendingSortKey(slice);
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

                        if (needFullSort)
                            sortKeys.AsSpan(0, records.Count).Sort(CollectionsMarshal.AsSpan(records), default(FullRowSortComparer));
                        else if (anyPendingAppended && records.Count - dayStartIdx > 1)
                            SortSlice(sortKeys, records, dayStartIdx, records.Count - dayStartIdx);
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
                            return FindOrAdd(utf8);
                        }
                        return slot;
                    }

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
                _lastDateKey = -1;
                _cachedUtcHour = long.MinValue;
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
                bool hit = TryMakeDateKey10(s, out long dk) && dk == _lastDateKey;
                dayTicks = hit ? _lastDateKeyTicks : 0;
                return hit;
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
                    ClearDayCacheLocked();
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

        private sealed class FinalizedDaySummary(
            AppDaySummary[] apps,
            long activeTicks,
            long idleTicks,
            long chartTicks,
            AppDaySummary[]? nonPositiveApps,
            bool hasDetailTimestamps)
        {
            public static readonly FinalizedDaySummary Empty = new([], 0, 0, 0, null, hasDetailTimestamps: true);

            public AppDaySummary[] Apps { get; } = apps;
            public long ActiveTicks { get; } = activeTicks;
            public long IdleTicks { get; } = idleTicks;
            public long ChartTicks { get; } = chartTicks;
            public AppDaySummary[]? NonPositiveApps { get; } = nonPositiveApps;
            public bool HasDetailTimestamps { get; } = hasDetailTimestamps;
            public TimeZoneInfo? HourlyZone { get; init; }
            public double[]? HourlyHours { get; init; }
            public bool[]? HasHourlySlot { get; init; }
        }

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

            public void SetFirst(in RowSortKey sortKey, string normalized, string rawProcess, string appName)
            {
                FirstSortKey = sortKey;
                NormalizedProcess = normalized;
                FirstRawProcess = rawProcess;
                FirstAppName = appName;
            }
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
            private readonly Dictionary<int, int> _nonPosByNormId = new(8);
            public readonly List<DayAppAcc> PosApps = new(32);
            public readonly List<DayAppAcc> NonPosApps = new(8);
            private long _activeTicks;
            private long _idleTicks;
            private UsageIntervalEngine.DailyIntervalAccumulator _daily;
            private UsageIntervalEngine.HourlyIntervalAccumulator _hourly;
            private TimeZoneInfo? _hourlyZone;

            public DayStreamScratch() => Array.Fill(_posByNormId, -1);

            public void Reset(TimeZoneInfo? hourlyZone)
            {
                foreach (ref readonly var app in CollectionsMarshal.AsSpan(PosApps))
                    _posByNormId[app.NormId] = -1;
                PosApps.Clear();
                _nonPosByNormId.Clear();
                NonPosApps.Clear();
                _activeTicks = 0;
                _idleTicks = 0;
                _daily.Dispose();
                if (_hourlyZone != null) _hourly.Dispose();
                _hourlyZone = hourlyZone;
                if (hourlyZone != null) _hourly = new UsageIntervalEngine.HourlyIntervalAccumulator(hourlyZone);
            }

            public ref DayAppAcc AddApp(
                bool hasPositive, int normId, long durationTicks, bool isIdle, long startLocalTicks, long endLocalTicks, out bool added)
            {
                ref var app = ref hasPositive ? ref PositiveSlot(normId, out added) : ref NonPositiveSlot(normId, out added);
                if (isIdle) app.IdleTicks += durationTicks;
                else app.ActiveTicks += durationTicks;
                if (added || startLocalTicks < app.MinStartTicks) app.MinStartTicks = startLocalTicks;
                if (added || endLocalTicks > app.MaxEndTicks) app.MaxEndTicks = endLocalTicks;
                return ref app;
            }

            private ref DayAppAcc PositiveSlot(int normId, out bool added)
            {
                if (normId >= _posByNormId.Length)
                {
                    int oldLength = _posByNormId.Length;
                    Array.Resize(ref _posByNormId, Math.Max(oldLength * 2, normId + 32));
                    Array.Fill(_posByNormId, -1, oldLength, _posByNormId.Length - oldLength);
                }

                ref int index = ref _posByNormId[normId];
                added = index < 0;
                if (added)
                {
                    index = PosApps.Count;
                    PosApps.Add(new DayAppAcc { NormId = normId });
                }
                return ref CollectionsMarshal.AsSpan(PosApps)[index];
            }

            private ref DayAppAcc NonPositiveSlot(int normId, out bool added)
            {
                ref int index = ref CollectionsMarshal.GetValueRefOrAddDefault(_nonPosByNormId, normId, out bool exists);
                added = !exists;
                if (added)
                {
                    index = NonPosApps.Count;
                    NonPosApps.Add(new DayAppAcc { NormId = normId });
                }
                return ref CollectionsMarshal.AsSpan(NonPosApps)[index];
            }

            public void AddUsage(
                bool isIdle, long durationTicks, (DateTimeOffset Start, DateTimeOffset End)? captured, long wallStartTicks, long wallEndTicks)
            {
                if (isIdle)
                {
                    _idleTicks += durationTicks;
                    return;
                }

                _activeTicks += durationTicks;
                if (captured is { } interval)
                {
                    _daily.AddCaptured(interval.Start.UtcTicks, interval.End.UtcTicks, durationTicks);
                    if (_hourlyZone != null) _hourly.AddCaptured(interval.Start, interval.End);
                }
                else
                {
                    _daily.AddWall(wallStartTicks, wallEndTicks, durationTicks);
                    if (_hourlyZone != null) _hourly.AddWall(wallStartTicks, wallEndTicks);
                }
            }

            public FinalizedDaySummary BuildSummary(bool hasDetailTimestamps)
            {
                long chartTicks = _daily.CompleteDay();
                bool[]? hasHourlySlot = null;
                var hourlyHours = _hourlyZone != null ? _hourly.Finish(out hasHourlySlot) : null;
                if (hourlyHours == null && PosApps.Count == 0 && NonPosApps.Count == 0)
                    return FinalizedDaySummary.Empty;

                return new FinalizedDaySummary(
                    FreezeApps(PosApps),
                    _activeTicks,
                    _idleTicks,
                    chartTicks,
                    NonPosApps.Count > 0 ? FreezeApps(NonPosApps) : null,
                    hasDetailTimestamps)
                {
                    HourlyZone = _hourlyZone,
                    HourlyHours = hourlyHours,
                    HasHourlySlot = hasHourlySlot
                };
            }

            private static AppDaySummary[] FreezeApps(List<DayAppAcc> list)
            {
                var apps = new AppDaySummary[list.Count];
                var span = CollectionsMarshal.AsSpan(list);
                for (int i = 0; i < span.Length; i++)
                {
                    ref readonly var a = ref span[i];
                    apps[i] = new AppDaySummary(
                        a.NormId, a.NormalizedProcess, a.FirstRawProcess, a.FirstAppName,
                        a.ActiveTicks, a.IdleTicks, a.MinStartTicks, a.MaxEndTicks);
                }
                return apps;
            }
        }

        private readonly DayStreamScratch _dayScratch = new();

        private void CacheDayLocked(long dayTicks, FinalizedDaySummary summary)
        {
            if (_dayCache.Count >= MaxCachedDays && !_dayCache.ContainsKey(dayTicks))
                _dayCache.Clear();
            _dayCache[dayTicks] = summary;
            _hasCachedDays = true;
        }

        private sqlite3 OpenReadConnectionLocked()
        {
            try
            {
                return EnsureReadConnectionLocked();
            }
            catch (Exception ex) when (ex is SqliteException or IOException)
            {
                CloseReadConnectionLocked();
                throw;
            }
        }

        // Streams finalized rows for [firstDayTicks, lastDayTicks] into per-day summaries. A range run writes each day
        // into days; a single-day overlay stream also folds the snapshot's pending slices and live visit into that day.
        private FinalizedDaySummary? StreamDaysLocked(
            sqlite3? db,
            long firstDayTicks,
            long lastDayTicks,
            FinalizedDaySummary?[]? days,
            long queryStartTicks,
            bool cache,
            SnapshotOverlay? overlay = null,
            TimeZoneInfo? hourlyZone = null)
        {
            bool detail = overlay != null;
            string firstStr = StoredUsageSliceKey.FormatDay(new DateTime(firstDayTicks));
            string lastStr = StoredUsageSliceKey.FormatDay(new DateTime(lastDayTicks));
            bool needsKey = overlay?.NeedsKey(firstStr) == true;
            long currentDayTicks = overlay != null ? firstDayTicks : long.MinValue;
            FinalizedDaySummary? lastSummary = null;
            var scratch = _dayScratch;
            ref var interner = ref _sharedInterner;
            scratch.Reset(hourlyZone);

            var stmt = db != null ? GetPreparedStatementLocked(db, ref _stmtRangeReportable, SqlRangeReportable) : null;
            int rowsStepped = 0;
            bool failed = false;
            try
            {
                if (stmt != null)
                {
                    BindDateRange(db!, stmt, firstStr, lastStr);
                    var parseCache = new TimestampParseCache();
                    var date = new DateCursor();
                    if (detail && TryMakeDateKey10(Encoding.ASCII.GetBytes(firstStr), out long dayKey))
                        parseCache.SeedDateKey(dayKey, firstDayTicks);
                    int rc;
                    while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                    {
                        rowsStepped++;
                        if (!detail && date.Advance(raw.sqlite3_column_blob(stmt, 7), ref parseCache, needText: false) &&
                            date.Date.Date.Ticks != currentDayTicks)
                        {
                            Flush();
                            currentDayTicks = date.Date.Date.Ticks;
                        }

                        var processName = interner.InternProcess(raw.sqlite3_column_blob(stmt, 1), out var normalized, out bool isIdle, out int normId);
                        if (normalized == null && !needsKey) continue;

                        var startSpan = raw.sqlite3_column_blob(stmt, 3);
                        ParseTimestampUtf8(startSpan, ref parseCache, out var dbStartTime, out var capturedStart,
                            out long startWallTicks, out int startOffsetKey, out var rawStart,
                            needRawText: needsKey, computeLocalTime: detail);

                        var endSpan = raw.sqlite3_column_blob(stmt, 4);
                        ParseTimestampUtf8(endSpan, ref parseCache, out var dbEndTime, out var capturedEnd,
                            out _, out _, out var rawEnd, needRawText: needsKey, computeLocalTime: detail);

                        (DateTimeOffset Start, DateTimeOffset End)? captured = capturedStart.HasValue && capturedEnd.HasValue
                            ? (capturedStart.Value, capturedEnd.Value)
                            : null;
                        bool hasPositive = captured is { } interval
                            ? interval.End > interval.Start
                            : dbEndTime > dbStartTime;

                        if (needsKey)
                        {
                            overlay!.ObserveStored(
                                new StoredUsageSliceKey(
                                    firstStr,
                                    processName,
                                    rawStart ?? Encoding.UTF8.GetString(startSpan),
                                    rawEnd ?? Encoding.UTF8.GetString(endSpan)),
                                hasPositive);
                        }

                        if (normalized == null) continue;

                        double durationMs = raw.sqlite3_column_double(stmt, 5);
                        long durationTicks = ComputeVisitDuration(durationMs, VisitSpan(captured, dbStartTime, dbEndTime)).Ticks;
                        if (durationTicks <= 0) continue;

                        ref var app = ref scratch.AddApp(
                            hasPositive, normId, durationTicks, isIdle, dbStartTime.Ticks, dbEndTime.Ticks, out bool added);
                        if (added || startWallTicks == long.MinValue || app.FirstSortKey.WallTicks == long.MinValue ||
                            startWallTicks <= app.FirstSortKey.WallTicks)
                        {
                            var sortKey = StoredSortKey(stmt, startSpan, startWallTicks, startOffsetKey, rawStart, processName);
                            if (added || CompareWithinDay(in sortKey, in app.FirstSortKey) < 0)
                                app.SetFirst(in sortKey, normalized, processName, ReadAppName(stmt, ref interner, processName));
                        }

                        if (hasPositive)
                            scratch.AddUsage(isIdle, durationTicks, captured, dbStartTime.Ticks, dbEndTime.Ticks);
                    }

                    if (rc != raw.SQLITE_DONE) ThrowSqliteError(db!, rc);
                }

                Flush();
                for (long d = firstDayTicks; days != null && d <= lastDayTicks; d += TimeSpan.TicksPerDay)
                {
                    ref var slot = ref days[(d - queryStartTicks) / TimeSpan.TicksPerDay];
                    if (slot != null) continue;
                    slot = FinalizedDaySummary.Empty;
                    if (cache) CacheDayLocked(d, FinalizedDaySummary.Empty);
                }
                return lastSummary;
            }
            catch (Exception ex) when (ex is SqliteException or IOException)
            {
                failed = true;
                CloseReadConnectionLocked();
                throw;
            }
            finally
            {
                scratch.Reset(null);
                if (stmt != null && !failed)
                {
                    ResetStatement(stmt);
                    ShrinkMemoryIfLargeScanLocked(rowsStepped);
                }
            }

            void Flush()
            {
                if (currentDayTicks == long.MinValue) return;

                if (overlay != null)
                {
                    foreach (var slice in overlay.UnmatchedPending())
                    {
                        if (GetNormalizedReportableLocked(slice.StorageKey.Process) is not { } pendingName) continue;
                        bool isIdle = string.Equals(slice.ProcessName, AppUsageRecord.IdleProcessName, StringComparison.OrdinalIgnoreCase);
                        long durationTicks = ComputeVisitDuration(slice.Duration.TotalMilliseconds, slice.EndTime - slice.StartTime).Ticks;
                        AddOverlayApp(pendingName, slice.ProcessName, slice.ApplicationName, PendingSortKey(slice), durationTicks, isIdle,
                            slice.StartTime.LocalDateTime.Ticks, slice.EndTime.LocalDateTime.Ticks, overlay.Evidence != null ? slice.StorageKey : null);
                        scratch.AddUsage(isIdle, durationTicks, (slice.StartTime, slice.EndTime), 0, 0);
                    }

                    if (overlay.FoldLive is { } live)
                    {
                        long liveTicks = live.Duration.Ticks;
                        var liveSortKey = new RowSortKey { WallTicks = long.MaxValue, ProcessName = live.ProcessName, Id = int.MaxValue };
                        AddOverlayApp(GetNormalizedReportableLocked(live.ProcessName)!, live.ProcessName, live.ApplicationName, liveSortKey,
                            liveTicks, live.IsIdle, live.StartTime.Ticks, overlay.FoldLiveEnd.Ticks, null);
                        scratch.AddUsage(live.IsIdle, liveTicks, live.CapturedInterval, live.StartTime.Ticks, overlay.FoldLiveEnd.Ticks);
                    }

                    if (overlay.Evidence != null)
                    {
                        CollectPendingKeys(scratch.PosApps, overlay);
                        CollectPendingKeys(scratch.NonPosApps, overlay);
                    }
                }

                var summary = scratch.BuildSummary(detail);
                if (currentDayTicks >= firstDayTicks && currentDayTicks <= lastDayTicks)
                {
                    if (days != null) days[(currentDayTicks - queryStartTicks) / TimeSpan.TicksPerDay] = summary;
                    if (cache) CacheDayLocked(currentDayTicks, summary);
                    lastSummary = summary;
                }
                scratch.Reset(hourlyZone);
            }

            void AddOverlayApp(
                string normalized, string rawProcess, string appName, in RowSortKey sortKey,
                long durationTicks, bool isIdle, long startLocalTicks, long endLocalTicks, StoredUsageSliceKey? pendingKey)
            {
                ref var app = ref scratch.AddApp(
                    true, _sharedInterner.GetOrAddNormId(normalized), durationTicks, isIdle, startLocalTicks, endLocalTicks, out bool added);
                if (pendingKey is { } key) (app.PendingKeys ??= []).Add(key);
                if (added || CompareWithinDay(in sortKey, in app.FirstSortKey) < 0)
                    app.SetFirst(in sortKey, normalized, rawProcess, appName);
            }

            static void CollectPendingKeys(List<DayAppAcc> list, SnapshotOverlay overlay)
            {
                foreach (ref readonly var app in CollectionsMarshal.AsSpan(list))
                {
                    if (app.PendingKeys is not { Count: > 0 } keys) continue;
                    var map = overlay.PendingKeysByProcess ??= new Dictionary<string, List<StoredUsageSliceKey>>(StringComparer.OrdinalIgnoreCase);
                    if (!map.TryGetValue(app.NormalizedProcess, out var target))
                        map[app.NormalizedProcess] = target = [];
                    target.AddRange(keys);
                }
            }
        }

        private FinalizedDaySummary StreamDayLocked(sqlite3? db, long dayTicks, SnapshotOverlay overlay, TimeZoneInfo? hourlyZone, bool cache) =>
            StreamDaysLocked(db, dayTicks, dayTicks, null, 0, cache, overlay, hourlyZone)!;

        private bool TryGetFoldableLiveLocked(AppUsageRecord? live, out DateTime end)
        {
            end = default;
            if (live == null) return false;
            var duration = live.Duration;
            if (duration.Ticks <= 0 ||
                (live.EndTime == null && duration < DashboardUsage.ShortestListedVisit) ||
                (live.Id != 0 && live.IsFocused) ||
                GetNormalizedReportableLocked(live.ProcessName) == null)
                return false;

            end = live.EndTime ?? (live.StartTime + duration);
            return live.CapturedInterval is { } interval ? interval.End > interval.Start : end > live.StartTime;
        }

        private static long LiveDayTicks(AppUsageRecord live) => (live.Date == default ? live.StartTime : live.Date).Date.Ticks;

        internal DashboardReport? GetRangeReportWithLive(
            DateTime start,
            DateTime end,
            UsageReportSnapshot snapshot,
            DateTime now)
        {
            if (!IsDatabaseInitialized()) return null;

            DateTime startDay = start.Date;
            long startTicks = startDay.Ticks;
            long endTicks = end.Date.Ticks;
            if (endTicks < startTicks)
                return new DashboardReport(DashboardReport.Empty.Summary, [], default, dailyHours: []);

            int daysToShow = (int)((endTicks - startTicks) / TimeSpan.TicksPerDay) + 1;
            long nowDayTicks = now.Date.Ticks;
            long maxDayTicks = Math.Min(endTicks, nowDayTicks);

            // Collect volatile days (today, pending dates, finalized live date, unrepresented live date, evidence dates).
            HashSet<long>? volatileDays = null;
            if (nowDayTicks >= startTicks && nowDayTicks <= endTicks)
                (volatileDays ??= []).Add(nowDayTicks);

            foreach (var slice in snapshot.Pending ?? [])
            {
                long t = slice.Date.Date.Ticks;
                if (t >= startTicks && t <= endTicks)
                    (volatileDays ??= []).Add(t);
            }

            if (snapshot.Live?.FinalizedKey is { } fk &&
                DateTime.TryParseExact(fk.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fkDate) &&
                fkDate.Ticks >= startTicks && fkDate.Ticks <= endTicks)
                (volatileDays ??= []).Add(fkDate.Ticks);

            long liveDayTicks = snapshot.Live?.UnrepresentedRecord is { } liveCandidate ? LiveDayTicks(liveCandidate) : long.MinValue;
            if (liveDayTicks >= startTicks && liveDayTicks <= maxDayTicks)
                (volatileDays ??= []).Add(liveDayTicks);

            if (snapshot.Evidence is { HasShown: true } or { HasMissing: true })
            {
                for (long d = startTicks; d <= endTicks; d += TimeSpan.TicksPerDay)
                {
                    if (snapshot.Evidence.NeedsDate(StoredUsageSliceKey.FormatDay(new DateTime(d))))
                        (volatileDays ??= []).Add(d);
                }
            }

            var daySummaries = new FinalizedDaySummary?[daysToShow];
            List<StoredUsageSliceKey>? pendingReportKeys = null;
            AppUsageRecord? foldedLive = null;
            int normCount;

            lock (_readLock)
            {
                var db = OpenReadConnectionLocked();

                // 1. Copy cached non-volatile days in [startTicks, maxDayTicks] and stream uncached runs straight into daySummaries,
                // so cache eviction during a stream can never drop a day from this report.
                long runStart = long.MinValue;
                for (long d = startTicks; d <= maxDayTicks; d += TimeSpan.TicksPerDay)
                {
                    bool isVolatile = volatileDays != null && volatileDays.Contains(d);
                    FinalizedDaySummary? cached = null;
                    if (!isVolatile && !_dayCache.TryGetValue(d, out cached))
                    {
                        if (runStart == long.MinValue) runStart = d;
                        continue;
                    }
                    if (cached != null)
                        daySummaries[(d - startTicks) / TimeSpan.TicksPerDay] = cached;
                    if (runStart != long.MinValue)
                    {
                        StreamDaysLocked(db, runStart, d - TimeSpan.TicksPerDay, daySummaries, startTicks, cache: true);
                        runStart = long.MinValue;
                    }
                }
                if (runStart != long.MinValue)
                    StreamDaysLocked(db, runStart, maxDayTicks, daySummaries, startTicks, cache: true);

                // 2. Stream volatile days (including any beyond maxDayTicks for evidence/live).
                for (long d = startTicks; d <= endTicks; d += TimeSpan.TicksPerDay)
                {
                    if (volatileDays == null || !volatileDays.Contains(d)) continue;
                    string dayStr = StoredUsageSliceKey.FormatDay(new DateTime(d));
                    var overlay = new SnapshotOverlay(snapshot, dayStr, dayStr);
                    var summary = StreamDayLocked(db, d, overlay, hourlyZone: null, cache: false);
                    if (d > maxDayTicks) continue;
                    daySummaries[(d - startTicks) / TimeSpan.TicksPerDay] = summary;
                    if (overlay.PendingKeysByProcess == null) continue;
                    foreach (var keys in overlay.PendingKeysByProcess.Values)
                        (pendingReportKeys ??= []).AddRange(keys);
                }

                // 3. If live visit is still unrepresented after checking all volatile days, fold it into its day.
                // Re-streaming the live day with the live interval lets overlapping intervals merge exactly.
                var unrepresentedLive = snapshot.Live?.UnrepresentedRecord;
                if (liveDayTicks >= startTicks && liveDayTicks <= maxDayTicks &&
                    TryGetFoldableLiveLocked(unrepresentedLive, out var liveEnd))
                {
                    string liveDayStr = StoredUsageSliceKey.FormatDay(new DateTime(liveDayTicks));
                    var overlay = new SnapshotOverlay(snapshot with { Live = null, Evidence = null }, liveDayStr, liveDayStr)
                    {
                        FoldLive = unrepresentedLive,
                        FoldLiveEnd = liveEnd
                    };
                    daySummaries[(liveDayTicks - startTicks) / TimeSpan.TicksPerDay] =
                        StreamDayLocked(db, liveDayTicks, overlay, hourlyZone: null, cache: false);
                    foldedLive = unrepresentedLive!.WindowHandle != IntPtr.Zero ? unrepresentedLive : null;
                }

                normCount = _sharedInterner.NormCount;
            }

            var dailyHours = new double[daysToShow];
            var (usage, listedApps, mostUsed) = FoldDays(daySummaries, normCount, startDay, foldedLive, dailyHours);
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
            string dayStr = StoredUsageSliceKey.FormatDay(day);
            var open = snapshot.Live?.UnrepresentedRecord;
            bool initialized = IsDatabaseInitialized();
            if (!initialized)
            {
                if (requireHistory) throw new InvalidOperationException("History storage is unavailable.");
                snapshot = snapshot with { Pending = [] };
            }

            bool isFinalizedCacheEligible = initialized && dayTicks < nowDayTicks && open == null &&
                snapshot.Evidence is not ({ HasShown: true } or { HasMissing: true }) &&
                !string.Equals(snapshot.Live?.FinalizedKey?.Date, dayStr, StringComparison.Ordinal) &&
                !(snapshot.Pending ?? []).Any(slice => string.Equals(slice.StorageKey.Date, dayStr, StringComparison.Ordinal));

            FinalizedDaySummary baseSummary;
            FinalizedDaySummary summary;
            AppUsageRecord? foldedLive = null;
            Dictionary<string, List<StoredUsageSliceKey>>? pendingKeysByProcess = null;
            int normCount;

            lock (_readLock)
            {
                var db = initialized ? OpenReadConnectionLocked() : null;
                if (isFinalizedCacheEligible &&
                    _dayCache.TryGetValue(dayTicks, out var cached) &&
                    cached.HasDetailTimestamps &&
                    (!includeHourly || (cached.HourlyHours != null && ReferenceEquals(cached.HourlyZone, zone))))
                {
                    baseSummary = summary = cached;
                }
                else
                {
                    var overlay = new SnapshotOverlay(snapshot, dayStr, dayStr, requirePositiveLive: false);
                    baseSummary = summary = StreamDayLocked(db, dayTicks, overlay, zone, isFinalizedCacheEligible);
                    pendingKeysByProcess = overlay.PendingKeysByProcess;

                    // If unrepresented live contributes to totals (and the hourly chart when requested), re-stream with it included.
                    if (!overlay.LiveRepresentedOnChart && open != null && LiveDayTicks(open) == dayTicks && dayTicks <= nowDayTicks &&
                        TryGetFoldableLiveLocked(open, out var liveEnd))
                    {
                        var liveOverlay = new SnapshotOverlay(snapshot with { Live = null, Evidence = null }, dayStr, dayStr, requirePositiveLive: false)
                        {
                            FoldLive = open,
                            FoldLiveEnd = liveEnd
                        };
                        summary = StreamDayLocked(db, dayTicks, liveOverlay, zone, cache: false);
                        foldedLive = initialized && open.WindowHandle == IntPtr.Zero ? null : open;
                    }
                }

                normCount = _sharedInterner.NormCount;
            }

            bool includeInTotals = dayTicks <= nowDayTicks;
            var (usage, listedApps, mostUsed) = FoldDays([includeInTotals ? summary : null], normCount, day, foldedLive, dailyHours: null);

            List<AppUsageRecord>? detailRows = null;
            if (!onlyListIfMissing || snapshot.Evidence?.HasMissing == true)
                detailRows = BuildDetailRowsFromSummary(
                    day, baseSummary, snapshot.Live?.UnrepresentedRecord, snapshot.Evidence, pendingKeysByProcess);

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

        private static (DashboardUsage Usage, (string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] Listed, (string ProcessName, AppUsageRecord Record, TimeSpan Duration) MostUsed)
            FoldDays(FinalizedDaySummary?[] days, int normCount, DateTime startDay, AppUsageRecord? foldedLive, double[]? dailyHours)
        {
            long maxTotalTicks = days.Length * TimeSpan.TicksPerDay;
            long totalTicks = 0;
            long idleTotalTicks = 0;
            int activeDayCount = 0;
            var apps = new List<RangeAppAcc>(Math.Clamp(normCount, 16, 64));
            int[]? pooledMap = normCount > 256 ? ArrayPool<int>.Shared.Rent(normCount) : null;
            Span<int> normToApp = pooledMap != null ? pooledMap.AsSpan(0, normCount) : stackalloc int[normCount];
            normToApp.Fill(-1);

            try
            {
                for (int i = 0; i < days.Length; i++)
                {
                    var day = days[i];
                    if (day == null || ReferenceEquals(day, FinalizedDaySummary.Empty)) continue;

                    if (day.ActiveTicks > 0)
                    {
                        activeDayCount++;
                        totalTicks = Math.Min(totalTicks + day.ActiveTicks, maxTotalTicks);
                    }
                    idleTotalTicks += day.IdleTicks;

                    if (dailyHours != null && day.ChartTicks > 0)
                        dailyHours[i] = Math.Min(24.0, day.ChartTicks / (double)TimeSpan.TicksPerHour);

                    foreach (ref readonly var a in day.Apps.AsSpan())
                    {
                        ref int index = ref normToApp[a.NormId];
                        if (index < 0)
                        {
                            index = apps.Count;
                            apps.Add(new RangeAppAcc
                            {
                                NormalizedProcess = a.NormalizedProcess,
                                FirstRawProcess = a.FirstRawProcess,
                                FirstAppName = a.FirstAppName
                            });
                        }

                        ref var acc = ref CollectionsMarshal.AsSpan(apps)[index];
                        acc.ActiveTicks += a.ActiveTicks;
                        acc.IdleTicks += a.IdleTicks;
                    }
                }
            }
            finally
            {
                if (pooledMap != null)
                    ArrayPool<int>.Shared.Return(pooledMap);
            }

            // Propagate the folded live visit's window identity onto its app entry.
            if (foldedLive != null && DashboardUsage.GetReportableProcessName(foldedLive.ProcessName) is { } liveName)
            {
                foreach (ref var acc in CollectionsMarshal.AsSpan(apps))
                {
                    if (!string.Equals(acc.NormalizedProcess, liveName, StringComparison.OrdinalIgnoreCase)) continue;
                    acc.FirstRawProcess = foldedLive.ProcessName;
                    acc.FirstAppName = foldedLive.ApplicationName;
                    acc.WindowHandle = foldedLive.WindowHandle;
                    acc.ProcessId = foldedLive.ProcessId;
                    acc.WindowTitle = foldedLive.WindowTitle;
                    break;
                }
            }

            var (listedApps, mostUsed) = BuildRankedAppOutputs(apps, startDay);
            var usage = new DashboardUsage(
                TimeSpan.FromTicks(totalTicks),
                TimeSpan.FromTicks(totalTicks / Math.Max(1, activeDayCount)),
                TimeSpan.FromTicks(idleTotalTicks));
            return (usage, listedApps, mostUsed);
        }

        private static ((string ProcessName, AppUsageRecord Record, TimeSpan Duration)[] Listed, (string ProcessName, AppUsageRecord Record, TimeSpan Duration) MostUsed)
            BuildRankedAppOutputs(List<RangeAppAcc> apps, DateTime date)
        {
            var listed = new List<(string ProcessName, AppUsageRecord Record, TimeSpan Duration)>(apps.Count);
            int mostUsedIdx = -1;
            var span = CollectionsMarshal.AsSpan(apps);
            for (int i = 0; i < span.Length; i++)
            {
                ref readonly var a = ref span[i];
                long combined = a.ActiveTicks + a.IdleTicks;
                if (combined >= DashboardUsage.ShortestListedVisit.Ticks)
                    listed.Add((a.NormalizedProcess, CreateSummaryRecord(in a, date, combined), TimeSpan.FromTicks(combined)));

                if (a.ActiveTicks > 0 &&
                    (mostUsedIdx < 0 ||
                     a.ActiveTicks > span[mostUsedIdx].ActiveTicks ||
                     (a.ActiveTicks == span[mostUsedIdx].ActiveTicks &&
                      StringComparer.OrdinalIgnoreCase.Compare(a.NormalizedProcess, span[mostUsedIdx].NormalizedProcess) < 0)))
                    mostUsedIdx = i;
            }

            listed.Sort(static (a, b) =>
            {
                int cmp = b.Duration.CompareTo(a.Duration);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName, b.ProcessName);
            });

            if (mostUsedIdx < 0)
                return (listed.ToArray(), default);

            ref readonly var best = ref span[mostUsedIdx];
            return (listed.ToArray(), (best.NormalizedProcess, CreateSummaryRecord(in best, date, best.ActiveTicks), TimeSpan.FromTicks(best.ActiveTicks)));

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

        internal List<AppUsageRecord>? GetDashboardRecordsWithLive(DateTime start, DateTime end, UsageReportSnapshot snapshot,
            bool includeAllStoredRows = false)
        {
            var records = ReadRawRecordsForDateRange(start, end, snapshot);
            if (records == null) return null;
            if (!includeAllStoredRows)
                records.RemoveAll(r => r.EndTime == null || !r.HasPositiveInterval || DashboardUsage.GetReportableProcessName(r.ProcessName) == null);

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
    }
}
