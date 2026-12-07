namespace Nager.FileCompressService.Models
{
    /// <summary>
    /// Where the service remembers which files were already processed.
    /// </summary>
    public enum HistoryStore
    {
        /// <summary>
        /// A SQLite database (<c>compression_history.sqlite</c>) next to the executable. Works on every file system.
        /// </summary>
        Sqlite,

        /// <summary>
        /// An NTFS alternate data stream (<c>nagerfilecompress</c>) attached to every processed file.
        /// Windows and NTFS only; the information travels with the file when it is renamed or moved on NTFS.
        /// </summary>
        NtfsAds
    }
}
