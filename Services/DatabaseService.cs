using Microsoft.Data.Sqlite;
using ScreenTimeTracker.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SQLitePCL;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json;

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
                var hadSidecars = HasDatabaseSidecars();
                var createDatabase = !databaseExists || IsDatabaseCorrupt();
                if (createDatabase)
                {
                    if (hadSidecars || HasDatabaseSidecars())
                        throw new IOException("Cannot replace or create a database while its journal files are present.");

                    if (databaseExists)
                    {
                        var backupPath = _dbPath + ".corrupt." + DateTime.Now.ToString("yyyyMMddHHmmss");
                        File.Move(_dbPath, backupPath);
                        Debug.WriteLine($"Moved corrupted database to: {backupPath}");
                    }
                }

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
                Debug.WriteLine($"Database initialization failed; entering degraded state: {ex.Message}");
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
            if (_ledgerFileId.HasValue && ReadFileId(connection) != _ledgerFileId)
            {
                SqliteConnection.ClearPool(connection);
                throw new IOException("The opened database is not the initialized ledger.");
            }

            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA busy_timeout = {busyTimeoutMilliseconds};";
            command.ExecuteNonQuery();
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

        internal int SchemaVersion
        {
            get
            {
                if (!_initializedSuccessfully)
                {
                    return 0;
                }

                using var connection = CreateConnection();
                OpenConnection(connection);
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA user_version;";
                var result = command.ExecuteScalar();
                return result != null ? Convert.ToInt32(result) : 0;
            }
        }

        internal string CurrentJournalMode
        {
            get
            {
                if (!_initializedSuccessfully)
                {
                    return string.Empty;
                }

                using var connection = CreateConnection();
                OpenConnection(connection);
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA journal_mode;";
                return command.ExecuteScalar()?.ToString() ?? string.Empty;
            }
        }

        public bool IsFirstRun()
        {
            if (!_initializedSuccessfully)
                return true;

            try
            {
                using var connection = CreateConnection();
                OpenConnection(connection);
                Debug.WriteLine("IsFirstRun: Opened database connection");
                
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM app_usage";
                var result = Convert.ToInt32(command.ExecuteScalar());
                
                Debug.WriteLine($"IsFirstRun: Found {result} records in database");
                
                return result == 0;
            }
            catch (Exception ex)
            {
                // If we can't query, assume it's first run
                Debug.WriteLine($"IsFirstRun failed: {ex.Message}");
                return true;
            }
        }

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
                var (hasDate, hasV2Columns) = ReadLedgerLayout(table!);
                if ((version == 1 && !hasDate) || (version == LatestSchemaVersion && !hasV2Columns))
                    throw new InvalidDataException($"Unrecognized ledger layout for schema version {version}.");

                originalV0 = version == 0 && !hasDate && !hasV2Columns;
                if (!hasDate)
                    Execute("ALTER TABLE app_usage ADD COLUMN date TEXT;");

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

                command.CommandText = "SELECT 1 FROM app_usage WHERE date IS NULL OR date = '' LIMIT 1;";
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

        private static (bool HasDate, bool HasV2Columns) ReadLedgerLayout(string table)
        {
            const string prefix = "CREATE TABLE APP_USAGE ( ";
            const string suffix = " )";
            if (!table.StartsWith(prefix, StringComparison.Ordinal) || !table.EndsWith(suffix, StringComparison.Ordinal))
                throw new InvalidDataException("Unrecognized app_usage table definition.");

            var columns = table[prefix.Length..^suffix.Length].Split(" , ").ToHashSet();
            string[] required = ["PROCESS_NAME TEXT NOT NULL", "APP_NAME TEXT", "START_TIME TEXT NOT NULL", "END_TIME TEXT", "DURATION INTEGER"];
            bool hasId = columns.Remove("ID INTEGER PRIMARY KEY") || columns.Remove("ID INTEGER PRIMARY KEY AUTOINCREMENT");
            bool hasDate = columns.Remove("DATE TEXT") || columns.Remove("DATE TEXT NOT NULL");
            bool hasFocus = columns.Remove("IS_FOCUSED INTEGER DEFAULT 0") || columns.Remove("IS_FOCUSED INTEGER");
            bool hasLastUpdated = columns.Remove("LAST_UPDATED TEXT");
            if (!hasId || !required.All(columns.Remove) || hasFocus != hasLastUpdated || columns.Count != 0)
                throw new InvalidDataException("Unrecognized fields in the app_usage table.");

            return (hasDate, hasFocus);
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

        public bool SaveSlice(UsageSlice slice)
        {
            var result = SaveSliceWithResult(slice);
            return result == PersistenceResult.Saved || result == PersistenceResult.DuplicateIgnored;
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
                command.Parameters.AddWithValue("@Duration", (long)slice.Duration.TotalMilliseconds);
                command.Parameters.AddWithValue("@IsFocused", 0);
                command.Parameters.AddWithValue("@LastUpdated", DateTime.UtcNow.ToString("o"));

                return command.ExecuteNonQuery() == 0 ? PersistenceResult.DuplicateIgnored : PersistenceResult.Saved;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is raw.SQLITE_READONLY or raw.SQLITE_CANTOPEN)
            {
                if (!_ledgerFileId.HasValue)
                {
                    _initializedSuccessfully = false;
                    return PersistenceResult.FatalFailure;
                }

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
                Debug.WriteLine($"Error saving usage slice: {ex.Message}");
                return PersistenceResult.FatalFailure;
            }
        }

        private static bool IsRetryableSqliteException(SqliteException ex)
        {
            return ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6;
        }

        /// <summary>
        /// Retrieves all app usage records for a specific date
        /// </summary>
        private List<AppUsageRecord> GetRecordsForDate(DateTime date, UsageReportSnapshot snapshot,
            List<AppUsageRecord>? hourlyRecords, bool requireHistory, out bool representedOnChart)
        {
            representedOnChart = false;
            if (!_initializedSuccessfully)
            {
                if (requireHistory) throw new InvalidOperationException("History storage is unavailable.");
                Debug.WriteLine("Database not initialized, skipping get records operation");
                return new List<AppUsageRecord>();
            }

            try
            {
                var dateString = date.ToString("yyyy-MM-dd");
                Debug.WriteLine($"Getting records for date: {dateString}");
                
                using var connection = CreateConnection();
                OpenConnection(connection);
                
                using var command = connection.CreateCommand();
                {
                    SetReportCommand(command, @"
                        SELECT id, process_name, app_name, start_time, end_time, duration, is_focused, last_updated
                        FROM app_usage
                        WHERE date = $date AND end_time IS NOT NULL
                        ORDER BY process_name, start_time;", snapshot.Pending);
                    command.Parameters.AddWithValue("$date", dateString);
                    
                    using (var reader = command.ExecuteReader())
                    {
                        var finalizedKey = snapshot.Live?.FinalizedKey;
                        bool representedLive = false;
                        // Dictionary to aggregate records with the same process name
                        var processGroups = new Dictionary<string, AppUsageRecord>(StringComparer.OrdinalIgnoreCase);
                        
                        while (reader.Read())
                        {
                            try
                            {
                                string processName = reader.GetString(reader.GetOrdinal("process_name"));
                                string applicationName = !reader.IsDBNull(reader.GetOrdinal("app_name")) ? reader.GetString(reader.GetOrdinal("app_name")) : processName;
                                var startText = reader.GetString(reader.GetOrdinal("start_time"));
                                var endText = reader.IsDBNull(reader.GetOrdinal("end_time")) ? null : reader.GetString(reader.GetOrdinal("end_time"));
                                var dbStartTime = DateTime.Parse(startText);
                                DateTime? dbEndTime = endText == null ? null : DateTime.Parse(endText);
                                var duration = AppUsageRecord.BoundVisitDuration(TimeSpan.FromMilliseconds(
                                    !reader.IsDBNull(reader.GetOrdinal("duration")) ? reader.GetInt64(reader.GetOrdinal("duration")) : 0));
                                bool isFocused = !reader.IsDBNull(reader.GetOrdinal("is_focused")) && reader.GetInt32(reader.GetOrdinal("is_focused")) == 1;
                                DateTime? lastUpdated = !reader.IsDBNull(reader.GetOrdinal("last_updated")) ? DateTime.Parse(reader.GetString(reader.GetOrdinal("last_updated"))) : null;
                                bool addToChart = hourlyRecords != null && !isFocused && dbEndTime > dbStartTime && IsHourlyProcess(processName);
                                if (addToChart)
                                {
                                    hourlyRecords!.Add(new AppUsageRecord
                                    {
                                        Id = reader.GetInt32(reader.GetOrdinal("id")),
                                        Date = date.Date,
                                        ProcessName = processName,
                                        ApplicationName = applicationName,
                                        StartTime = dbStartTime,
                                        EndTime = dbEndTime,
                                        _accumulatedDuration = duration
                                    });
                                }

                                if (processGroups.TryGetValue(processName, out var existingRecord))
                                {
                                    // Add the duration to the existing record
                                    existingRecord._accumulatedDuration += duration;
                                    // How to handle IsFocused and LastUpdated for merged records? Take the latest?
                                    if (lastUpdated.HasValue && (!existingRecord.LastUpdated.HasValue || lastUpdated.Value > existingRecord.LastUpdated.Value))
                                    {
                                        existingRecord.LastUpdated = lastUpdated;
                                        existingRecord.IsFocused = isFocused; // Assume focus state from the latest update within the group
                                    }
                                    if (dbStartTime < existingRecord.StartTime) existingRecord.StartTime = dbStartTime;
                                    if (!dbEndTime.HasValue || dbEndTime > existingRecord.EndTime)
                                        existingRecord.EndTime = dbEndTime;


                                    Debug.WriteLine($"Merged record: {processName}, total duration now: {existingRecord.Duration.TotalSeconds:F1}s, IsFocused: {existingRecord.IsFocused}");
                                }
                                else
                                {
                                    // Create a new record
                                    var record = new AppUsageRecord
                                    {
                                        Id = reader.GetInt32(reader.GetOrdinal("id")),
                                        IsAggregate = true,
                                        ProcessName = processName,
                                        ApplicationName = applicationName,
                                        Date = date, // Use date for the Date field
                                        StartTime = dbStartTime, // Use actual start time from database
                                        EndTime = dbEndTime,
                                        IsFocused = isFocused,
                                        LastUpdated = lastUpdated
                                    };
                                    
                                    record._accumulatedDuration = duration;
                                    
                                    // Add to our dictionary
                                    processGroups[processName] = record;
                                    existingRecord = record;
                                    Debug.WriteLine($"Added new record: {processName}, Duration: {record.Duration.TotalSeconds:F1}s, IsFocused: {record.IsFocused}");
                                }
                                if (finalizedKey is { } key && key.Matches(dateString, processName, startText, endText))
                                {
                                    representedLive = true;
                                    representedOnChart |= addToChart;
                                }
                                if (snapshot.Evidence is { } evidence && endText != null)
                                {
                                    var storageKey = new StoredUsageSliceKey(dateString, processName, startText, endText);
                                    bool pending = snapshot.Pending.Length > 0 && reader.GetBoolean(reader.FieldCount - 1);
                                    evidence.Observe(storageKey, pending);
                                    if (pending) (existingRecord.PendingReportKeys ??= []).Add(storageKey);
                                }
                            }
                            catch (Exception parseEx) when (!requireHistory)
                            {
                                Debug.WriteLine($"Error parsing record in GetRecordsForDate: {parseEx.Message}");
                            }
                        }
                        
                        // Convert dictionary values to our final list
                        if (representedLive) snapshot.Live!.MarkRepresented();
                        return processGroups.Values.ToList();
                    }
                }
            }
            catch (Exception ex) when (!requireHistory)
            {
                Debug.WriteLine($"Error getting records for date: {ex.Message}");
                return new List<AppUsageRecord>();
            }
        }

        /// <summary>
        /// Cleans up expired records (optional feature for data retention policy)
        /// </summary>
        public void CleanupExpiredRecords(int daysToKeep)
        {
            if (!_initializedSuccessfully)
            {
                Debug.WriteLine("Database not initialized, skipping cleanup operation");
                return;
            }

            SqliteTransaction? transaction = null;
            try
            {
                DateTime cutoffDate = DateTime.Now.AddDays(-daysToKeep).Date;
                string cutoffDateString = cutoffDate.ToString("yyyy-MM-dd");

                using var connection = CreateConnection();
                OpenConnection(connection);
                transaction = connection.BeginTransaction();

                string deleteSql = @"DELETE FROM app_usage WHERE date < @CutoffDate;";
                int rowsDeleted = 0;

                using (var command = new SqliteCommand(deleteSql, connection, transaction))
                {
                    command.Parameters.AddWithValue("@CutoffDate", cutoffDateString);
                    rowsDeleted = command.ExecuteNonQuery();
                }

                transaction.Commit(); // Commit transaction

                if (rowsDeleted > 0)
                {
                    using var vacuumCommand = connection.CreateCommand();
                    vacuumCommand.CommandText = "VACUUM;";
                    vacuumCommand.ExecuteNonQuery();
                }
            }
            catch (Exception)
            {
                try
                {
                    transaction?.Rollback(); // Rollback transaction on error
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>
        /// Performs database maintenance and integrity checks
        /// </summary>
        /// <returns>True if the database passes integrity checks</returns>
        public bool PerformDatabaseMaintenance()
        {
            if (!_initializedSuccessfully)
            {
                Debug.WriteLine("Database not initialized, skipping maintenance");
                return false;
            }
            
            try
            {
                using var connection = CreateConnection();
                OpenConnection(connection);
                bool integrityPassed = true;
                
                // Run integrity check
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA integrity_check;";
                    var resultObj = command.ExecuteScalar();
                    string? result = resultObj as string;
                    integrityPassed = result != null && result.Equals("ok", StringComparison.OrdinalIgnoreCase);
                    Debug.WriteLine($"Database integrity check: {result ?? "null"}");
                }
                
                // If check failed, try to recover
                if (!integrityPassed)
                {
                    Debug.WriteLine("Database integrity check failed, attempting recovery");
                    // Integrity check failed, we should try to repair if possible
                    // For SQLite, often the best approach is to make a new copy
                    // But for simplicity, we'll just run basic optimization commands
                }
                
                // Optimize the database
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA optimize;";
                    command.ExecuteNonQuery();
                    Debug.WriteLine("Database optimized");
                }
                
                // Analyze the database to improve query performance
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "ANALYZE;";
                    command.ExecuteNonQuery();
                    Debug.WriteLine("Database analyzed");
                }
                
                return integrityPassed;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error during database maintenance: {ex.Message}");
                return false;
            }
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
            => ReadRawRecordsForDateRange(startDate, endDate) ?? throw new InvalidOperationException("History storage is unavailable.");

        private List<AppUsageRecord>? ReadRawRecordsForDateRange(DateTime startDate, DateTime endDate, UsageSlice[]? pending = null,
            UsageReportSnapshot.LiveVisit? live = null, UsageReportEvidence? evidence = null)
        {
            try
            {
                // Ensure the database is initialized
                if (!IsDatabaseInitialized())
                {
                    System.Diagnostics.Debug.WriteLine($"ERROR: Database not initialized in GetRawRecordsForDateRange");
                    return null;
                }

                // Convert dates to the format stored in the database (YYYY-MM-DD)
                string startDateStr = startDate.ToString("yyyy-MM-dd");
                string endDateStr = endDate.ToString("yyyy-MM-dd");

                // Create SQL to get all records for the date range
                string sql = @"
                    SELECT id, process_name, app_name, start_time, end_time, duration, is_focused, last_updated, date
                    FROM app_usage
                    WHERE date >= @StartDate AND date <= @EndDate
                    ORDER BY date ASC, start_time ASC, process_name ASC;";

                List<AppUsageRecord> records = new List<AppUsageRecord>();

                // Use a new connection for safety, though the class member _connection should be managed (opened/closed) per method.
                using (var connection = CreateConnection())
                {
                    OpenConnection(connection);
                    using (var command = connection.CreateCommand())
                    {
                        SetReportCommand(command, sql, pending);
                        command.Parameters.AddWithValue("@StartDate", startDateStr);
                        command.Parameters.AddWithValue("@EndDate", endDateStr);

                        using (var reader = command.ExecuteReader())
                        {
                            var finalizedKey = live?.FinalizedKey;
                            while (reader.Read())
                            {
                                try
                                {
                                    var processName = reader.GetString(reader.GetOrdinal("process_name"));
                                    var startText = reader.GetString(reader.GetOrdinal("start_time"));
                                    var endText = reader.IsDBNull(reader.GetOrdinal("end_time")) ? null : reader.GetString(reader.GetOrdinal("end_time"));
                                    var dateText = reader.GetString(reader.GetOrdinal("date"));
                                    var record = new AppUsageRecord
                                    {
                                        Id = reader.GetInt32(reader.GetOrdinal("id")),
                                        ProcessName = processName,
                                        ApplicationName = !reader.IsDBNull(reader.GetOrdinal("app_name")) ? reader.GetString(reader.GetOrdinal("app_name")) : processName,
                                        StartTime = DateTime.Parse(startText),
                                        EndTime = endText == null ? null : DateTime.Parse(endText),
                                        _accumulatedDuration = TimeSpan.FromMilliseconds(!reader.IsDBNull(reader.GetOrdinal("duration")) ? reader.GetInt64(reader.GetOrdinal("duration")) : 0),
                                        IsFocused = !reader.IsDBNull(reader.GetOrdinal("is_focused")) && reader.GetInt32(reader.GetOrdinal("is_focused")) == 1,
                                        LastUpdated = !reader.IsDBNull(reader.GetOrdinal("last_updated")) ? DateTime.Parse(reader.GetString(reader.GetOrdinal("last_updated"))) : (DateTime?)null,
                                        Date = DateTime.Parse(dateText)
                                    };
                                    if (finalizedKey is { } key && !record.IsFocused && record.EndTime > record.StartTime &&
                                        key.Matches(dateText, processName, startText, endText))
                                        live!.MarkRepresented();
                                    if (evidence != null && endText != null)
                                    {
                                        var storageKey = new StoredUsageSliceKey(dateText, processName, startText, endText);
                                        bool isPending = pending is { Length: > 0 } && reader.GetBoolean(reader.FieldCount - 1);
                                        evidence.Observe(storageKey, isPending);
                                        if (isPending) record.PendingReportKeys = [storageKey];
                                    }
                                    records.Add(record);
                                }
                                catch (Exception ex)
                                {
                                    System.Diagnostics.Debug.WriteLine($"Error parsing record in GetRawRecordsForDateRange: {ex.Message} on row ID {reader.GetInt32(reader.GetOrdinal("id"))}");
                                    throw;
                                }
                            }
                        }
                    }
                }

                return records;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error in GetRawRecordsForDateRange: {ex.Message}");
                System.Diagnostics.Debug.WriteLine(ex.StackTrace);
                return null;
            }
        }

        private static void SetReportCommand(SqliteCommand command, string sql, UsageSlice[]? pending)
        {
            if (pending is not { Length: > 0 })
            {
                command.CommandText = sql;
                return;
            }

            var rows = pending.DistinctBy(s => s.StorageKey)
                .Select(s => new { date = s.StorageKey.Date, process = s.StorageKey.Process, app = s.ApplicationName,
                    start = s.StorageKey.Start, end = s.StorageKey.End, duration = (long)s.Duration.TotalMilliseconds });

            command.Parameters.AddWithValue("$pendingRows", JsonSerializer.Serialize(rows));
            command.CommandText = """
                WITH pending AS (
                    SELECT value ->> '$.date' AS date, value ->> '$.process' AS process_name,
                        value ->> '$.app' AS app_name, value ->> '$.start' AS start_time,
                        value ->> '$.end' AS end_time, value ->> '$.duration' AS duration
                    FROM json_each($pendingRows)
                ),
                report_usage AS (
                    SELECT id, date, process_name, app_name, start_time, end_time, duration, is_focused, last_updated, 0 AS report_pending
                    FROM app_usage
                    UNION ALL
                    SELECT -1, p.date, p.process_name, p.app_name, p.start_time, p.end_time, p.duration, 0, NULL, 1
                    FROM pending AS p
                    WHERE NOT EXISTS (
                        SELECT 1 FROM app_usage AS a
                        WHERE a.date = p.date AND a.process_name = p.process_name
                          AND a.start_time = p.start_time AND a.end_time = p.end_time AND a.end_time IS NOT NULL
                    )
                )
                """ + sql.Replace("FROM app_usage", ", report_pending FROM report_usage", StringComparison.Ordinal);
        }

        public List<AppUsageRecord> GetRecordsForDateRange(DateTime startDate, DateTime endDate)
        {
            // Reuse existing raw retrieval method. Caller is responsible for any aggregation.
            return GetRawRecordsForDateRange(startDate, endDate);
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
            catch (Exception ex)
            {
                Debug.WriteLine(deleteCommitted
                    ? $"Usage data deleted, but database compaction failed: {ex.Message}"
                    : $"Error deleting usage data: {ex.Message}");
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
            var dbRecords = GetRecordsForDate(date, snapshot, hourlyRecords, requireHistory, out bool representedOnChart);
            if (onlyListIfMissing && snapshot.Evidence?.HasMissing != true)
            {
                if (hourlyRecords != null && !representedOnChart && open != null)
                    AddHourlyLiveRecord(hourlyRecords, open);
                return null;
            }

            var aggregated = AggregateRecords(dbRecords, date);
            if (snapshot.Live?.UnrepresentedRecord is { } liveRecord)
            {
                var liveAggregated = AggregateRecords([liveRecord], date);
                
                foreach (var (processName, liveAggregate) in liveAggregated)
                {
                    if (snapshot.Evidence is { } evidence)
                        evidence.ListedOpenVisit = (processName, liveRecord.StartTime);
                    if (aggregated.TryGetValue(processName, out var existing))
                    {
                        existing._accumulatedDuration += liveAggregate.Duration;
                        existing.WindowHandle = liveAggregate.WindowHandle;
                        if (!string.IsNullOrEmpty(liveAggregate.WindowTitle)) existing.WindowTitle = liveAggregate.WindowTitle;
                    }
                    else
                    {
                        aggregated[processName] = liveAggregate;
                    }
                }
            }

            if (hourlyRecords != null && !representedOnChart && open != null)
                AddHourlyLiveRecord(hourlyRecords, open);
            return aggregated.Values.OrderByDescending(r => r.Duration.TotalSeconds).ToList();
        }

        internal List<AppUsageRecord>? GetDashboardRecordsWithLive(DateTime start, DateTime end, UsageReportSnapshot snapshot,
            bool includeAllStoredRows = false, bool onlyListIfMissing = false)
        {
            var records = ReadRawRecordsForDateRange(start, end, snapshot.Pending, snapshot.Live, snapshot.Evidence);
            if (records == null) return null;
            if (!includeAllStoredRows || (onlyListIfMissing && snapshot.Evidence?.HasMissing != true))
                records.RemoveAll(r => r.IsFocused || !(r.EndTime > r.StartTime) || !IsHourlyProcess(r.ProcessName));

            if (snapshot.Live?.UnrepresentedRecord is { } liveRecord)
                AddHourlyLiveRecord(records, liveRecord);

            return records;
        }

        private static void AddHourlyLiveRecord(List<AppUsageRecord> records, AppUsageRecord record)
        {
            var duration = record.Duration;
            if ((record.EndTime == null && duration.TotalSeconds < 5) || !IsHourlyProcess(record.ProcessName)) return;

            record.EndTime ??= record.StartTime + duration;
            records.Add(record);
        }

        #region Helper Methods

        /// <summary>
        /// Aggregates records by process name, merging durations and handling duplicates
        /// </summary>
        private static Dictionary<string, AppUsageRecord> AggregateRecords(IEnumerable<AppUsageRecord> records, DateTime? fallbackDate = null)
        {
            var aggregated = new Dictionary<string, AppUsageRecord>(StringComparer.OrdinalIgnoreCase);

            foreach (var rec in records)
            {
                if (rec.Duration.TotalSeconds < 5) continue;
                
                var temp = new AppUsageRecord { ProcessName = rec.ProcessName, WindowTitle = rec.WindowTitle };
                Helpers.ApplicationProcessingHelper.ProcessApplicationRecord(temp);
                var processName = temp.ProcessName;

                if (Models.ProcessFilter.ShouldIgnoreProcess(processName) ||
                    processName.Equals(System.Diagnostics.Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (aggregated.TryGetValue(processName, out var existing))
                {
                    if (rec.PendingReportKeys is { } keys)
                        (existing.PendingReportKeys ??= []).AddRange(keys);
                    existing._accumulatedDuration += rec.Duration;
                    if (rec.StartTime < existing.StartTime) existing.StartTime = rec.StartTime;
                    if (rec.EndTime.HasValue)
                    {
                        if (!existing.EndTime.HasValue || rec.EndTime > existing.EndTime) existing.EndTime = rec.EndTime;
                    }
                }
                else
                {
                    var newRecord = new AppUsageRecord
                    {
                        ProcessName = processName,
                        IsAggregate = true,
                        PendingReportKeys = rec.PendingReportKeys,
                        ApplicationName = rec.ApplicationName,
                        _accumulatedDuration = rec.Duration,
                        Date = rec.Date != default ? rec.Date : (fallbackDate ?? DateTime.Today),
                        StartTime = rec.StartTime,
                        EndTime = rec.EndTime,
                        WindowTitle = rec.WindowTitle
                    };
                    aggregated[processName] = newRecord;
                }
            }

            return aggregated;
        }

        #endregion
#endif

        private static bool IsHourlyProcess(string processName)
            => !ProcessFilter.ShouldIgnoreProcess(Helpers.ApplicationNameNormalizer.NormalizeProcessName(processName));

    }
} 
