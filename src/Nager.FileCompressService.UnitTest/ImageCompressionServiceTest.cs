using Nager.FileCompressService.Models;

namespace Nager.FileCompressService.UnitTest
{
    [TestClass]
    public sealed class ImageCompressionServiceTest
    {
        private static readonly DateTime OriginalTimestamp = new(2020, 5, 17, 10, 30, 0, DateTimeKind.Utc);

        [TestMethod]
        public async Task Webp_KeepOriginalFalse_InsufficientSaving_OriginalIsKept()
        {
            // Regression: the original was deleted although no optimized file was written
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            TestImageFactory.CreateCompressedJpeg(sourceFile);
            var originalBytes = await File.ReadAllBytesAsync(sourceFile);

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Webp, keepOriginal: false, quality: 95);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "photo.jpg" }, temp.GetFileNames());
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(sourceFile));
        }

        [TestMethod]
        public async Task Webp_KeepOriginalFalse_Saving_OriginalIsReplacedByWebp()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);
            File.SetLastWriteTimeUtc(sourceFile, OriginalTimestamp);
            var history = new InMemoryFileCompressionHistoryService();

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Webp, keepOriginal: false);
            await ServiceFactory.CreateService(options, history).RunAsync(options);

            var webpFile = temp.Combine("photo.webp");
            CollectionAssert.AreEqual(new[] { "photo.webp" }, temp.GetFileNames());
            Assert.AreEqual(FileType.Webp, Helpers.FileSignatureHelper.DetectFileType(webpFile));
            Assert.AreEqual(OriginalTimestamp, File.GetLastWriteTimeUtc(webpFile));
            Assert.Contains(Path.GetFullPath(webpFile), history.Files);
        }

        [TestMethod]
        public async Task Webp_KeepOriginalFalse_TargetAlreadyExists_NothingIsOverwritten()
        {
            // Regression: the original was deleted first, then the move failed because photo.webp already existed
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);
            var originalBytes = await File.ReadAllBytesAsync(sourceFile);

            var existingWebp = temp.Combine("photo.webp");
            await File.WriteAllTextAsync(existingWebp, "existing file");

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Webp, keepOriginal: false);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "photo.jpg", "photo.webp" }, temp.GetFileNames());
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(sourceFile));
            Assert.AreEqual("existing file", await File.ReadAllTextAsync(existingWebp));
        }

        [TestMethod]
        public async Task Jpeg_KeepOriginalFalse_FileNameAndExtensionAreKept()
        {
            // Regression: photo.JPEG was renamed to photo.jpg
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.JPEG");
            TestImageFactory.CreateLargeJpeg(sourceFile);
            File.SetLastWriteTimeUtc(sourceFile, OriginalTimestamp);
            var originalSize = new FileInfo(sourceFile).Length;
            var history = new InMemoryFileCompressionHistoryService();

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: false);
            var summaries = await ServiceFactory.CreateService(options, history).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "photo.JPEG" }, temp.GetFileNames());

            var newSize = new FileInfo(sourceFile).Length;
            Assert.IsLessThan(originalSize, newSize);
            Assert.AreEqual(OriginalTimestamp, File.GetLastWriteTimeUtc(sourceFile));
            Assert.Contains(Path.GetFullPath(sourceFile), history.Files);
            Assert.AreEqual(originalSize - newSize, summaries.Sum(o => o.TotalSavingsSize));
        }

        [TestMethod]
        public async Task Png_ToJpeg_KeepOriginalFalse_GetsJpgExtension()
        {
            using var temp = new TempDirectory();
            TestImageFactory.CreatePng(temp.Combine("graphic.png"));

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: false, fileExtensions: [".png"]);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "graphic.jpg" }, temp.GetFileNames());
            Assert.AreEqual(FileType.Jpeg, Helpers.FileSignatureHelper.DetectFileType(temp.Combine("graphic.jpg")));
        }

        [TestMethod]
        public async Task Jpeg_KeepOriginalTrue_SecondRun_DoesNotProcessOptimizedFileAgain()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);
            var originalBytes = await File.ReadAllBytesAsync(sourceFile);

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: true);

            // A new history on every run (e.g. a deleted database) must not lead to photo_optimized_optimized.jpg
            await ServiceFactory.CreateService(options).RunAsync(options);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "photo.jpg", "photo_optimized.jpg" }, temp.GetFileNames());
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(sourceFile));
        }

        [TestMethod]
        public async Task Jpeg_ExistingLargerOptimizedFile_IsReplacedCompletely()
        {
            // Regression: File.OpenWrite did not truncate, old bytes remained at the end of the file
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);

            var optimizedFile = temp.Combine("photo_optimized.jpg");
            await File.WriteAllBytesAsync(optimizedFile, new byte[5_000_000]);

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: true);
            var summaries = await ServiceFactory.CreateService(options).RunAsync(options);

            var optimizedSize = new FileInfo(optimizedFile).Length;
            Assert.IsLessThan(new FileInfo(sourceFile).Length, optimizedSize);
            Assert.AreEqual(optimizedSize, summaries.Sum(o => o.TotalCompressedSize));
        }

        [TestMethod]
        public async Task AnalyzeOnly_WritesNothing()
        {
            using var temp = new TempDirectory();
            TestImageFactory.CreateLargeJpeg(temp.Combine("photo.jpg"));

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Webp, keepOriginal: false, analyzeOnly: true);
            var summaries = await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "photo.jpg" }, temp.GetFileNames());
            Assert.IsGreaterThan(0, summaries.Sum(o => o.TotalSavingsSize));
        }

        [TestMethod]
        public async Task AnalyzeOnly_SavingBelowThreshold_IsNotReported()
        {
            // Regression: the analysis reported savings that the production mode would never realize
            using var temp = new TempDirectory();
            TestImageFactory.CreateCompressedJpeg(temp.Combine("photo.jpg"));

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: false, analyzeOnly: true, quality: 95);
            var summaries = await ServiceFactory.CreateService(options).RunAsync(options);

            Assert.AreEqual(0, summaries.Sum(o => o.TotalSavingsSize));
        }

        [TestMethod]
        public async Task Production_FileBelowThreshold_IsNotCountedAsSaving()
        {
            // Regression: a file that was not written counted as 100% saving
            using var temp = new TempDirectory();
            TestImageFactory.CreateCompressedJpeg(temp.Combine("photo.jpg"));

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: true, quality: 95);
            var summaries = await ServiceFactory.CreateService(options).RunAsync(options);

            Assert.AreEqual(0, summaries.Sum(o => o.TotalSavingsSize));
            CollectionAssert.AreEqual(new[] { "photo.jpg" }, temp.GetFileNames());
        }

        [TestMethod]
        public async Task InvalidFiles_DoNotStopTheRun()
        {
            using var temp = new TempDirectory();
            await File.WriteAllTextAsync(temp.Combine("a_text.jpg"), "this is not an image, just some text with a jpg extension");
            await File.WriteAllBytesAsync(temp.Combine("b_pdf.jpg"), [.. "%PDF-1.7"u8, .. new byte[500]]);
            await File.WriteAllBytesAsync(temp.Combine("c_broken.jpg"), [0xFF, 0xD8, 0xFF, .. new byte[1000]]);
            TestImageFactory.CreateLargeJpeg(temp.Combine("d_photo.jpg"));

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: true);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(
                new[] { "a_text.jpg", "b_pdf.jpg", "c_broken.jpg", "d_photo.jpg", "d_photo_optimized.jpg" },
                temp.GetFileNames());
        }

        [TestMethod]
        public async Task TruncatedJpeg_KeepOriginalFalse_OriginalIsKept()
        {
            // A truncated image must never replace the original (the missing part would be saved as grey area)
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("truncated.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);
            var bytes = await File.ReadAllBytesAsync(sourceFile);
            var truncatedBytes = bytes[..(bytes.Length / 2)];
            await File.WriteAllBytesAsync(sourceFile, truncatedBytes);

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: false, minimumSavingsPercentage: 0);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "truncated.jpg" }, temp.GetFileNames());
            CollectionAssert.AreEqual(truncatedBytes, await File.ReadAllBytesAsync(sourceFile));
        }

        [TestMethod]
        public async Task AnimatedGif_ToWebp_KeepOriginalFalse_OriginalIsKept()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("animation.gif");
            TestImageFactory.CreateAnimation(sourceFile);
            var originalBytes = await File.ReadAllBytesAsync(sourceFile);

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Webp, keepOriginal: false, minimumSavingsPercentage: 0, quality: 10, fileExtensions: [".gif"]);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "animation.gif" }, temp.GetFileNames());
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(sourceFile));
        }

        [TestMethod]
        public async Task CameraJpeg_KeepOriginalFalse_MetadataIsKept()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("IMG_0001.JPG");
            TestImageFactory.CreateCameraJpeg(sourceFile, width: 800, height: 600);

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: false);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "IMG_0001.JPG" }, temp.GetFileNames());

            var metadata = TestImageFactory.ReadMetadata(sourceFile);
            Assert.AreEqual(600, metadata.Width);
            Assert.AreEqual(800, metadata.Height);
            Assert.AreEqual(1, metadata.Orientation);
            Assert.AreEqual(TestImageFactory.TestDateTimeOriginal, metadata.DateTimeOriginal);
            Assert.AreEqual(TestImageFactory.TestCameraModel, metadata.CameraModel);
            Assert.IsTrue(metadata.HasIccProfile);
        }

        [TestMethod]
        public async Task LockedFile_DoesNotStopTheRun()
        {
            // Regression: the file type detection threw outside of the try block and aborted the whole run
            using var temp = new TempDirectory();
            var lockedFile = temp.Combine("a_locked.jpg");
            TestImageFactory.CreateLargeJpeg(lockedFile);
            TestImageFactory.CreateLargeJpeg(temp.Combine("b_photo.jpg"));

            using (new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: true);
                await ServiceFactory.CreateService(options).RunAsync(options);
            }

            Assert.IsTrue(File.Exists(temp.Combine("b_photo_optimized.jpg")));
        }

        [TestMethod]
        public async Task SymbolicLinkToDirectory_IsNotFollowed()
        {
            using var outside = new TempDirectory();
            TestImageFactory.CreateLargeJpeg(outside.Combine("outside.jpg"));

            using var temp = new TempDirectory();
            TestImageFactory.CreateLargeJpeg(temp.Combine("inside.jpg"));

            try
            {
                Directory.CreateSymbolicLink(temp.Combine("link"), outside.Path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Assert.Inconclusive("Creating symbolic links is not permitted on this system");
            }

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: false);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "outside.jpg" }, outside.GetFileNames());
        }

        [TestMethod]
        public async Task SubDirectories_AreProcessed()
        {
            using var temp = new TempDirectory();
            Directory.CreateDirectory(temp.Combine("2024", "summer"));
            TestImageFactory.CreateLargeJpeg(temp.Combine("2024", "summer", "photo.jpg"));

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: true);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "photo.jpg", "photo_optimized.jpg" }, temp.GetFileNames(Path.Combine("2024", "summer")));
        }

        [TestMethod]
        public async Task AlreadyCompressedFile_IsSkipped()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);

            var history = new InMemoryFileCompressionHistoryService();
            await history.MarkAsCompressedAsync(sourceFile);

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: false);
            await ServiceFactory.CreateService(options, history).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "photo.jpg" }, temp.GetFileNames());
        }

        [TestMethod]
        public async Task FileExtensionsWithoutDot_AreAccepted()
        {
            using var temp = new TempDirectory();
            TestImageFactory.CreateLargeJpeg(temp.Combine("photo.jpg"));

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: true, fileExtensions: ["jpg"]);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "photo.jpg", "photo_optimized.jpg" }, temp.GetFileNames());
        }
    }
}
