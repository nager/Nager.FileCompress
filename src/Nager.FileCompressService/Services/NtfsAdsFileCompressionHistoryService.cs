using System.Globalization;
using System.Runtime.Versioning;
using System.Text;

namespace Nager.FileCompressService.Services
{
    /// <summary>
    /// Stores the compression history in an NTFS alternate data stream (<c>photo.jpg:nagerfilecompress</c>) of every processed file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Alternative to <see cref="SqliteFileCompressionHistoryService"/> (configuration <c>FileProcessor:HistoryStore = NtfsAds</c>).
    /// The information is attached to the file itself: it is kept when the file is renamed or moved on NTFS and when the service
    /// is reinstalled, but lost when the file is copied to a file system without alternate data streams (FAT32, exFAT, many cloud
    /// storages, ZIP archives). Requires NTFS (or an SMB share that supports streams).
    /// </para>
    /// <para>
    /// The stream contains the status, the size and the last write time of the file, so a changed file is processed again.
    /// A stream of an older version (empty) is trusted. Writing the stream does not change the last write time of the file.
    /// </para>
    /// <para>The streams can be removed with <c>tools/Remove-NagerFileCompressStream.ps1</c>.</para>
    /// </remarks>
    [SupportedOSPlatform("windows")]
    public class NtfsAdsFileCompressionHistoryService : IFileCompressionHistoryService
    {
        /// <summary>
        /// The name of the alternate data stream.
        /// </summary>
        public const string StreamName = "nagerfilecompress";

        private const string StatusCompressed = "compressed";
        private const string StatusSkipped = "skipped";

        /// <inheritdoc/>
        public Task<bool> IsCompressedAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            var streamPath = GetStreamPath(filePath);
            if (!File.Exists(streamPath))
            {
                return Task.FromResult(false);
            }

            var values = ParseStream(File.ReadAllText(streamPath, Encoding.UTF8));
            if (!values.TryGetValue("size", out var sizeText) ||
                !values.TryGetValue("lastWriteTimeUtcTicks", out var ticksText) ||
                !long.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ||
                !long.TryParse(ticksText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
            {
                // Empty stream of an older version without size and time
                return Task.FromResult(true);
            }

            var fileInfo = new FileInfo(filePath);
            return Task.FromResult(fileInfo.Length == size && fileInfo.LastWriteTimeUtc.Ticks == ticks);
        }

        /// <inheritdoc/>
        public Task MarkAsCompressedAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            this.WriteStream(filePath, StatusCompressed, reason: null);
            return Task.CompletedTask;
        }

        /// <inheritdoc/>
        public Task MarkAsSkippedAsync(
            string filePath,
            string reason,
            CancellationToken cancellationToken = default)
        {
            this.WriteStream(filePath, StatusSkipped, reason);
            return Task.CompletedTask;
        }

        /// <inheritdoc/>
        public Task UnmarkAsCompressedAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            var streamPath = GetStreamPath(filePath);
            if (File.Exists(streamPath))
            {
                PreserveFileState(filePath, () => File.Delete(streamPath));
            }

            return Task.CompletedTask;
        }

        private void WriteStream(string filePath, string status, string? reason)
        {
            // The state of the file when it was processed, a later change leads to a new processing
            var fileInfo = new FileInfo(filePath);

            var content = new StringBuilder()
                .Append("status=").Append(status).Append('\n')
                .Append("size=").Append(fileInfo.Length.ToString(CultureInfo.InvariantCulture)).Append('\n')
                .Append("lastWriteTimeUtcTicks=").Append(fileInfo.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\n')
                .Append("processedAtUtc=").Append(DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)).Append('\n');

            if (reason is not null)
            {
                content.Append("reason=").Append(reason.ReplaceLineEndings(" ")).Append('\n');
            }

            var streamPath = GetStreamPath(filePath);
            PreserveFileState(filePath, () => File.WriteAllText(streamPath, content.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)));
        }

        /// <summary>
        /// Writing a stream updates the last write time of the file and fails on read-only files:
        /// the write protection is removed for the operation, the time and the attributes are restored afterwards.
        /// </summary>
        private static void PreserveFileState(string filePath, Action action)
        {
            var attributes = File.GetAttributes(filePath);
            var lastWriteTimeUtc = File.GetLastWriteTimeUtc(filePath);
            var readOnly = attributes.HasFlag(FileAttributes.ReadOnly);

            if (readOnly)
            {
                File.SetAttributes(filePath, attributes & ~FileAttributes.ReadOnly);
            }

            try
            {
                action();
            }
            finally
            {
                File.SetLastWriteTimeUtc(filePath, lastWriteTimeUtc);
                File.SetAttributes(filePath, attributes);
            }
        }

        private static Dictionary<string, string> ParseStream(string content)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separatorIndex = line.IndexOf('=');
                if (separatorIndex > 0)
                {
                    values[line[..separatorIndex]] = line[(separatorIndex + 1)..];
                }
            }

            return values;
        }

        private static string GetStreamPath(string filePath)
        {
            return $"{Path.GetFullPath(filePath)}:{StreamName}";
        }
    }
}
