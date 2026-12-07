namespace Nager.FileCompressService.Models
{
    /// <summary>
    /// The supported target formats of the image optimizer.
    /// </summary>
    /// <remarks>
    /// Values are bound case-insensitively from the configuration (e.g. <c>"jpeg"</c>, <c>"JPEG"</c>, <c>"WebP"</c>).
    /// </remarks>
    public enum ImageOutputFormat
    {
        /// <summary>
        /// JPEG output (<c>.jpg</c>).
        /// </summary>
        Jpeg,

        /// <summary>
        /// Lossy WebP output (<c>.webp</c>).
        /// </summary>
        Webp
    }
}
