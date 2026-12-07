using Nager.FileCompressService.Helpers;
using Nager.FileCompressService.Models;
using NetVips;
using VipsImage = NetVips.Image;

namespace Nager.FileCompressService.Optimizer
{
    /// <summary>
    /// An image optimization engine implementing <see cref="IImageOptimizer"/> based on libvips (via NetVips).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>The image is rotated according to its EXIF orientation; EXIF, XMP and ICC metadata are kept.</item>
    /// <item>JPEG is encoded with the mozjpeg optimizations (trellis quantization, optimized progressive scans).</item>
    /// <item>Truncated images are rejected (<see cref="InvalidImageException"/>) instead of being saved with a grey area.</item>
    /// <item>Animated or multi-page images (GIF, WebP, TIFF) are skipped, only their first frame could be encoded.</item>
    /// <item>Transparent areas become white when encoding to JPEG.</item>
    /// <item>Loaders that are not hardened against malicious files (e.g. SVG) are blocked.</item>
    /// <item>Every image is processed on one CPU core, the service processes one file per CPU core in parallel.</item>
    /// </list>
    /// The source file is read into memory, so no file handle stays open while the original is replaced afterwards.
    /// </remarks>
    public class NetVipsImageOptimizer : IImageOptimizer
    {
        private const long MinimumFileSize = 200;
        private static readonly double[] WhiteBackground = [255];

        private readonly ILogger<NetVipsImageOptimizer> _logger;

