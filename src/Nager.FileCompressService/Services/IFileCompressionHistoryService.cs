namespace Nager.FileCompressService.Services
{
    /// <summary>
    /// Service to track and manage the compression state of files.
    /// </summary>
    public interface IFileCompressionHistoryService
    {
        /// <summary>
        /// Checks whether the specified file has already been processed (compressed or skipped) and has not changed since.
        /// </summary>
        /// <param name="filePath">The path to the file.</param>
        /// <param name="cancellationToken">A token to cancel the operation.</param>
        /// <returns>True if the file was already processed and is unchanged; otherwise, false.</returns>
        Task<bool> IsCompressedAsync(
            string filePath,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Marks the specified file as compressed.
        /// </summary>
        /// <param name="filePath">The path to the file.</param>
        /// <param name="cancellationToken">A token to cancel the operation.</param>
        Task MarkAsCompressedAsync(
            string filePath,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Marks the specified file as skipped, e.g. because it is not a supported image or cannot be decoded.
        /// The file is not processed again until it changes.
        /// </summary>
        /// <param name="filePath">The path to the file.</param>
        /// <param name="reason">Why the file was skipped.</param>
        /// <param name="cancellationToken">A token to cancel the operation.</param>
        Task MarkAsSkippedAsync(
            string filePath,
            string reason,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Optional: Removes the compressed status from a file (e.g., if decompressed or reverted).
        /// </summary>
        Task UnmarkAsCompressedAsync(
            string filePath,
            CancellationToken cancellationToken = default);
    }
}
