using Microsoft.Data.Sqlite;

namespace Nager.FileCompressService.Services
{
    /// <summary>
    /// Stores the compression history in a SQLite database next to the executable.
    /// </summary>
    /// <remarks>
    /// <para>Register this service as singleton, the database is initialized once in the constructor.</para>
    /// <para>
    /// Besides the path, the size and the last write time of the file are stored. If one of them changes
    /// (e.g. the file was replaced by a new photo with the same name), the file is processed again.
    /// Entries of older versions without size and time stay valid.
    /// </para>
    /// </remarks>
    public class SqliteFileCompressionHistoryService : IFileCompressionHistoryService
    {
        private const string StatusCompressed = "compressed";
        private const string StatusSkipped = "skipped";

        private readonly string _connectionString;

        /// <summary>
        /// Initializes a new instance using <c>compression_history.sqlite</c> in the application directory.
        /// </summary>
        public SqliteFileCompressionHistoryService()
            : this(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "compression_history.sqlite"))
        {
        }

        /// <summary>
        /// Initializes a new instance using the given database file.
        /// </summary>
        /// <param name="dbPath">The path of the SQLite database file.</param>
        public SqliteFileCompressionHistoryService(string dbPath)
        {
            this._connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                DefaultTimeout = 60 // Seconds to wait for a lock held by a parallel writer
            }.ToString();

            this.InitializeDatabase();
        }

        private void InitializeDatabase()
        {
            using var connection = new SqliteConnection(this._connectionString);
            connection.Open();

            using (var command = connection.CreateCommand())
            {
                // WAL allows readers and a writer at the same time (files are processed in parallel)
                command.CommandText = @"
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS CompressionHistory (
                    FilePath TEXT PRIMARY KEY,
                    CompressedAt TEXT NOT NULL
                );";

                command.ExecuteNonQuery();
            }

            // Columns added after the first version, existing databases are extended
            var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT name FROM pragma_table_info('CompressionHistory');";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    existingColumns.Add(reader.GetString(0));
                }
            }

            (string Name, string Type)[] columns =
            [
                ("FileSize", "INTEGER"),
                ("LastWriteTimeUtcTicks", "INTEGER"),
                ("Status", "TEXT"),
                ("Reason", "TEXT")
            ];

            foreach (var column in columns.Where(column => !existingColumns.Contains(column.Name)))
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"ALTER TABLE CompressionHistory ADD COLUMN {column.Name} {column.Type};";
                command.ExecuteNonQuery();
            }
        }

        /// <inheritdoc/>
        public async Task<bool> IsCompressedAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            await using var connection = new SqliteConnection(this._connectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT FileSize, LastWriteTimeUtcTicks FROM CompressionHistory WHERE FilePath = $filePath;";
            command.Parameters.AddWithValue("$filePath", GetNormalizedPath(filePath));

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return false;
            }

            if (reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                // Entry of an older version without size and time
                return true;
            }

            var fileInfo = new FileInfo(filePath);
            if (!fileInfo.Exists)
            {
                return false;
            }

            return fileInfo.Length == reader.GetInt64(0) &&
                fileInfo.LastWriteTimeUtc.Ticks == reader.GetInt64(1);
        }

        /// <inheritdoc/>
        public Task MarkAsCompressedAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            return this.MarkAsync(filePath, StatusCompressed, reason: null, cancellationToken);
        }

        /// <inheritdoc/>
        public Task MarkAsSkippedAsync(
            string filePath,
            string reason,
            CancellationToken cancellationToken = default)
        {
            return this.MarkAsync(filePath, StatusSkipped, reason, cancellationToken);
        }

        private async Task MarkAsync(
            string filePath,
            string status,
            string? reason,
            CancellationToken cancellationToken)
        {
            // The state of the file when it was processed, a later change leads to a new processing
            var fileInfo = new FileInfo(filePath);

            await using var connection = new SqliteConnection(this._connectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = connection.CreateCommand();
            // INSERT OR REPLACE updates the entry if the file was processed before
            command.CommandText = @"
            INSERT OR REPLACE INTO CompressionHistory (FilePath, CompressedAt, FileSize, LastWriteTimeUtcTicks, Status, Reason)
            VALUES ($filePath, $compressedAt, $fileSize, $lastWriteTimeUtcTicks, $status, $reason);";

            command.Parameters.AddWithValue("$filePath", GetNormalizedPath(filePath));
            command.Parameters.AddWithValue("$compressedAt", DateTime.UtcNow.ToString("o"));
            command.Parameters.AddWithValue("$fileSize", fileInfo.Exists ? (object)fileInfo.Length : DBNull.Value);
            command.Parameters.AddWithValue("$lastWriteTimeUtcTicks", fileInfo.Exists ? (object)fileInfo.LastWriteTimeUtc.Ticks : DBNull.Value);
            command.Parameters.AddWithValue("$status", status);
            command.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <inheritdoc/>
        public async Task UnmarkAsCompressedAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            await using var connection = new SqliteConnection(this._connectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM CompressionHistory WHERE FilePath = $filePath;";
            command.Parameters.AddWithValue("$filePath", GetNormalizedPath(filePath));

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <summary>
        /// Normalizes the file path (absolute, lower case), so the same file always gets the same key.
        /// </summary>
        private static string GetNormalizedPath(string filePath)
        {
            return Path.GetFullPath(filePath).ToLowerInvariant();
        }
    }
}