        static NetVipsImageOptimizer()
        {
            // Every file is processed exactly once, the operation cache would only hold memory and source buffers
            Cache.Max = 0;
            Cache.MaxFiles = 0;
            Cache.MaxMem = 0;

            // libvips would start a thread pool with one thread per CPU core for every image. For decoding, rotating and
            // encoding a photo almost all of the work runs on one core anyway (JPEG/WebP coding is sequential), so the
            // parallelism comes from processing several files at the same time (see MaxDegreeOfParallelism).
            // Measured with 4 cores and 12 photos (4000x3000): 1 file at a time with 4 libvips threads took 9.7 s (JPEG) / 12.6 s (WebP),
            // 4 files at a time with 1 libvips thread each took 2.8 s / 3.3 s.
            NetVips.NetVips.Concurrency = 1;

            // Defense in depth: loaders that are not hardened against malicious files (e.g. SVG via librsvg) are blocked.
            // The service only passes files with a JPEG, PNG, GIF, WebP or TIFF signature, all of them use trusted loaders.
            NetVips.NetVips.BlockUntrusted = true;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="NetVipsImageOptimizer"/> class.
        /// </summary>
        /// <param name="logger">The logger instance.</param>
        public NetVipsImageOptimizer(ILogger<NetVipsImageOptimizer> logger)
        {
            this._logger = logger;
        }

        /// <inheritdoc/>
        /// <remarks>libvips uses one thread per image (see the static constructor), so one file per CPU core is processed.</remarks>
        public int MaxDegreeOfParallelism => Environment.ProcessorCount;

        /// <summary>
        /// Gets the version of the loaded libvips library (e.g. <c>8.18.8</c>).
        /// </summary>
        /// <exception cref="DllNotFoundException">Thrown when the native libvips library cannot be loaded.</exception>
        public static string LibraryVersion => $"{NetVips.NetVips.Version(0)}.{NetVips.NetVips.Version(1)}.{NetVips.NetVips.Version(2)}";

        /// <inheritdoc/>
        public void OptimizeImage(string inputPath, string outputPath, int maxWidth, int maxHeight, int quality)
        {
            var sourceBytes = File.ReadAllBytes(inputPath);

            // Thumbnail applies the EXIF orientation and never upscales with Size.Down
            using var thumbnail = VipsImage.ThumbnailBuffer(
                sourceBytes,
                maxWidth,
                height: maxHeight,
                size: Enums.Size.Down,
                failOn: Enums.FailOn.Truncated);

            var encoded = EncodeJpeg(thumbnail, quality);
            File.WriteAllBytes(outputPath, encoded);
        }

        /// <inheritdoc/>
        public Task<CompressResult> CompressJpegAsync(
            string inputPath,
            string outputPath,
            int quality = 80,
            bool analyzeOnly = false,
            double minimumSavingsPercentage = CompressionHelper.DefaultMinimumSavingsPercentage,
            CancellationToken cancellationToken = default)
        {
            return this.CompressAsync(
                inputPath,
                outputPath,
                ImageOutputFormat.Jpeg,
                quality,
                $"Jpeg [{quality}%]",
                analyzeOnly,
                minimumSavingsPercentage,
                cancellationToken);
        }

        /// <inheritdoc/>
        public Task<CompressResult> CompressWebpAsync(
            string inputPath,
            string outputPath,
            int quality = 80,
            bool analyzeOnly = false,
            double minimumSavingsPercentage = CompressionHelper.DefaultMinimumSavingsPercentage,
            CancellationToken cancellationToken = default)
        {
            return this.CompressAsync(
                inputPath,
                outputPath,
                ImageOutputFormat.Webp,
                quality,
                $"Webp [{quality}%]",
                analyzeOnly,
                minimumSavingsPercentage,
                cancellationToken);
        }

        private async Task<CompressResult> CompressAsync(
            string inputPath,
            string outputPath,
            ImageOutputFormat outputFormat,
            int quality,
            string compressDescription,
            bool analyzeOnly,
            double minimumSavingsPercentage,
            CancellationToken cancellationToken)
        {
            var originalFileSize = new FileInfo(inputPath).Length;
            if (originalFileSize < MinimumFileSize)
            {
                return NoSavings(compressDescription, originalFileSize);
            }

            var sourceBytes = await File.ReadAllBytesAsync(inputPath, cancellationToken);

            byte[] encoded;

            try
            {
                // FailOn.Truncated: a truncated image must fail, by default libvips fills the missing part with grey
                using var image = VipsImage.NewFromBuffer(sourceBytes, failOn: Enums.FailOn.Truncated);

                var pageCount = GetPageCount(image);
                if (pageCount > 1)
                {
                    this._logger.LogInformation("{Method} - Skip {FilePath}, animated or multi-page image ({PageCount} pages)", nameof(CompressAsync), inputPath, pageCount);
                    return NoSavings(compressDescription, originalFileSize);
                }

                cancellationToken.ThrowIfCancellationRequested();

                // Physically rotate the image according to the EXIF orientation (the orientation tag is reset)
                using var rotated = image.Autorot();

                // libvips decodes lazily, decoding errors (e.g. a truncated file) occur while encoding
                encoded = outputFormat switch
                {
                    ImageOutputFormat.Jpeg => EncodeJpeg(rotated, quality),
                    ImageOutputFormat.Webp => rotated.WebpsaveBuffer(q: quality),
                    _ => throw new NotSupportedException($"Output format {outputFormat} is not supported")
                };
            }
            catch (VipsException exception)
            {
                throw new InvalidImageException($"The image cannot be processed: {exception.Message.Trim()}", exception);
            }

            using var encodedStream = new MemoryStream(encoded, writable: false);

            return await OptimizedImageWriter.WriteIfWorthwhileAsync(
                encodedStream,
                inputPath,
                outputPath,
                originalFileSize,
                compressDescription,
                analyzeOnly,
                minimumSavingsPercentage,
                cancellationToken);
        }

        private static byte[] EncodeJpeg(VipsImage image, int quality)
        {
            // JPEG has no transparency, by default libvips would use black as background
            using var flattened = image.HasAlpha()
                ? image.Flatten(background: WhiteBackground)
                : null;

            var source = flattened ?? image;

            // mozjpeg optimizations: about 7% smaller at the same visual quality, progressive scans save another 3-5%
            return source.JpegsaveBuffer(
                q: quality,
                optimizeCoding: true,
                interlace: true,
                trellisQuant: true,
                overshootDeringing: true,
                optimizeScans: true,
                quantTable: 3);
        }

        private static int GetPageCount(VipsImage image)
        {
            return image.GetTypeOf("n-pages") != IntPtr.Zero
                ? Convert.ToInt32(image.Get("n-pages"))
                : 1;
        }

        private static CompressResult NoSavings(string compressDescription, long originalFileSize)
        {
            return new CompressResult
            {
                CompressDescription = compressDescription,
                SourceSize = originalFileSize,
                CompressedSize = originalFileSize
            };
        }
    }
}
