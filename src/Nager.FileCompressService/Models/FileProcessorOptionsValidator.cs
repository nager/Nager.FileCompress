using Microsoft.Extensions.Options;

namespace Nager.FileCompressService.Models
{
    /// <summary>
    /// Validates <see cref="FileProcessorOptions"/> at service startup, so a broken configuration fails fast
    /// instead of silently doing nothing (e.g. an unknown output format or a quality of 0).
    /// </summary>
    public class FileProcessorOptionsValidator : IValidateOptions<FileProcessorOptions>
    {
        /// <inheritdoc/>
        public ValidateOptionsResult Validate(string? name, FileProcessorOptions options)
        {
            var failures = new List<string>();

            if (string.IsNullOrWhiteSpace(options.SourceDirectory))
            {
                failures.Add($"{FileProcessorOptions.SectionName}:SourceDirectory must be set.");
            }

            if (options.MaxDegreeOfParallelism < 0)
            {
                failures.Add($"{FileProcessorOptions.SectionName}:MaxDegreeOfParallelism must be 0 (auto) or greater.");
            }

            if (!Enum.IsDefined(options.HistoryStore))
            {
                failures.Add($"{FileProcessorOptions.SectionName}:HistoryStore must be 'Sqlite' or 'NtfsAds'.");
            }
            else if (options.HistoryStore == HistoryStore.NtfsAds && !OperatingSystem.IsWindows())
            {
                // On other systems "photo.jpg:nagerfilecompress" would be created as a separate file
                failures.Add($"{FileProcessorOptions.SectionName}:HistoryStore 'NtfsAds' is only supported on Windows.");
            }

            var imageOptimizer = options.ImageOptimizer;
            if (imageOptimizer is null)
            {
                failures.Add($"{FileProcessorOptions.SectionName}:ImageOptimizer section is missing.");
                return ValidateOptionsResult.Fail(failures);
            }

            if (imageOptimizer.FileExtensions is null ||
                imageOptimizer.FileExtensions.Length == 0 ||
                imageOptimizer.FileExtensions.Any(string.IsNullOrWhiteSpace))
            {
                failures.Add($"{FileProcessorOptions.SectionName}:ImageOptimizer:FileExtensions must contain at least one non-empty extension.");
            }

            if (imageOptimizer.Quality is < 1 or > 100)
            {
                failures.Add($"{FileProcessorOptions.SectionName}:ImageOptimizer:Quality must be between 1 and 100 (current: {imageOptimizer.Quality}).");
            }

            if (imageOptimizer.OutputFormat is null || !Enum.IsDefined(imageOptimizer.OutputFormat.Value))
            {
                failures.Add($"{FileProcessorOptions.SectionName}:ImageOptimizer:OutputFormat must be 'jpeg' or 'webp'.");
            }

            if (imageOptimizer.MinimumSavingsPercentage is < 0 or >= 100)
            {
                failures.Add($"{FileProcessorOptions.SectionName}:ImageOptimizer:MinimumSavingsPercentage must be between 0 and 100 (current: {imageOptimizer.MinimumSavingsPercentage}).");
            }

            return failures.Count > 0
                ? ValidateOptionsResult.Fail(failures)
                : ValidateOptionsResult.Success;
        }
    }
}
