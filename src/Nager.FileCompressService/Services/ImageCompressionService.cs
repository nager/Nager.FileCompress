using Microsoft.Extensions.Options;
using Nager.FileCompressService.Helpers;
using Nager.FileCompressService.Models;
using Nager.FileCompressService.Optimizer;
using System.Collections.Concurrent;
using System.Diagnostics;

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

        private static readonly HashSet<FileType> SupportedImageTypes =
        [
            FileType.Jpeg,
            FileType.Png,
            FileType.Gif,
            FileType.Bmp,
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

            var files = this.GetFiles(directoryPath, fileExtensions);
            if (files.Length == 0)
            {
                return [];
            }

            var maxDegreeOfParallelism = this._options.MaxDegreeOfParallelism == 0 ? Environment.ProcessorCount : this._options.MaxDegreeOfParallelism;
            var fileReports = new ConcurrentBag<FileReport>();

            await Parallel.ForEachAsync(
                files,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = maxDegreeOfParallelism,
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
        /// Processes and compresses a single image file based on the configured compression strategy.
        /// </summary>
        /// <param name="filePath">The absolute path to the target image file.</param>
        /// <param name="cancellationToken">A token to monitor for cancellation requests during lengthy compression IO operations.</param>
        /// <returns>A <see cref="FileReport"/> containing details about the operation metrics and compression ratios.</returns>
        /// <remarks>
        /// <para>If <see cref="FileProcessorOptions.AnalyzeOnly"/> is active, the compression is only simulated in memory.</para>
        /// <para>
        /// Otherwise the optimized image is written next to the original (<c>name_optimized.ext</c>). If
        /// <see cref="ImageOptimizer.KeepOriginal"/> is <see langword="false"/>, the original is replaced afterwards:
        /// if the format does not change, the optimized file atomically replaces the original under the original file name;
        /// if the format changes, the optimized file gets the original name with the new extension and the original is deleted
        /// only after that rename succeeded. An existing file with that name is never overwritten.
        /// </para>
        /// </remarks>
        private async Task<FileReport> CompressFileAsync(
            string filePath,
            CancellationToken cancellationToken)
        {
            // Set as soon as this run has written an optimized file that still has to be moved or kept;
            // if processing stops before that, the file is removed again in finally.
            string? pendingOptimizedFilePath = null;

            try
            {
                var directoryPath = Path.GetDirectoryName(filePath);
                var imageOptimizer = this._options.ImageOptimizer;
                if (string.IsNullOrWhiteSpace(directoryPath) ||
                    imageOptimizer?.OutputFormat is not ImageOutputFormat outputFormat)
                {
                    return new FileReport { FilePath = filePath };
                }

                var fileType = FileSignatureHelper.DetectFileType(filePath);
                if (!SupportedImageTypes.Contains(fileType))
                {
                    this._logger.LogWarning("{Method} - Ignore {FilePath}, unsupported file type {FileType}", nameof(CompressFileAsync), filePath, fileType);
                    return new FileReport { FilePath = filePath };
                }

                var fileName = Path.GetFileNameWithoutExtension(filePath);
                var targetExtension = GetTargetExtension(outputFormat);
                var optimizedFilePath = Path.Combine(directoryPath, $"{fileName}{OptimizedSuffix}{targetExtension}");

                if (this._options.AnalyzeOnly)
                {
                    var stopwatch = Stopwatch.StartNew();
                    var analyzeResult = await this.CompressAsync(outputFormat, filePath, optimizedFilePath, analyzeOnly: true, cancellationToken);
                    stopwatch.Stop();

                    this._logger.LogDebug("{Method} - {FilePath}, {OutputFormat} compression time:{CompressionTime:0} ms", nameof(CompressFileAsync), filePath, outputFormat, stopwatch.Elapsed.TotalMilliseconds);

                    return new FileReport
                    {
                        FilePath = filePath,
                        CompressResults = [analyzeResult]
                    };
                }

                if (await this._fileCompressionHistoryService.IsCompressedAsync(filePath, cancellationToken))
                {
                    return new FileReport { FilePath = filePath };
                }

                var compressResult = await this.CompressAsync(outputFormat, filePath, optimizedFilePath, analyzeOnly: false, cancellationToken);

                if (!compressResult.NewFileCreated)
                {
                    // Not worth it, remember the decision so the file is not processed again every night
                    await this._fileCompressionHistoryService.MarkAsCompressedAsync(filePath, cancellationToken);

                    return new FileReport
                    {
                        FilePath = filePath,
                        CompressResults = [compressResult]
                    };
                }

                pendingOptimizedFilePath = optimizedFilePath;

                if (imageOptimizer.KeepOriginal)
                {
                    pendingOptimizedFilePath = null;
                    await this._fileCompressionHistoryService.MarkAsCompressedAsync(filePath, cancellationToken);
                    await this._fileCompressionHistoryService.MarkAsCompressedAsync(optimizedFilePath, cancellationToken);

                    return new FileReport
                    {
                        FilePath = filePath,
                        CompressResults = [compressResult]
                    };
                }

                var finalFilePath = GetFinalFilePath(filePath, fileType, outputFormat);

                if (string.Equals(Path.GetFullPath(finalFilePath), Path.GetFullPath(filePath), PathComparison))
                {
                    // Same format: replace the original in a single step, the original stays untouched if this fails
                    File.Move(optimizedFilePath, filePath, overwrite: true);
                    pendingOptimizedFilePath = null;
                }
                else
                {
                    if (File.Exists(finalFilePath))
                    {
                        this._logger.LogWarning("{Method} - Keep {FilePath}, target {FinalFilePath} already exists", nameof(CompressFileAsync), filePath, finalFilePath);

                        // The optimized file is removed in finally, the original stays untouched, retried on the next run
                        return new FileReport
                        {
                            FilePath = filePath,
                            CompressResults = [NoSavings(compressResult)]
                        };
                    }

                    // Format change: first bring the new file into place, only then delete the original
                    File.Move(optimizedFilePath, finalFilePath, overwrite: false);
                    pendingOptimizedFilePath = null;

                    File.Delete(filePath);
                }

                await this._fileCompressionHistoryService.MarkAsCompressedAsync(finalFilePath, cancellationToken);

                return new FileReport
                {
                    FilePath = filePath,
                    CompressResults = [compressResult]
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                this._logger.LogError(exception, "{Method} - Error process image, path:{FilePath}", nameof(CompressFileAsync), filePath);
                return new FileReport { FilePath = filePath };
            }
            finally
            {
                if (pendingOptimizedFilePath is not null)
                {
                    this.TryDeleteFile(pendingOptimizedFilePath);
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
        /// Gets the path the optimized file gets when the original is replaced.
        /// The original file name (including the spelling of its extension, e.g. <c>.JPEG</c>) is kept
        /// if the format does not change; otherwise the extension of the new format is used.
        /// </summary>
        private static string GetFinalFilePath(string filePath, FileType sourceFileType, ImageOutputFormat outputFormat)
        {
            var sameFormat = (sourceFileType, outputFormat) switch
            {
                (FileType.Jpeg, ImageOutputFormat.Jpeg) => true,
                (FileType.Webp, ImageOutputFormat.Webp) => true,
                _ => false
            };

            return sameFormat
                ? filePath
                : Path.ChangeExtension(filePath, GetTargetExtension(outputFormat));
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
