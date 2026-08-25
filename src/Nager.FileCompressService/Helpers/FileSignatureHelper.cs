using Nager.FileCompressService.Models;

namespace Nager.FileCompressService.Helpers
{
    public static class FileSignatureHelper
    {
        // Standard Magic Bytes
        private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        private static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF];
        private static readonly byte[] GifBytes = [0x47, 0x49, 0x46, 0x38]; // "GIF8"
        private static readonly byte[] BmpBytes = [0x42, 0x4D];             // "BM"
        private static readonly byte[] WebpBytes = [0x52, 0x49, 0x46, 0x46]; // "RIFF"
        private static readonly byte[] TiffLeBytes = [0x49, 0x49, 0x2A, 0x00]; // Little-Endian TIFF
        private static readonly byte[] TiffBeBytes = [0x4D, 0x4D, 0x00, 0x2A]; // Big-Endian TIFF
        private static readonly byte[] PdfBytes = [0x25, 0x50, 0x44, 0x46]; // "%PDF"
        private static readonly byte[] ZipBytes = [0x50, 0x4B, 0x03, 0x04]; // "PK.."

        /// <summary>
        /// Detects the file type by reading its magic bytes without relying on the file extension.
        /// </summary>
        /// <param name="filePath">The absolute or relative path to the file.</param>
        /// <returns>The detected <see cref="FileType"/>.</returns>
        /// <exception cref="FileNotFoundException">Thrown when the specified file does not exist.</exception>
        public static FileType DetectFileType(string filePath)
        {
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException("The file was not found.", filePath);
            }

            // HEIC/HEIF requires at least 12 bytes for detection ("ftypheic", "ftypheix", etc.)
            byte[] buffer = new byte[12];
            int bytesRead;

            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bytesRead = fs.Read(buffer, 0, buffer.Length);
            }

            if (bytesRead >= 2)
            {
                ReadOnlySpan<byte> header = buffer.AsSpan(0, bytesRead);

                if (StartsWith(header, PngBytes)) return FileType.Png;
                if (StartsWith(header, JpegBytes)) return FileType.Jpeg;
                if (StartsWith(header, GifBytes)) return FileType.Gif;
                if (StartsWith(header, BmpBytes)) return FileType.Bmp;
                if (StartsWith(header, WebpBytes) && bytesRead >= 12 && header.Slice(8, 4).SequenceEqual("WEBP"u8)) return FileType.Webp;
                if (StartsWith(header, TiffLeBytes) || StartsWith(header, TiffBeBytes)) return FileType.Tiff;

                // Apple HEIC / HEIF detection (Bytes 4-7 are "ftyp", followed by "heic", "heix", "mif1", etc.)
                if (bytesRead >= 12 && IsHeic(header)) return FileType.Heic;

                if (StartsWith(header, PdfBytes)) return FileType.Pdf;
                if (StartsWith(header, ZipBytes)) return FileType.Zip;
            }

            return FileType.Unknown;
        }

        /// <summary>
        /// Determines whether the provided header matches known HEIC/HEIF signatures.
        /// </summary>
        /// <param name="header">The initial bytes of the file (must be at least 12 bytes long).</param>
        /// <returns><c>true</c> if the header matches a HEIC/HEIF file; otherwise, <c>false</c>.</returns>
        private static bool IsHeic(ReadOnlySpan<byte> header)
        {
            // HEIF containers start with the "ftyp" identifier at byte offset 4
            if (!header.Slice(4, 4).SequenceEqual("ftyp"u8))
            {
                return false;
            }

            ReadOnlySpan<byte> brand = header.Slice(8, 4);

            // Known HEIC/HEIF brand IDs used by Apple and camera manufacturers
            return brand.SequenceEqual("heic"u8) ||
                   brand.SequenceEqual("heix"u8) ||
                   brand.SequenceEqual("hevc"u8) ||
                   brand.SequenceEqual("mif1"u8) ||
                   brand.SequenceEqual("msf1"u8);
        }

        private static bool StartsWith(ReadOnlySpan<byte> header, ReadOnlySpan<byte> signature)
        {
            return header.Length >= signature.Length && header[..signature.Length].SequenceEqual(signature);
        }
    }
}
