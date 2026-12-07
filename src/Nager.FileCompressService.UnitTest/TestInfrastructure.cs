using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nager.FileCompressService.Models;
using Nager.FileCompressService.Optimizer;
using Nager.FileCompressService.Services;
using NetVips;
using System.Collections.Concurrent;
using VipsImage = NetVips.Image;

namespace Nager.FileCompressService.UnitTest
{
    /// <summary>
    /// A temporary directory that is deleted on dispose.
    /// </summary>
    internal sealed class TempDirectory : IDisposable
    {
        public string Path { get; }

        public TempDirectory()
        {
            this.Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nager-filecompress-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.Path);
        }

        public string Combine(params string[] parts) => System.IO.Path.Combine([this.Path, .. parts]);

        public string[] GetFileNames(string? subDirectory = null)
        {
            var directory = subDirectory is null ? this.Path : this.Combine(subDirectory);
            return [.. Directory.GetFiles(directory).Select(file => System.IO.Path.GetFileName(file)).Order(StringComparer.Ordinal)];
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(this.Path, recursive: true);
            }
            catch
            {
                // Best effort cleanup
            }
        }
    }

    /// <summary>
    /// The metadata of an image file, read with libvips.
    /// </summary>
    internal sealed record ImageMetadata(int Width, int Height, int Orientation, string? DateTimeOriginal, string? CameraModel, bool HasIccProfile, int Bands);

    /// <summary>
    /// Creates and inspects test images with libvips.
    /// </summary>
    internal static class TestImageFactory
    {
        public const string TestDateTimeOriginal = "2023:07:14 18:22:01";
        public const string TestCameraModel = "TestCam X100";

        /// <summary>
        /// A JPEG with maximum quality, re-encoding it with a lower quality saves a lot of storage.
        /// </summary>
        public static void CreateLargeJpeg(string filePath, int width = 640, int height = 480)
        {
            using var image = CreateImage(width, height);
            image.Jpegsave(filePath, q: 100);
        }

        /// <summary>
        /// A strongly compressed JPEG, re-encoding it with a high quality makes it larger (no saving possible).
        /// </summary>
        public static void CreateCompressedJpeg(string filePath, int width = 640, int height = 480)
        {
            using var image = CreateImage(width, height);
            image.Jpegsave(filePath, q: 30);
        }

        /// <summary>
        /// A JPEG as written by a camera held upright: the pixels are landscape, the EXIF orientation 6 rotates it by 90°.
        /// Contains a capture date, a camera model and a Display P3 color profile.
        /// </summary>
        public static void CreateCameraJpeg(string filePath, int width = 800, int height = 600)
        {
            using var image = CreateImage(width, height);
            using var withProfile = image.IccTransform("p3", inputProfile: "srgb");
            using var withMetadata = withProfile.Mutate(mutable =>
            {
                mutable.Set(GValue.GIntType, "orientation", 6);
                mutable.Set(GValue.GStrType, "exif-ifd2-DateTimeOriginal", TestDateTimeOriginal);
                mutable.Set(GValue.GStrType, "exif-ifd0-Model", TestCameraModel);
            });

            withMetadata.Jpegsave(filePath, q: 100);
        }

        /// <summary>
        /// A PNG image.
        /// </summary>
        public static void CreatePng(string filePath, int width = 320, int height = 240)
        {
            using var image = CreateImage(width, height);
            image.Pngsave(filePath);
        }

        /// <summary>
        /// A PNG image that is completely transparent.
        /// </summary>
        public static void CreateTransparentPng(string filePath, int width = 320, int height = 240)
        {
            using var image = CreateImage(width, height);
            using var alpha = VipsImage.Black(width, height).Cast(Enums.BandFormat.Uchar);
            using var withAlpha = image.Bandjoin(alpha);
            withAlpha.Pngsave(filePath);
        }

        /// <summary>
        /// An animated GIF or WebP (depending on the file extension) with two frames.
        /// </summary>
        public static void CreateAnimation(string filePath, int size = 200)
        {
            using var first = CreateImage(size, size);
            using var second = first.Invert();
            using var frames = VipsImage.Arrayjoin([first, second], across: 1);
            using var animation = frames.Mutate(mutable =>
            {
                mutable.Set(GValue.GIntType, "page-height", size);
                mutable.Set(GValue.ArrayIntType, "delay", new[] { 200, 200 });
                mutable.Set(GValue.GIntType, "loop", 0);
            });

            animation.WriteToFile(filePath);
        }

        /// <summary>
        /// Reads the metadata of an image file.
        /// </summary>
        public static ImageMetadata ReadMetadata(string filePath)
        {
            using var image = VipsImage.NewFromBuffer(File.ReadAllBytes(filePath));

            return new ImageMetadata(
                image.Width,
                image.Height,
                image.GetTypeOf("orientation") != IntPtr.Zero ? Convert.ToInt32(image.Get("orientation")) : 1,
                GetExifString(image, "exif-ifd2-DateTimeOriginal"),
                GetExifString(image, "exif-ifd0-Model"),
                image.GetTypeOf("icc-profile-data") != IntPtr.Zero,
                image.Bands);
        }

        /// <summary>
        /// Gets the average pixel value (0 = black, 255 = white).
        /// </summary>
        public static double GetAverage(string filePath)
        {
            using var image = VipsImage.NewFromBuffer(File.ReadAllBytes(filePath));
            return image.Avg();
        }

        private static string? GetExifString(VipsImage image, string name)
        {
            if (image.GetTypeOf(name) == IntPtr.Zero)
            {
                return null;
            }

            // libvips returns e.g. "2023:07:14 18:22:01 (2023:07:14 18:22:01, ASCII, 20 components, 20 bytes)"
            var value = image.Get(name)?.ToString() ?? string.Empty;
            var detailsStart = value.IndexOf(" (", StringComparison.Ordinal);
            return detailsStart > 0 ? value[..detailsStart] : value;
        }

        private static VipsImage CreateImage(int width, int height)
        {
            using var coordinates = VipsImage.Xyz(width, height);
            using var red = coordinates[0] * (255.0 / width);
            using var green = coordinates[1] * (255.0 / height);
            using var blue = VipsImage.Gaussnoise(width, height, sigma: 24, mean: 48, seed: 42);
            using var joined = red.Bandjoin(green, blue);
            using var image = joined.Cast(Enums.BandFormat.Uchar);

            return image.Copy(interpretation: Enums.Interpretation.Srgb);
        }
    }

    /// <summary>
    /// In-memory implementation of the history service.
    /// </summary>
    internal sealed class InMemoryFileCompressionHistoryService : IFileCompressionHistoryService
    {
        private readonly ConcurrentDictionary<string, string?> _files = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>All processed files (compressed or skipped).</summary>
        public IReadOnlyCollection<string> Files => [.. this._files.Keys];

        /// <summary>The skipped files with the reason.</summary>
        public IReadOnlyDictionary<string, string> Skipped => this._files
            .Where(entry => entry.Value is not null)
            .ToDictionary(entry => entry.Key, entry => entry.Value!, StringComparer.OrdinalIgnoreCase);

        public Task<bool> IsCompressedAsync(string filePath, CancellationToken cancellationToken = default)
            => Task.FromResult(this._files.ContainsKey(System.IO.Path.GetFullPath(filePath)));

        public Task MarkAsCompressedAsync(string filePath, CancellationToken cancellationToken = default)
        {
            this._files[System.IO.Path.GetFullPath(filePath)] = null;
            return Task.CompletedTask;
        }

        public Task MarkAsSkippedAsync(string filePath, string reason, CancellationToken cancellationToken = default)
        {
            this._files[System.IO.Path.GetFullPath(filePath)] = reason;
            return Task.CompletedTask;
        }

        public Task UnmarkAsCompressedAsync(string filePath, CancellationToken cancellationToken = default)
        {
            this._files.TryRemove(System.IO.Path.GetFullPath(filePath), out _);
            return Task.CompletedTask;
        }
    }

    internal static class ServiceFactory
    {
        public static FileProcessorOptions CreateOptions(
            string sourceDirectory,
            ImageOutputFormat outputFormat,
            bool keepOriginal,
            bool analyzeOnly = false,
            double minimumSavingsPercentage = 20,
            int quality = 60,
            string[]? fileExtensions = null)
        {
            return new FileProcessorOptions
            {
                SourceDirectory = sourceDirectory,
                AnalyzeOnly = analyzeOnly,
                MaxDegreeOfParallelism = 2,
                ImageOptimizer = new ImageOptimizer
                {
                    FileExtensions = fileExtensions ?? [".jpg", ".jpeg"],
                    Quality = quality,
                    OutputFormat = outputFormat,
                    KeepOriginal = keepOriginal,
                    MinimumSavingsPercentage = minimumSavingsPercentage
                }
            };
        }

        public static ImageCompressionService CreateService(
            FileProcessorOptions options,
            IFileCompressionHistoryService? historyService = null,
            IImageOptimizer? imageOptimizer = null)
        {
            return new ImageCompressionService(
                NullLogger<ImageCompressionService>.Instance,
                Options.Create(options),
                imageOptimizer ?? new NetVipsImageOptimizer(NullLogger<NetVipsImageOptimizer>.Instance),
                historyService ?? new InMemoryFileCompressionHistoryService());
        }

        public static Task<CompressSummary[]> RunAsync(this ImageCompressionService service, FileProcessorOptions options)
        {
            return service.ProcessDirectoryAsync(options.SourceDirectory, 0, options.ImageOptimizer!.FileExtensions);
        }
    }
}
