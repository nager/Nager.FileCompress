namespace Nager.FileCompressService.Optimizer
{
    /// <summary>
    /// Thrown by an <see cref="IImageOptimizer"/> when a file cannot be decoded as image (e.g. truncated or corrupt).
    /// </summary>
    /// <remarks>
    /// Retrying such a file does not help, it is skipped until it changes.
    /// </remarks>
    public class InvalidImageException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="InvalidImageException"/> class.
        /// </summary>
        /// <param name="message">The error message.</param>
        /// <param name="innerException">The error of the image engine.</param>
        public InvalidImageException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }
    }
}
