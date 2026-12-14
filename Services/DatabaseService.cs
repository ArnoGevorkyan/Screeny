using Microsoft.Data.Sqlite;
using ScreenTimeTracker.Models;
using System;
using ScreenTimeTracker.Helpers;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using SQLitePCL;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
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
        private readonly SqliteConnection _connection;
        private LedgerFileId? _ledgerFileId;
        private volatile bool _initializedSuccessfully = false;
        private bool _disposed = false;
        internal bool HasDamagedHistory { get; }

        /// <summary>
        /// Initializes a new instance of the DatabaseService class.
        /// </summary>
        public DatabaseService()
            : this(DefaultDatabasePath)
        {
        }

        internal DatabaseService(string dbPath)
        {
            _dbPath = dbPath;

            try
            {
                var dataDirectory = Path.GetDirectoryName(_dbPath);
                if (!string.IsNullOrEmpty(dataDirectory) && !Directory.Exists(dataDirectory))
                {
                    Directory.CreateDirectory(dataDirectory);
                    Debug.WriteLine($"Created database directory: {dataDirectory}");
                }

                Debug.WriteLine($"Database path: {_dbPath}");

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
                var connectionString = CreateConnectionString(_dbPath, mode, pooling: !createDatabase);
                Debug.WriteLine($"Using connection string: {connectionString}");

                _connection = new SqliteConnection(connectionString);
                InitializeDatabase();
                if (createDatabase)
                    _connection.ConnectionString = CreateConnectionString(_dbPath, SqliteOpenMode.ReadWrite);
                
                Debug.WriteLine($"Database file exists after initialization: {File.Exists(_dbPath)}");
                _initializedSuccessfully = true;
            }
            catch (Exception ex)
            {
                _connection = new SqliteConnection();
                _initializedSuccessfully = false;
                App.LogException("Database initialization failed", ex);
            }
        }

        private static string CreateConnectionString(string dataSource, SqliteOpenMode mode, bool pooling = true)
        {
            return new SqliteConnectionStringBuilder
            {
                DataSource = dataSource,
                Mode = mode,
                Cache = SqliteCacheMode.Shared,
                Pooling = pooling
            }.ToString();
        }

        private SqliteConnection CreateConnection()
        {
            return new SqliteConnection(_connection.ConnectionString);
        }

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
                Debug.WriteLine($"PRAGMA integrity_check result: {result}");
                return !result.Equals("ok", StringComparison.OrdinalIgnoreCase);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is raw.SQLITE_CORRUPT or raw.SQLITE_NOTADB)
            {
                Debug.WriteLine($"Database integrity check confirmed corruption: {ex.Message}");
                return true;
            }
        }

        // Check if database was initialized correctly
        public bool IsDatabaseInitialized() => _initializedSuccessfully;

        private void InitializeDatabase()
        {
            try
            {
                OpenConnection(_connection);
                _ledgerFileId = ReadFileId(_connection);
                InitializeLedger();
                ConfigureDatabasePragmas();
                Debug.WriteLine("Database initialized successfully");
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

                return command.ExecuteNonQuery() == 0 ? PersistenceResult.DuplicateIgnored : PersistenceResult.Saved;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is raw.SQLITE_READONLY or raw.SQLITE_CANTOPEN)
            {
                if (ex.SqliteErrorCode == raw.SQLITE_READONLY)
                    SqliteConnection.ClearPool(connection);
                return PersistenceResult.AccessFailure;
            }
            catch (SqliteException ex) when (IsRetryableSqliteException(ex))
            {
                Debug.WriteLine($"Retryable error saving usage slice: {ex.Message}");
                return PersistenceResult.RetryableFailure;
            }
            catch (Exception ex)
            {
                App.LogException("Saving a usage slice failed", ex);
                return PersistenceResult.FatalFailure;
            }
        }

        private static bool IsRetryableSqliteException(SqliteException ex)
        {
            return ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6;
        }

        /// <summary>
        /// Retrieves all app usage records for a specific date, pre-grouped by normalized reportable process name.
        /// </summary>
        private Dictionary<string, AppUsageRecord> GetGroupedRecordsForDate(DateTime date, UsageReportSnapshot snapshot,
            List<AppUsageRecord>? hourlyRecords, bool requireHistory, out bool representedOnChart)
        {
            representedOnChart = false;
            var processGroups = new Dictionary<string, AppUsageRecord>(StringComparer.OrdinalIgnoreCase);
            if (!_initializedSuccessfully)
            {
                if (requireHistory) throw new InvalidOperationException("History storage is unavailable.");
                Debug.WriteLine("Database not initialized, skipping get records operation");
                return processGroups;
            }

            var dateString = StoredUsageSliceKey.FormatDay(date);
            var dayDate = date.Date;
            var finalizedKey = snapshot.Live?.FinalizedKey;
            bool checkFinalized = finalizedKey is { } fk && string.Equals(fk.Date, dateString, StringComparison.Ordinal);
            var evidence = snapshot.Evidence;

            List<UsageSlice>? pendingForDay = null;
            Dictionary<StoredUsageSliceKey, int>? pendingMap = null;
            bool[]? pendingMatched = null;
            if (snapshot.Pending is { Length: > 0 } pending)
            {
                foreach (var slice in pending)
                {
                    if (!string.Equals(slice.StorageKey.Date, dateString, StringComparison.Ordinal))
                        continue;
                    pendingMap ??= new Dictionary<StoredUsageSliceKey, int>();
                    if (pendingMap.TryAdd(slice.StorageKey, pendingForDay?.Count ?? 0))
                        (pendingForDay ??= []).Add(slice);
                }
                if (pendingForDay != null)
                    pendingMatched = new bool[pendingForDay.Count];
            }

            bool needRowKey = evidence != null || checkFinalized || pendingMap != null;
            bool representedLive = false;

            using var connection = CreateConnection();
            OpenConnection(connection);
            var db = connection.Handle!;

            const string sql = """
                SELECT id, process_name, app_name, start_time, end_time, duration
                FROM app_usage
                WHERE date = ?1 AND end_time IS NOT NULL
                ORDER BY process_name, start_time;
                """;

            int rc = raw.sqlite3_prepare_v2(db, sql, out var stmt);
            if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);

            try
            {
                rc = raw.sqlite3_bind_text(stmt, 1, dateString);
                if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);

                var interner = new Utf8StringInterner();
                var reportableCache = new Dictionary<string, string?>(32, StringComparer.Ordinal);
                var parseCache = new TimestampParseCache();

                while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                {
                    var processName = interner.Intern(raw.sqlite3_column_blob(stmt, 1));
                    var appSpan = raw.sqlite3_column_blob(stmt, 2);
                    var applicationName = !appSpan.IsEmpty
                        ? interner.Intern(appSpan)
                        : (raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_NULL ? processName : string.Empty);
                    var startSpan = raw.sqlite3_column_blob(stmt, 3);
                    var endSpan = raw.sqlite3_column_blob(stmt, 4);

                    ParseTimestampUtf8(startSpan, ref parseCache, out var dbStartTime, out var capturedStart, out _, out _, out var rawStart);
                    ParseTimestampUtf8(endSpan, ref parseCache, out var dbEndTime, out var capturedEnd, out _, out _, out var rawEnd);
                    (DateTimeOffset Start, DateTimeOffset End)? captured = capturedStart.HasValue && capturedEnd.HasValue
                        ? (capturedStart.Value, capturedEnd.Value)
                        : null;
                    double durationMs = raw.sqlite3_column_double(stmt, 5);
                    var duration = ComputeVisitDuration(durationMs, VisitSpan(captured, dbStartTime, dbEndTime));

                    StoredUsageSliceKey rowKey = default;
                    if (needRowKey)
                    {
                        rowKey = new StoredUsageSliceKey(
                            dateString,
                            processName,
                            rawStart ?? Encoding.UTF8.GetString(startSpan),
                            rawEnd ?? Encoding.UTF8.GetString(endSpan));
                        if (pendingMap != null && pendingMap.TryGetValue(rowKey, out int pendingIdx))
                            pendingMatched![pendingIdx] = true;
                        evidence?.Observe(rowKey, pending: false);
                    }

                    if (!reportableCache.TryGetValue(processName, out var normalizedProcess))
                    {
                        normalizedProcess = DashboardUsage.GetReportableProcessName(processName);
                        reportableCache[processName] = normalizedProcess;
                    }

                    bool addToChart = false;
                    if (normalizedProcess != null)
                    {
                        if (hourlyRecords != null)
                        {
                            bool positive = captured is { } iv ? iv.End > iv.Start : dbEndTime > dbStartTime;
                            if (positive)
                            {
                                hourlyRecords.Add(new AppUsageRecord
                                {
                                    Id = raw.sqlite3_column_int(stmt, 0),
                                    Date = dayDate,
                                    ProcessName = processName,
                                    ApplicationName = applicationName,
                                    StartTime = dbStartTime,
                                    EndTime = dbEndTime,
                                    CapturedInterval = captured,
                                    _accumulatedDuration = duration
                                });
                                addToChart = true;
                            }
                        }

                        if (duration > TimeSpan.Zero)
                        {
                            MergeGroupedRecord(processGroups, normalizedProcess, applicationName, date, dbStartTime, dbEndTime, duration, pendingKey: null);
                        }
                    }

                    if (checkFinalized && rowKey == finalizedKey!.Value)
                    {
                        representedLive = true;
                        representedOnChart |= addToChart;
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
                        var dbStartTime = slice.StartTime.LocalDateTime;
                        var dbEndTime = slice.EndTime.LocalDateTime;
                        (DateTimeOffset Start, DateTimeOffset End) captured = (slice.StartTime, slice.EndTime);
                        var duration = ComputeVisitDuration(slice.Duration.TotalMilliseconds, slice.EndTime - slice.StartTime);

                        evidence?.Observe(key, pending: true);

                        if (!reportableCache.TryGetValue(key.Process, out var normalizedProcess))
                        {
                            normalizedProcess = DashboardUsage.GetReportableProcessName(key.Process);
                            reportableCache[key.Process] = normalizedProcess;
                        }

                        bool addToChart = false;
                        if (normalizedProcess != null)
                        {
                            if (hourlyRecords != null && captured.End > captured.Start)
                            {
                                var visit = new AppUsageRecord
                                {
                                    Id = -1,
                                    Date = dayDate,
                                    ProcessName = key.Process,
                                    ApplicationName = slice.ApplicationName,
                                    StartTime = dbStartTime,
                                    EndTime = dbEndTime,
                                    CapturedInterval = captured,
                                    _accumulatedDuration = duration
                                };
                                hourlyRecords.Add(visit);
                                addToChart = true;
                            }

                            if (duration > TimeSpan.Zero)
                            {
                                MergeGroupedRecord(processGroups, normalizedProcess, slice.ApplicationName, date, dbStartTime, dbEndTime, duration,
                                    evidence != null ? key : null);
                            }
                        }

                        if (checkFinalized && key == finalizedKey!.Value)
                        {
                            representedLive = true;
                            representedOnChart |= addToChart;
                        }
                    }
                }

                if (representedLive) snapshot.Live!.MarkRepresented();
                return processGroups;
            }
            finally
            {
                stmt.Dispose();
            }
        }

        private static void MergeGroupedRecord(
            Dictionary<string, AppUsageRecord> groups,
            string normalizedProcess,
            string applicationName,
            DateTime date,
            DateTime startTime,
            DateTime endTime,
            TimeSpan duration,
            StoredUsageSliceKey? pendingKey)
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
                if (!app.EndTime.HasValue || endTime > app.EndTime.Value) app.EndTime = endTime;
            }

            app._accumulatedDuration += duration;
            if (pendingKey is { } key)
                (app.PendingReportKeys ??= []).Add(key);
        }

        public void PerformDatabaseMaintenance()
        {
            if (!_initializedSuccessfully)
            {
                Debug.WriteLine("Database not initialized, skipping maintenance");
                return;
            }

            using var connection = CreateConnection();
            OpenConnection(connection);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA optimize;";
            command.ExecuteNonQuery();
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    _connection?.Dispose();
                }
                _disposed = true;
            }
        }

        public List<AppUsageRecord> GetRawRecordsForDateRange(DateTime startDate, DateTime endDate)
            => ReadRawRecordsForDateRange(startDate, endDate, includeLastUpdated: true) ?? throw new InvalidOperationException("History storage is unavailable.");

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
            UsageSlice[]? pending = null,
            UsageReportSnapshot.LiveVisit? live = null,
            UsageReportEvidence? evidence = null,
            bool filterReportable = false,
            bool includeLastUpdated = false)
        {
            if (!IsDatabaseInitialized())
            {
                Debug.WriteLine("ERROR: Database not initialized in GetRawRecordsForDateRange");
                return null;
            }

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
                using var connection = CreateConnection();
                OpenConnection(connection);
                var db = connection.Handle!;

                // Uses idx_app_usage_date directly in date order without a SQLite temp B-tree.
                string cols = includeLastUpdated
                    ? "id, process_name, app_name, start_time, end_time, duration, is_focused, date, last_updated"
                    : "id, process_name, app_name, start_time, end_time, duration, is_focused, date";
                string filter = filterReportable ? " AND end_time IS NOT NULL" : string.Empty;
                string sql = $"SELECT {cols} FROM app_usage WHERE date >= ?1 AND date <= ?2{filter} ORDER BY date ASC;";

                int rc = raw.sqlite3_prepare_v2(db, sql, out var stmt);
                if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);

                try
                {
                    rc = raw.sqlite3_bind_text(stmt, 1, startDateStr);
                    if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);
                    rc = raw.sqlite3_bind_text(stmt, 2, endDateStr);
                    if (rc != raw.SQLITE_OK) ThrowSqliteError(db, rc);

                    var interner = new Utf8StringInterner();
                    var parseCache = new TimestampParseCache();
                    Dictionary<string, bool>? reportableCache = filterReportable
                        ? new Dictionary<string, bool>(32, StringComparer.Ordinal)
                        : null;

                    long lastDateKey = -1;
                    DateTime lastDateVal = default;
                    string lastDateString = string.Empty;
                    bool lastDateNeedsKey = false;
                    int dayStartIdx = 0;
                    bool dayOutOfOrder = false;

                    while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                    {
                        var dateSpan = raw.sqlite3_column_blob(stmt, 7);
                        DateTime rowDate;
                        string? rowDateText = null;
                        bool dateChanged;

                        if (dateSpan.Length == 10 && TryMakeDateKey10(dateSpan, out long dk))
                        {
                            if (dk == lastDateKey)
                            {
                                rowDate = lastDateVal;
                                dateChanged = false;
                            }
                            else
                            {
                                dateChanged = true;
                                if (dayOutOfOrder && records.Count - dayStartIdx > 1)
                                    SortSlice(sortKeys, records, dayStartIdx, records.Count - dayStartIdx);
                                dayStartIdx = records.Count;
                                dayOutOfOrder = false;

                                rowDate = ParseDate10OrFallback(dateSpan, out rowDateText);
                                lastDateKey = dk;
                                lastDateVal = rowDate;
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
                            rowDateText = Encoding.UTF8.GetString(dateSpan);
                            dateChanged = !string.Equals(rowDateText, lastDateString, StringComparison.Ordinal);
                            if (dateChanged)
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
                            else
                            {
                                rowDate = lastDateVal;
                            }
                        }

                        var processName = interner.Intern(raw.sqlite3_column_blob(stmt, 1));

                        // Fast skip for non-reportable rows when filtering and no evidence/live tracking needs the row.
                        bool reportable = true;
                        if (reportableCache != null)
                        {
                            if (!reportableCache.TryGetValue(processName, out reportable))
                            {
                                reportable = DashboardUsage.GetReportableProcessName(processName) != null;
                                reportableCache[processName] = reportable;
                            }
                            if (!reportable && !lastDateNeedsKey)
                                continue;
                        }

                        var startSpan = raw.sqlite3_column_blob(stmt, 3);
                        ParseTimestampUtf8(startSpan, ref parseCache, out var dbStartTime, out var capturedStart,
                            out long startWallTicks, out int startOffsetKey, out var rawStart);

                        var endSpan = raw.sqlite3_column_blob(stmt, 4);
                        bool endIsNull = endSpan.IsEmpty && !filterReportable && raw.sqlite3_column_type(stmt, 4) == raw.SQLITE_NULL;

                        DateTime? dbEndTime = null;
                        DateTimeOffset? capturedEnd = null;
                        string? rawEnd = null;
                        if (!endIsNull)
                        {
                            ParseTimestampUtf8(endSpan, ref parseCache, out var parsedEnd, out capturedEnd, out _, out _, out rawEnd);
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
                            if (checkFinalized && rowKey == finalizedKey!.Value && !isFocused && hasPositiveInterval)
                                live!.MarkRepresented();
                            evidence?.Observe(rowKey, pending: false);
                        }

                        if (filterReportable && (!reportable || isFocused || !hasPositiveInterval))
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
                            ParseTimestampUtf8(raw.sqlite3_column_blob(stmt, 8), ref parseCache, out var parsedUpd, out _, out _, out _, out _);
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
                        if (idx >= sortKeys.Length)
                        {
                            var grown = ArrayPool<RowSortKey>.Shared.Rent(sortKeys.Length * 2);
                            sortKeys.AsSpan(0, idx).CopyTo(grown);
                            ArrayPool<RowSortKey>.Shared.Return(sortKeys, clearArray: true);
                            sortKeys = grown;
                        }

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

                            if (reportableCache != null)
                            {
                                if (!reportableCache.TryGetValue(key.Process, out bool rep))
                                {
                                    rep = DashboardUsage.GetReportableProcessName(key.Process) != null;
                                    reportableCache[key.Process] = rep;
                                }
                                if (evidence != null) evidence.Observe(key, pending: true);
                                if (checkFinalized && key == finalizedKey!.Value && slice.EndTime > slice.StartTime)
                                    live!.MarkRepresented();
                                if (!rep) continue;
                            }
                            else
                            {
                                if (evidence != null) evidence.Observe(key, pending: true);
                                if (checkFinalized && key == finalizedKey!.Value && slice.EndTime > slice.StartTime)
                                    live!.MarkRepresented();
                            }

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
                            if (idx >= sortKeys.Length)
                            {
                                var grown = ArrayPool<RowSortKey>.Shared.Rent(sortKeys.Length * 2);
                                sortKeys.AsSpan(0, idx).CopyTo(grown);
                                ArrayPool<RowSortKey>.Shared.Return(sortKeys, clearArray: true);
                                sortKeys = grown;
                            }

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
                finally
                {
                    stmt.Dispose();
                }

                return records;
            }
            finally
            {
                ArrayPool<RowSortKey>.Shared.Return(sortKeys, clearArray: true);
            }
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
            }

            private Entry[] _entries;
            private int _count;

            public Utf8StringInterner()
            {
                _entries = new Entry[128];
                _count = 0;
            }

            public string Intern(ReadOnlySpan<byte> utf8)
            {
                if (utf8.IsEmpty) return string.Empty;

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
                            Grow();
                        return text;
                    }

                    if (entry.Hash == hash && utf8.SequenceEqual(entry.Bytes))
                        return entry.Value!;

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
                _cachedUtcHour = long.MinValue;
                _cachedHourSafe = false;
                _cachedHourOffsetTicks = 0;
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
            out string? rawText)
        {
            if (s.Length >= 19 &&
                s[4] == '-' && s[7] == '-' &&
                (s[10] == 'T' || s[10] == ' ') &&
                s[13] == ':' && s[16] == ':' &&
                TryParseDigits4(s, 0, out int y) &&
                TryParseDigits2(s, 5, out int mo) &&
                TryParseDigits2(s, 8, out int d) &&
                TryParseDigits2(s, 11, out int h) &&
                TryParseDigits2(s, 14, out int mi) &&
                TryParseDigits2(s, 17, out int se) &&
                y is >= 1 and <= 9999 &&
                mo is >= 1 and <= 12 &&
                d >= 1 && d <= DateTime.DaysInMonth(y, mo) &&
                h <= 23 && mi <= 59 && se <= 59)
            {
                long fracTicks = 0;
                int fracDigits = 0;
                int idx = 19;
                bool fracValid = true;
                if (idx < s.Length && s[idx] == '.')
                {
                    idx++;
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

                if (fracValid)
                {
                    long ticks = cache.GetDayTicks(y, mo, d)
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
                        rawText = Encoding.UTF8.GetString(s);
                        return;
                    }

                    byte tz = s[idx];
                    if (tz == 'Z' && idx + 1 == s.Length)
                    {
                        var dto = new DateTimeOffset(ticks, TimeSpan.Zero);
                        capturedOffset = dto;
                        parsedDateTime = cache.ToLocalDateTime(dto);
                        wallTicks = ticks;
                        offsetSortKey = 'Z' << 16;
                        rawText = (s[10] == 'T' && fracDigits == 7) ? null : Encoding.UTF8.GetString(s);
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
                            parsedDateTime = cache.ToLocalDateTime(dto);
                            wallTicks = ticks;
                            offsetSortKey = (tz << 16) | (oh << 8) | om;
                            rawText = (s[10] == 'T' && fracDigits == 7) ? null : Encoding.UTF8.GetString(s);
                            return;
                        }
                    }
                }
            }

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

            return deleteCommitted;
        }

