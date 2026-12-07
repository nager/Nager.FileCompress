using Microsoft.Extensions.Options;
using Nager.FileCompressService.Helpers;
using Nager.FileCompressService.Models;
using Nager.FileCompressService.Services;
using Quartz;

namespace Nager.FileCompressService.Jobs
{
    /// <summary>
    /// A Quartz.NET job that triggers the file compression service.
    /// </summary>
    /// <remarks>
    /// <see cref="DisallowConcurrentExecutionAttribute"/> prevents two runs from processing the same files at the same time,
    /// e.g. if a run takes longer than the schedule interval or the startup trigger overlaps with the daily trigger.
    /// </remarks>
    [DisallowConcurrentExecution]
    public class FileCompressJob : IJob
    {
        private readonly ILogger<FileCompressJob> _logger;
        private readonly IImageCompressionService _imageCompressService;
        private readonly FileProcessorOptions _fileProcessorOptions;

        /// <summary>
        /// Initializes a new instance of the <see cref="FileCompressJob"/> class.
        /// </summary>
        /// <param name="logger">The logger instance used for logging the job execution status.</param>
        /// <param name="imageCompressService">The service responsible for executing the file compression operations.</param>
        /// <param name="fileProcessorOptions">The file processor configuration.</param>
        public FileCompressJob(
            ILogger<FileCompressJob> logger,
            IImageCompressionService imageCompressService,
            IOptions<FileProcessorOptions> fileProcessorOptions)
        {
            this._logger = logger;
            this._imageCompressService = imageCompressService;
            this._fileProcessorOptions = fileProcessorOptions.Value;
        }

        /// <summary>
        /// Executes the job to process file compression asynchronously.
        /// </summary>
        /// <param name="context">The execution context provided by the Quartz scheduler.</param>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        public async Task Execute(IJobExecutionContext context)
        {
            if (this._logger.IsEnabled(LogLevel.Information))
            {
                this._logger.LogInformation("Job started at: {time}", DateTimeOffset.Now);
            }

            if (this._fileProcessorOptions.ImageOptimizer is null)
            {
                this._logger.LogError("No ImageOptimizer config available");
                return;
            }

            var sourceDirectory = this._fileProcessorOptions.SourceDirectory;
            if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
            {
                // e.g. a network drive that is not available (yet), retried on the next schedule
                this._logger.LogError("Source directory {SourceDirectory} does not exist or is not accessible", sourceDirectory);
                return;
            }

            try
            {
                var summaries = await this._imageCompressService.ProcessDirectoryAsync(
                    sourceDirectory,
                    0,
                    this._fileProcessorOptions.ImageOptimizer.FileExtensions,
                    context.CancellationToken);

                var totalSavingsSize = summaries.Sum(o => o.TotalSavingsSize);
                this._logger.LogInformation("Job done, {Mode} {TotalSaving}",
                    this._fileProcessorOptions.AnalyzeOnly ? "possible saving" : "saved",
                    FileSizeHelper.FormatBytes(totalSavingsSize));
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                this._logger.LogWarning("Job cancelled");
            }
            catch (Exception exception)
            {
                this._logger.LogError(exception, "Job failed");
            }
        }
    }
}
