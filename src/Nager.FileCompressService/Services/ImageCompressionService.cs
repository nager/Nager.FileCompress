using Microsoft.Extensions.Options;
using Nager.FileCompressService.Helpers;
using Nager.FileCompressService.Models;
using Nager.FileCompressService.Optimizer;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Nager.FileCompressService.Services
{
    /// <summary>
    /// Provides services for scanning directories and executing image compression and image optimization tasks.
    /// </summary>
    public class ImageCompressionService : IImageCompressionService
    {
        /// <summary>
        /// The suffix of the optimized file that is written next to the original.
        /// </summary>
        public const string OptimizedSuffix = "_optimized";

        private const string TemporaryFilePrefix = "~nfc-";
        private const string TemporaryFileExtension = ".tmp";
        private static readonly Lock PlacementLock = new();
        private static readonly Regex TemporaryFileNameRegex = new(@"^~nfc-[0-9a-f]{32}\.tmp$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // BMP is not listed: the libvips binaries of NetVips.Native have no BMP loader
        private static readonly HashSet<FileType> SupportedImageTypes =
        [
            FileType.Jpeg,
            FileType.Png,
            FileType.Gif,
            FileType.Webp,
            FileType.Tiff
        ];

        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        private readonly ILogger<ImageCompressionService> _logger;
        private readonly FileProcessorOptions _options;
        private readonly IImageOptimizer _imageOptimizer;
        private readonly IFileCompressionHistoryService _fileCompressionHistoryService;
        private readonly EnumerationOptions _enumerationOptions;

        /// <summary>
        /// Initializes a new instance of the <see cref="ImageCompressionService"/> class.
        /// </summary>
        /// <param name="logger">The logger instance used for tracking the processing execution.</param>
        /// <param name="options">The options accessor containing configuration for directory paths, parallelism, and compression criteria.</param>
        /// <param name="imageOptimizer">The optimization engine responsible for executing the compression algorithms.</param>
        /// <param name="fileCompressionHistoryService">The service that remembers which files were already processed.</param>
        public ImageCompressionService(
            ILogger<ImageCompressionService> logger,
            IOptions<FileProcessorOptions> options,
            IImageOptimizer imageOptimizer,
            IFileCompressionHistoryService fileCompressionHistoryService)
        {
            this._logger = logger;
            this._options = options.Value;
            this._imageOptimizer = imageOptimizer;
            this._fileCompressionHistoryService = fileCompressionHistoryService;

            this._enumerationOptions = new EnumerationOptions
            {
                MatchCasing = MatchCasing.CaseInsensitive,
                ReturnSpecialDirectories = false,
                IgnoreInaccessible = true, // Skips inaccessible folders without throwing an exception
                RecurseSubdirectories = false,
                // System: skips system files and folders (e.g. "System Volume Information")
                // ReparsePoint: never follow junctions/symbolic links out of the source directory (and avoids endless loops)
                AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
            };
        }

        /// <inheritdoc/>
        public async Task<CompressSummary[]> ProcessDirectoryAsync(
            string directoryPath,
            int currentDepth,
            string[] fileExtensions,
            CancellationToken cancellationToken = default)
        {
            var compressReports = new List<CompressSummary>();

            if (cancellationToken.IsCancellationRequested)
            {
                return [.. compressReports];
            }

            var compressSummaryFiles = await this.ProcessFilesAsync(directoryPath, fileExtensions, cancellationToken);
            compressReports.AddRange(compressSummaryFiles);

            foreach (var directory in this.GetSubDirectories(directoryPath))
            {
                var compressSummaryDirectory = await this.ProcessDirectoryAsync(directory, currentDepth + 1, fileExtensions, cancellationToken);
                compressReports.AddRange(compressSummaryDirectory);
            }

            if (currentDepth <= 2)
            {
                var totalSavingsSize = compressReports.Sum(o => o.TotalSavingsSize);
                var totalSourceSize = compressReports.Sum(o => o.TotalSourceSize);
                var savingsPercentage = totalSourceSize == 0
                    ? 0
                    : Math.Round((double)totalSavingsSize / totalSourceSize * 100, 2);

                var mode = this._options.AnalyzeOnly ? "possible saving" : "saved";

                if (savingsPercentage > 0)
                {
                    this._logger.LogInformation("L{CurrentDepth} {DirectoryPath} - {Mode} {TotalSaving} [{SavingsPercentage}%]", currentDepth, directoryPath, mode, FileSizeHelper.FormatBytes(totalSavingsSize), savingsPercentage);
                }
                else
                {
                    this._logger.LogInformation("L{CurrentDepth} {DirectoryPath} - no savings", currentDepth, directoryPath);
                }
            }

            return [.. compressReports];
        }

        private string[] GetSubDirectories(string directoryPath)
        {
            try
            {
                return [.. Directory.EnumerateDirectories(directoryPath, "*", this._enumerationOptions)];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                this._logger.LogWarning(exception, "{Method} - Cannot read sub directories of {DirectoryPath}", nameof(GetSubDirectories), directoryPath);
                return [];
            }
        }

        private string[] GetFiles(string directoryPath, string[] fileExtensions)
        {
            var normalizedExtensions = new HashSet<string>(
                fileExtensions
                    .Where(extension => !string.IsNullOrWhiteSpace(extension))
                    .Select(extension => extension.Trim())
                    .Select(extension => extension.StartsWith('.') ? extension : $".{extension}"),
                StringComparer.OrdinalIgnoreCase);

            try
            {
                // Materialize the list before processing: the processing creates and renames files in the same directory,
                // a lazy enumeration could otherwise return the freshly created files as well.
                return [.. Directory.EnumerateFiles(directoryPath, "*", this._enumerationOptions)
                    .Where(file => normalizedExtensions.Contains(Path.GetExtension(file)))
                    .Where(file => !Path.GetFileNameWithoutExtension(file).EndsWith(OptimizedSuffix, StringComparison.OrdinalIgnoreCase))];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                this._logger.LogWarning(exception, "{Method} - Cannot read files of {DirectoryPath}", nameof(GetFiles), directoryPath);
                return [];
            }
        }

        private async Task<CompressSummary[]> ProcessFilesAsync(
            string directoryPath,
            string[] fileExtensions,
            CancellationToken cancellationToken = default)
        {
            this._logger.LogDebug("{Method} - Process - {DirectoryPath}", nameof(ProcessFilesAsync), directoryPath);

            if (!this._options.AnalyzeOnly)
            {
                this.DeleteLeftoverTemporaryFiles(directoryPath);
            }

            var files = this.GetFiles(directoryPath, fileExtensions);
            if (files.Length == 0)
            {
                return [];
            }

            var fileReports = new ConcurrentBag<FileReport>();

            await Parallel.ForEachAsync(
                files,
                new ParallelOptions
                {
                    // The image engine decides how many files can be processed at the same time
                    MaxDegreeOfParallelism = GetMaxDegreeOfParallelism(this._options.MaxDegreeOfParallelism, this._imageOptimizer.MaxDegreeOfParallelism),
                    CancellationToken = cancellationToken,
                },
                async (filePath, cancellationToken) =>
                {
                    // CompressFileAsync never throws (except on cancellation), a single broken file must not stop the run
                    var fileReport = await this.CompressFileAsync(filePath, cancellationToken);
                    fileReports.Add(fileReport);
                });

            if (fileReports.IsEmpty)
            {
                return [];
            }

            var compressSummaryReports = fileReports
                .SelectMany(o => o.CompressResults)
                .GroupBy(o => o.CompressDescription)
                .Select(group => new CompressSummary
                {
                    Path = directoryPath,
                    CompressDescription = group.Key,
                    TotalSourceSize = group.Sum(r => r.SourceSize),
                    TotalCompressedSize = group.Sum(r => r.CompressedSize)
                })
                .OrderByDescending(summary => summary.TotalSavingsSize)
                .ToList();

            return [.. compressSummaryReports];
        }

        /// <summary>
        /// Gets the number of files that are processed at the same time.
        /// </summary>
        /// <param name="configuredMaxDegreeOfParallelism">
        /// The configured <see cref="FileProcessorOptions.MaxDegreeOfParallelism"/>: 0 lets the image engine decide,
        /// a greater value is used as upper limit (e.g. to keep CPU cores free for other applications).
        /// </param>
        /// <param name="engineMaxDegreeOfParallelism">The value of <see cref="IImageOptimizer.MaxDegreeOfParallelism"/>.</param>
        /// <returns>The number of files processed at the same time, at least 1.</returns>
        public static int GetMaxDegreeOfParallelism(int configuredMaxDegreeOfParallelism, int engineMaxDegreeOfParallelism)
        {
            var engineLimit = Math.Max(1, engineMaxDegreeOfParallelism);

            return configuredMaxDegreeOfParallelism > 0
                ? Math.Min(configuredMaxDegreeOfParallelism, engineLimit)
                : engineLimit;
        }

        /// <summary>
        /// Processes and compresses a single image file based on the configured compression strategy.
        /// </summary>
        /// <param name="filePath">The absolute path to the target image file.</param>
        /// <param name="cancellationToken">A token to monitor for cancellation requests during lengthy compression IO operations.</param>
        /// <returns>A <see cref="FileReport"/> containing details about the operation metrics and compression ratios.</returns>
        /// <remarks>
        /// <para>If <see cref="FileProcessorOptions.AnalyzeOnly"/> is active, the compression is only simulated in memory.</para>
        /// <para>
        /// Otherwise the optimized image is written to a temporary file with a unique name (<c>~nfc-{guid}.tmp</c>) in the same
        /// directory, so files with the same name but another extension (<c>photo.jpg</c>, <c>photo.jpeg</c>) never share a file.
        /// Then the temporary file is brought into place:
        /// </para>
        /// <list type="bullet">
        /// <item><see cref="ImageOptimizer.KeepOriginal"/>: renamed to <c>name_optimized.ext</c>.</item>
        /// <item>Same format: replaces the original with <see cref="File.Replace(string, string, string?, bool)"/>, which keeps
        /// the permissions, attributes and alternate data streams of the original on Windows.</item>
        /// <item>Format change: renamed to the original name with the new extension, the original is deleted only after that.</item>
        /// </list>
        /// <para>An existing file is never overwritten, except the original in the same format case.</para>
        /// </remarks>
        private async Task<FileReport> CompressFileAsync(
            string filePath,
            CancellationToken cancellationToken)
        {
            // Set as soon as this run writes a temporary file; it is removed in finally unless it was moved into place
            string? temporaryFilePath = null;
            var analyzeOnly = this._options.AnalyzeOnly;

            try
            {
                var directoryPath = Path.GetDirectoryName(filePath);
                var imageOptimizer = this._options.ImageOptimizer;
                if (string.IsNullOrWhiteSpace(directoryPath) ||
                    imageOptimizer?.OutputFormat is not ImageOutputFormat outputFormat)
                {
                    return CreateReport(filePath);
                }

                if (!analyzeOnly && await this._fileCompressionHistoryService.IsCompressedAsync(filePath, cancellationToken))
                {
                    return CreateReport(filePath);
                }

                var fileType = FileSignatureHelper.DetectFileType(filePath);
                if (!SupportedImageTypes.Contains(fileType))
                {
                    this._logger.LogWarning("{Method} - Ignore {FilePath}, unsupported file type {FileType}", nameof(CompressFileAsync), filePath, fileType);

                    if (!analyzeOnly)
                    {
                        await this._fileCompressionHistoryService.MarkAsSkippedAsync(filePath, $"Unsupported file type {fileType}", cancellationToken);
                    }

                    return CreateReport(filePath);
                }

                if (analyzeOnly)
                {
                    var stopwatch = Stopwatch.StartNew();
                    var analyzeResult = await this.CompressAsync(outputFormat, filePath, CreateTemporaryFilePath(directoryPath), analyzeOnly: true, cancellationToken);
                    stopwatch.Stop();

                    this._logger.LogDebug("{Method} - {FilePath}, {OutputFormat} compression time:{CompressionTime:0} ms", nameof(CompressFileAsync), filePath, outputFormat, stopwatch.Elapsed.TotalMilliseconds);

                    return CreateReport(filePath, analyzeResult);
                }

                var targetFilePath = GetTargetFilePath(filePath, fileType, outputFormat, imageOptimizer.KeepOriginal);
                var replaceOriginal = !imageOptimizer.KeepOriginal &&
                    string.Equals(Path.GetFullPath(targetFilePath), Path.GetFullPath(filePath), PathComparison);

                // Checked before the (expensive) compression, the result could not be used anyway
                if (!imageOptimizer.KeepOriginal && File.GetAttributes(filePath).HasFlag(FileAttributes.ReadOnly))
                {
                    // Not stored in the history: once the write protection is removed, the file is processed
                    this._logger.LogDebug("{Method} - Keep {FilePath}, the file is read-only", nameof(CompressFileAsync), filePath);
                    return CreateReport(filePath);
                }

                if (!replaceOriginal && File.Exists(targetFilePath))
                {
                    if (imageOptimizer.KeepOriginal)
                    {
                        // Usually the optimized file of an earlier run; skipped until the original changes
                        this._logger.LogInformation("{Method} - Skip {FilePath}, {TargetFilePath} already exists", nameof(CompressFileAsync), filePath, targetFilePath);
                        await this._fileCompressionHistoryService.MarkAsSkippedAsync(filePath, $"{Path.GetFileName(targetFilePath)} already exists", cancellationToken);
                    }
                    else
                    {
                        // Not stored in the history: once the conflict is resolved, the file is processed
                        this._logger.LogWarning("{Method} - Keep {FilePath}, target {TargetFilePath} already exists", nameof(CompressFileAsync), filePath, targetFilePath);
                    }

                    return CreateReport(filePath);
                }

                temporaryFilePath = CreateTemporaryFilePath(directoryPath);
                var compressResult = await this.CompressAsync(outputFormat, filePath, temporaryFilePath, analyzeOnly: false, cancellationToken);

                if (!compressResult.NewFileCreated)
                {
                    // Not worth it, remember the decision so the file is not processed again every night
                    await this._fileCompressionHistoryService.MarkAsCompressedAsync(filePath, cancellationToken);
                    return CreateReport(filePath, compressResult);
                }

                // On Linux/macOS the new file gets the permissions of the original
                CopyUnixFileMode(filePath, temporaryFilePath);

                if (replaceOriginal)
                {
                    // Same format: replace the original in a single step, the original stays untouched if this fails.
                    // On Windows File.Replace keeps the permissions (ACL), attributes, creation time and alternate data streams.
                    File.Replace(temporaryFilePath, filePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    temporaryFilePath = null;
                }
                else
                {
                    if (!TryMoveWithoutOverwrite(temporaryFilePath, targetFilePath))
                    {
                        // Created in the meantime, e.g. by a file with the same name and another extension
                        this._logger.LogWarning("{Method} - Keep {FilePath}, target {TargetFilePath} already exists", nameof(CompressFileAsync), filePath, targetFilePath);
                        return CreateReport(filePath, NoSavings(compressResult));
                    }

                    temporaryFilePath = null;

                    if (!imageOptimizer.KeepOriginal)
                    {
                        // Format change: the new file is in place, only now the original is deleted
                        File.Delete(filePath);
                    }
                }

                if (imageOptimizer.KeepOriginal)
                {
                    await this._fileCompressionHistoryService.MarkAsCompressedAsync(filePath, cancellationToken);
                }

                await this._fileCompressionHistoryService.MarkAsCompressedAsync(targetFilePath, cancellationToken);

                return CreateReport(filePath, compressResult);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidImageException exception)
            {
                // A broken image does not get better, skipped until the file changes
                this._logger.LogWarning("{Method} - Skip {FilePath}, {Error}", nameof(CompressFileAsync), filePath, exception.Message);

                if (!analyzeOnly)
                {
                    await this.TryMarkAsSkippedAsync(filePath, exception.Message, cancellationToken);
                }

                return CreateReport(filePath);
            }
            catch (Exception exception)
            {
                // e.g. a locked file, retried on the next run
                this._logger.LogError(exception, "{Method} - Error process image, path:{FilePath}", nameof(CompressFileAsync), filePath);
                return CreateReport(filePath);
            }
            finally
            {
                if (temporaryFilePath is not null)
                {
                    this.TryDeleteFile(temporaryFilePath);
                }
            }
        }

        private Task<CompressResult> CompressAsync(
            ImageOutputFormat outputFormat,
            string filePath,
            string outputFilePath,
            bool analyzeOnly,
            CancellationToken cancellationToken)
        {
            var imageOptimizer = this._options.ImageOptimizer!;

            return outputFormat switch
            {
                ImageOutputFormat.Webp => this._imageOptimizer.CompressWebpAsync(
                    filePath,
                    outputFilePath,
                    quality: imageOptimizer.Quality,
                    analyzeOnly: analyzeOnly,
                    minimumSavingsPercentage: imageOptimizer.MinimumSavingsPercentage,
                    cancellationToken: cancellationToken),
                ImageOutputFormat.Jpeg => this._imageOptimizer.CompressJpegAsync(
                    filePath,
                    outputFilePath,
                    quality: imageOptimizer.Quality,
                    analyzeOnly: analyzeOnly,
                    minimumSavingsPercentage: imageOptimizer.MinimumSavingsPercentage,
                    cancellationToken: cancellationToken),
                _ => throw new NotSupportedException($"Output format {outputFormat} is not supported")
            };
        }

        private static string GetTargetExtension(ImageOutputFormat outputFormat)
        {
            return outputFormat switch
            {
                ImageOutputFormat.Webp => ".webp",
                ImageOutputFormat.Jpeg => ".jpg",
                _ => throw new NotSupportedException($"Output format {outputFormat} is not supported")
            };
        }

        /// <summary>
        /// Gets the path the optimized file finally gets.
        /// <list type="bullet">
        /// <item>Keep original: <c>name_optimized.ext</c> next to the original.</item>
        /// <item>Same format: the original file name (including the spelling of its extension, e.g. <c>.JPEG</c>).</item>
        /// <item>Format change: the original file name with the extension of the new format.</item>
        /// </list>
        /// </summary>
        private static string GetTargetFilePath(string filePath, FileType sourceFileType, ImageOutputFormat outputFormat, bool keepOriginal)
        {
            var targetExtension = GetTargetExtension(outputFormat);

            if (keepOriginal)
            {
                var directoryPath = Path.GetDirectoryName(filePath) ?? string.Empty;
                return Path.Combine(directoryPath, $"{Path.GetFileNameWithoutExtension(filePath)}{OptimizedSuffix}{targetExtension}");
            }

            var sameFormat = (sourceFileType, outputFormat) switch
            {
                (FileType.Jpeg, ImageOutputFormat.Jpeg) => true,
                (FileType.Webp, ImageOutputFormat.Webp) => true,
                _ => false
            };

            return sameFormat
                ? filePath
                : Path.ChangeExtension(filePath, targetExtension);
        }

        private static string CreateTemporaryFilePath(string directoryPath)
        {
            return Path.Combine(directoryPath, $"{TemporaryFilePrefix}{Guid.NewGuid():N}{TemporaryFileExtension}");
        }

        private static bool TryMoveWithoutOverwrite(string sourceFilePath, string targetFilePath)
        {
            // File.Move without overwrite is not atomic on Linux/macOS (.NET checks for the target and renames afterwards),
            // two files moved to the same target at the same time could both succeed and the second one would replace the first.
            // The lock makes check and move one step for all files processed by this service.
            lock (PlacementLock)
            {
                if (File.Exists(targetFilePath))
                {
                    return false;
                }

                try
                {
                    File.Move(sourceFilePath, targetFilePath, overwrite: false);
                    return true;
                }
                catch (IOException) when (File.Exists(targetFilePath))
                {
                    // Created by another process in the meantime
                    return false;
                }
            }
        }

        private static void CopyUnixFileMode(string sourceFilePath, string targetFilePath)
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                File.SetUnixFileMode(targetFilePath, File.GetUnixFileMode(sourceFilePath));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // e.g. a network share without permission support, the default permissions are used
            }
        }

        /// <summary>
        /// Removes temporary files that were left behind by an aborted run (e.g. a power failure).
        /// </summary>
        private void DeleteLeftoverTemporaryFiles(string directoryPath)
        {
            string[] temporaryFiles;

            try
            {
                temporaryFiles = [.. Directory.EnumerateFiles(directoryPath, $"{TemporaryFilePrefix}*{TemporaryFileExtension}", this._enumerationOptions)
                    .Where(file => TemporaryFileNameRegex.IsMatch(Path.GetFileName(file)))];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return;
            }

            foreach (var temporaryFile in temporaryFiles)
            {
                this._logger.LogInformation("{Method} - Remove leftover temporary file {FilePath}", nameof(DeleteLeftoverTemporaryFiles), temporaryFile);
                this.TryDeleteFile(temporaryFile);
            }
        }

        private async Task TryMarkAsSkippedAsync(string filePath, string reason, CancellationToken cancellationToken)
        {
            try
            {
                await this._fileCompressionHistoryService.MarkAsSkippedAsync(filePath, reason, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                this._logger.LogError(exception, "{Method} - Cannot store {FilePath} in the history", nameof(TryMarkAsSkippedAsync), filePath);
            }
        }

        private static FileReport CreateReport(string filePath, CompressResult? compressResult = null)
        {
            return new FileReport
            {
                FilePath = filePath,
                CompressResults = compressResult is null ? [] : [compressResult]
            };
        }

        private static CompressResult NoSavings(CompressResult compressResult)
        {
            return new CompressResult
            {
                CompressDescription = compressResult.CompressDescription,
                SourceSize = compressResult.SourceSize,
                CompressedSize = compressResult.SourceSize,
                NewFileCreated = false
            };
        }

        private void TryDeleteFile(string filePath)
        {
            try
            {
                File.Delete(filePath);
            }
            catch (Exception exception)
            {
                this._logger.LogWarning(exception, "{Method} - Cannot remove temporary file {FilePath}", nameof(TryDeleteFile), filePath);
            }
        }
    }
}
