namespace Nager.FileCompressService.Models
{
    /// <summary>
    /// Configuration options for orchestrating the file discovery, parallelism, and compression service pipelines.
    /// </summary>
    public class FileProcessorOptions
    {
        /// <summary>
        /// The key name of the configuration section within appsettings.json used to bind these options.
        /// </summary>
        public const string SectionName = "FileProcessor";

        /// <summary>
        /// Gets or sets the upper limit of files that are processed at the same time.
        /// </summary>
        /// <value>
        /// 0 (default): the image engine decides (<see cref="Optimizer.IImageOptimizer.MaxDegreeOfParallelism"/>), e.g. libvips
        /// processes one file per CPU core. A greater value limits the parallelism further, e.g. to keep CPU cores free for other applications.
        /// It never raises the parallelism above the value of the image engine.
        /// </value>
        public int MaxDegreeOfParallelism { get; set; } = 0;

        /// <summary>
        /// Gets or sets the target directory path containing the source folders and image files to be optimized.
        /// </summary>
        public string SourceDirectory { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets a value indicating whether the service runs in a simulation mode (Dry Run).
        /// </summary>
        /// <value>
        /// <see langword="true"/> if the service should only benchmark and log potential savings without writing files or setting alternate data streams; 
        /// otherwise, <see langword="false"/>.
        /// </value>
        public bool AnalyzeOnly { get; set; } = true;

        /// <summary>
        /// Gets or sets where the service remembers which files were already processed.
        /// </summary>
        /// <value>
        /// <see cref="Models.HistoryStore.Sqlite"/> (default) or <see cref="Models.HistoryStore.NtfsAds"/> (Windows and NTFS only).
        /// </value>
        public HistoryStore HistoryStore { get; set; } = HistoryStore.Sqlite;

        /// <summary>
        /// Gets or sets the specific encoder configurations, target quality levels, and format outputs for the underlying image optimizer engine.
        /// </summary>
        public ImageOptimizer? ImageOptimizer { get; set; }
    }
}
