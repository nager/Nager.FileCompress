using Nager.FileCompressService.Helpers;
using Nager.FileCompressService.Models;
using Nager.FileCompressService.Optimizer;
using System.Text;

namespace Nager.FileCompressService.UnitTest
{
    /// <summary>
    /// An image engine without image processing: writes <c>optimized:{source file name}</c> (with a JPEG signature)
    /// and records how many files were processed at the same time.
    /// </summary>
    internal sealed class FakeImageOptimizer : IImageOptimizer
    {
        public static readonly byte[] JpegSignature = [0xFF, 0xD8, 0xFF];

        private int _runningCalls;
        private int _maxConcurrentCalls;

        public int MaxDegreeOfParallelism { get; init; } = 2;

        /// <summary>Called after the output file was written, e.g. to wait until all parallel calls wrote their file.</summary>
        public Func<Task>? AfterWrite { get; init; }

        public int MaxConcurrentCalls => this._maxConcurrentCalls;

        public static byte[] CreateSourceFileContent() => [.. JpegSignature, .. new byte[2_000]];

        public static string ReadMarker(string filePath) => Encoding.UTF8.GetString(File.ReadAllBytes(filePath)[JpegSignature.Length..]);

        public void OptimizeImage(string inputPath, string outputPath, int maxWidth, int maxHeight, int quality)
            => throw new NotSupportedException();

        public Task<CompressResult> CompressJpegAsync(string inputPath, string outputPath, int quality = 80, bool analyzeOnly = false, double minimumSavingsPercentage = CompressionHelper.DefaultMinimumSavingsPercentage, CancellationToken cancellationToken = default)
            => this.CompressAsync(inputPath, outputPath, analyzeOnly);

        public Task<CompressResult> CompressWebpAsync(string inputPath, string outputPath, int quality = 80, bool analyzeOnly = false, double minimumSavingsPercentage = CompressionHelper.DefaultMinimumSavingsPercentage, CancellationToken cancellationToken = default)
            => this.CompressAsync(inputPath, outputPath, analyzeOnly);

        private async Task<CompressResult> CompressAsync(string inputPath, string outputPath, bool analyzeOnly)
        {
            var running = Interlocked.Increment(ref this._runningCalls);
            int currentMax;
            while (running > (currentMax = Volatile.Read(ref this._maxConcurrentCalls)) &&
                Interlocked.CompareExchange(ref this._maxConcurrentCalls, running, currentMax) != currentMax)
            {
            }

            try
            {
                var sourceSize = new FileInfo(inputPath).Length;
                byte[] content = [.. JpegSignature, .. Encoding.UTF8.GetBytes($"optimized:{Path.GetFileName(inputPath)}")];

                if (!analyzeOnly)
                {
                    await File.WriteAllBytesAsync(outputPath, content);
                }

                await (this.AfterWrite?.Invoke() ?? Task.Delay(100));

                return new CompressResult
                {
                    CompressDescription = "Fake",
                    SourceSize = sourceSize,
                    CompressedSize = content.Length,
                    NewFileCreated = !analyzeOnly
                };
            }
            finally
            {
                Interlocked.Decrement(ref this._runningCalls);
            }
        }
    }
}
