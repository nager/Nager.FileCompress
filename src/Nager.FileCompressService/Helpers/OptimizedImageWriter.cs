using Nager.FileCompressService.Models;

namespace Nager.FileCompressService.Helpers
{
    /// <summary>
    /// Shared logic of all <see cref="Optimizer.IImageOptimizer"/> implementations: decides, based on the
    /// in-memory encoding result, whether an optimized file is worth writing and writes it safely.
    /// </summary>
    public static class OptimizedImageWriter
    {
        /// <summary>
        /// Evaluates an encoded image and, if the saving is large enough and <paramref name="analyzeOnly"/> is not set,
        /// writes it to <paramref name="outputPath"/>.
        /// </summary>
        /// <param name="encodedImage">The fully encoded image. The stream is read from position 0.</param>
        /// <param name="inputPath">The source image, used to copy the file timestamps.</param>
        /// <param name="outputPath">The target path of the optimized file. An existing file or link at this path is replaced.</param>
        /// <param name="originalFileSize">The size of the source image in bytes.</param>
        /// <param name="compressDescription">The description stored in the result.</param>
        /// <param name="analyzeOnly">If <see langword="true"/>, nothing is written to disk.</param>
        /// <param name="minimumSavingsPercentage">The saving (in percent) that must be exceeded to write the file.</param>
        /// <param name="cancellationToken">A token to cancel the write operation.</param>
        /// <returns>
        /// A <see cref="CompressResult"/>. If the file is not (or in analyze mode: would not be) written,
        /// <see cref="CompressResult.CompressedSize"/> equals <see cref="CompressResult.SourceSize"/>, so no saving is reported.
        /// </returns>
        public static async Task<CompressResult> WriteIfWorthwhileAsync(
            Stream encodedImage,
            string inputPath,
            string outputPath,
            long originalFileSize,
            string compressDescription,
            bool analyzeOnly,
            double minimumSavingsPercentage,
            CancellationToken cancellationToken = default)
        {
            var encodedSize = encodedImage.Length;
            var saving = CompressionHelper.GetSavingsPercentage(originalFileSize, encodedSize);

            if (saving <= minimumSavingsPercentage)
            {
                return new CompressResult
                {
                    CompressDescription = compressDescription,
                    SourceSize = originalFileSize,
                    CompressedSize = originalFileSize,
                    NewFileCreated = false
                };
            }

            if (analyzeOnly)
            {
                return new CompressResult
                {
                    CompressDescription = compressDescription,
                    SourceSize = originalFileSize,
                    CompressedSize = encodedSize,
                    NewFileCreated = false
                };
            }

            // Remove a leftover file (or a planted link) first and create the file exclusively.
            // FileMode.CreateNew never writes through an existing file and never leaves stale bytes at the end.
            File.Delete(outputPath);

            try
            {
                // The stream must be closed before the timestamps are applied,
                // otherwise closing the handle can update LastWriteTime again.
                await using (var fileStream = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true))
                {
                    encodedImage.Position = 0;
                    await encodedImage.CopyToAsync(fileStream, cancellationToken);
                }

                FileTimeHelper.SyncFiles(inputPath, outputPath);
            }
            catch
            {
                TryDelete(outputPath);
                throw;
            }

            return new CompressResult
            {
                CompressDescription = compressDescription,
                SourceSize = originalFileSize,
                CompressedSize = new FileInfo(outputPath).Length,
                NewFileCreated = true
            };
        }

        private static void TryDelete(string filePath)
        {
            try
            {
                File.Delete(filePath);
            }
            catch
            {
                // Best effort cleanup
            }
        }
    }
}
