using Microsoft.Data.Sqlite;

namespace Nager.FileCompressService.Services
{
    /// <summary>
    /// Stores the compression history in a SQLite database next to the executable.
    /// </summary>
    /// <remarks>
    /// Register this service as singleton, the database is initialized once in the constructor.
    /// </remarks>
    public class SqliteFileCompressionHistoryService : IFileCompressionHistoryService
    {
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

            using var command = connection.CreateCommand();

            // WAL allows readers and a writer at the same time (files are processed in parallel)
            command.CommandText = @"
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS CompressionHistory (
                FilePath TEXT PRIMARY KEY,
                CompressedAt TEXT NOT NULL
            );";

            command.ExecuteNonQuery();
        }

        /// <inheritdoc/>
        public async Task<bool> IsCompressedAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            await using var connection = new SqliteConnection(this._connectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(1) FROM CompressionHistory WHERE FilePath = $filePath;";
            command.Parameters.AddWithValue("$filePath", GetNormalizedPath(filePath));

            var result = await command.ExecuteScalarAsync(cancellationToken);
            return Convert.ToInt64(result) > 0;
        }

        /// <inheritdoc/>
        public async Task MarkAsCompressedAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            await using var connection = new SqliteConnection(this._connectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = connection.CreateCommand();
            // INSERT OR REPLACE verhindert Fehler, falls die Datei bereits als komprimiert markiert ist
            command.CommandText = @"
            INSERT OR REPLACE INTO CompressionHistory (FilePath, CompressedAt)
            VALUES ($filePath, $compressedAt);";

            command.Parameters.AddWithValue("$filePath", GetNormalizedPath(filePath));
            command.Parameters.AddWithValue("$compressedAt", DateTime.UtcNow.ToString("o"));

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
        /// Normalisiert den Dateipfad (z. B. absolute Pfade), damit Treffer eindeutig bleiben.
        /// </summary>
        private static string GetNormalizedPath(string filePath)
        {
            return Path.GetFullPath(filePath).ToLowerInvariant();
        }
    }
}
