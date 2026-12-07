using Microsoft.Data.Sqlite;
using Nager.FileCompressService.Services;

namespace Nager.FileCompressService.UnitTest
{
    [TestClass]
    public sealed class SqliteFileCompressionHistoryServiceTest
    {
        [TestCleanup]
        public void Cleanup()
        {
            // Pooled connections keep the database file open (Windows cannot delete the temporary directory)
            SqliteConnection.ClearAllPools();
        }

        [TestMethod]
        public async Task MarkedFile_IsProcessed_UntilItChanges()
        {
            using var temp = new TempDirectory();
            var filePath = temp.Combine("photo.jpg");
            await File.WriteAllBytesAsync(filePath, new byte[1_000]);
            var history = new SqliteFileCompressionHistoryService(temp.Combine("history.sqlite"));

            Assert.IsFalse(await history.IsCompressedAsync(filePath));

            await history.MarkAsCompressedAsync(filePath);
            Assert.IsTrue(await history.IsCompressedAsync(filePath));

            // Replaced by another photo with the same name
            await File.WriteAllBytesAsync(filePath, new byte[2_000]);
            Assert.IsFalse(await history.IsCompressedAsync(filePath));

            await history.MarkAsCompressedAsync(filePath);
            Assert.IsTrue(await history.IsCompressedAsync(filePath));

            // Same size, but changed
            File.SetLastWriteTimeUtc(filePath, File.GetLastWriteTimeUtc(filePath).AddHours(1));
            Assert.IsFalse(await history.IsCompressedAsync(filePath));

            await history.MarkAsCompressedAsync(filePath);
            File.Delete(filePath);
            Assert.IsFalse(await history.IsCompressedAsync(filePath));
        }

        [TestMethod]
        public async Task SkippedFile_IsProcessed_WithReason()
        {
            using var temp = new TempDirectory();
            var filePath = temp.Combine("broken.jpg");
            await File.WriteAllBytesAsync(filePath, new byte[1_000]);
            var dbPath = temp.Combine("history.sqlite");
            var history = new SqliteFileCompressionHistoryService(dbPath);

            await history.MarkAsSkippedAsync(filePath, "The image cannot be processed");

            Assert.IsTrue(await history.IsCompressedAsync(filePath));

            await using var connection = new SqliteConnection($"Data Source={dbPath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Status, Reason FROM CompressionHistory;";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.IsTrue(await reader.ReadAsync());
            Assert.AreEqual("skipped", reader.GetString(0));
            Assert.AreEqual("The image cannot be processed", reader.GetString(1));
        }

        [TestMethod]
        public async Task DatabaseOfOlderVersion_IsExtended_EntriesStayValid()
        {
            using var temp = new TempDirectory();
            var filePath = temp.Combine("photo.jpg");
            await File.WriteAllBytesAsync(filePath, new byte[1_000]);
            var dbPath = temp.Combine("history.sqlite");

            await using (var connection = new SqliteConnection($"Data Source={dbPath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = @"
                CREATE TABLE CompressionHistory (FilePath TEXT PRIMARY KEY, CompressedAt TEXT NOT NULL);
                INSERT INTO CompressionHistory (FilePath, CompressedAt) VALUES ($filePath, '2025-01-01T00:00:00.0000000Z');";
                command.Parameters.AddWithValue("$filePath", Path.GetFullPath(filePath).ToLowerInvariant());
                await command.ExecuteNonQueryAsync();
            }

            var history = new SqliteFileCompressionHistoryService(dbPath);

            // Without size and time the entry of the older version is trusted
            Assert.IsTrue(await history.IsCompressedAsync(filePath));

            // A new entry stores size and time
            await history.MarkAsCompressedAsync(filePath);
            await File.WriteAllBytesAsync(filePath, new byte[2_000]);
            Assert.IsFalse(await history.IsCompressedAsync(filePath));

            // Opening the extended database again works
            _ = new SqliteFileCompressionHistoryService(dbPath);
        }

        [TestMethod]
        public async Task UnmarkedFile_IsNotProcessed()
        {
            using var temp = new TempDirectory();
            var filePath = temp.Combine("photo.jpg");
            await File.WriteAllBytesAsync(filePath, new byte[1_000]);
            var history = new SqliteFileCompressionHistoryService(temp.Combine("history.sqlite"));

            await history.MarkAsCompressedAsync(filePath);
            await history.UnmarkAsCompressedAsync(filePath);

            Assert.IsFalse(await history.IsCompressedAsync(filePath));
        }
    }
}