#if !UNIT_TEST || LEDGER_TEST
        /// <summary>
        /// Gets detailed records for a date, optionally including live data
        /// (Replaces UsageAggregationService.GetDetailRecordsForDate)
        /// </summary>
        internal List<AppUsageRecord>? GetDetailRecordsWithLive(DateTime date, UsageReportSnapshot snapshot,
            List<AppUsageRecord>? hourlyRecords = null, bool requireHistory = false, bool onlyListIfMissing = false)
        {
            var open = snapshot.Live?.UnrepresentedRecord;
            var aggregated = GetGroupedRecordsForDate(date, snapshot, hourlyRecords, requireHistory, out bool representedOnChart);
            if (onlyListIfMissing && snapshot.Evidence?.HasMissing != true)
            {
                if (hourlyRecords != null && !representedOnChart && open != null)
                    AddHourlyLiveRecord(hourlyRecords, open);
                return null;
            }

            if (snapshot.Live?.UnrepresentedRecord is { } live && DashboardUsage.IsListed(live))
            {
                var normalizedLive = DashboardUsage.GetReportableProcessName(live.ProcessName);
                if (normalizedLive != null)
                {
                    if (!aggregated.TryGetValue(normalizedLive, out var app))
                    {
                        app = new AppUsageRecord
                        {
                            ProcessName = normalizedLive,
                            IsAggregate = true,
                            ApplicationName = live.ApplicationName,
                            Date = live.Date != default ? live.Date : date,
                            StartTime = live.StartTime
                        };
                        aggregated.Add(normalizedLive, app);
                    }

                    app._accumulatedDuration += live.Duration;
                    if (live.PendingReportKeys is { } keys) (app.PendingReportKeys ??= []).AddRange(keys);
                    if (live.StartTime < app.StartTime) app.StartTime = live.StartTime;
                    if (live.EndTime.HasValue && (!app.EndTime.HasValue || live.EndTime > app.EndTime)) app.EndTime = live.EndTime;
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
                start, end, snapshot.Pending, snapshot.Live, snapshot.Evidence,
                filterReportable: !includeAllStoredRows,
                includeLastUpdated: false);
            if (records == null) return null;
            if (includeAllStoredRows && onlyListIfMissing && snapshot.Evidence?.HasMissing != true)
            {
                var reportableCache = new Dictionary<string, bool>(32, StringComparer.Ordinal);
                records.RemoveAll(r =>
                {
                    if (r.IsFocused || !r.HasPositiveInterval) return true;
                    if (!reportableCache.TryGetValue(r.ProcessName, out bool rep))
                    {
                        rep = DashboardUsage.GetReportableProcessName(r.ProcessName) != null;
                        reportableCache[r.ProcessName] = rep;
                    }
                    return !rep;
                });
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
