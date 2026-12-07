namespace Nager.FileCompressService.Models
{
    /// <summary>
    /// Configuration options specifically tailored for tuning the image optimization and encoding engine.
    /// </summary>
    public class ImageOptimizer
    {
        /// <summary>
        /// Gets or sets the collection of file extensions targeted for processing (e.g., [ ".jpg", ".png" ]).
        /// </summary>
        /// <remarks>
        /// Comparisons using this filter are executed case-insensitively. A missing leading dot is added automatically.
        /// </remarks>
        public string[] FileExtensions { get; set; } = [];

        /// <summary>
        /// Gets or sets the compression quality level, ranging from 1 to 100.
        /// </summary>
        /// <value>
        /// An integer where higher values prioritize image quality and lower values optimize for maximum file size savings.
        /// </value>
        public int Quality { get; set; }

        /// <summary>
        /// Gets or sets the target output format for the optimized images (<c>jpeg</c> or <c>webp</c>, case-insensitive).
        /// </summary>
        public ImageOutputFormat? OutputFormat { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the original source files should be kept after successful compression.
        /// </summary>
        /// <value>
        /// <see langword="true"/> if original files should be preserved post-compression; otherwise, <see langword="false"/>.
        /// </value>
        public bool KeepOriginal { get; set; }

        /// <summary>
        /// Gets or sets the minimum storage saving (in percent) that must be reached before an optimized file is written.
        /// </summary>
        /// <value>
        /// A value between 0 and 100 (exclusive). The default is 20.
        /// </value>
        public double MinimumSavingsPercentage { get; set; } = 20;
    }
}
