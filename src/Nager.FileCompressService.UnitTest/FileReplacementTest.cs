using Nager.FileCompressService.Models;
using System.Runtime.Versioning;

namespace Nager.FileCompressService.UnitTest
{
    [TestClass]
    public sealed class FileReplacementTest
    {
        [TestMethod]
        public async Task SameNameOtherExtension_ProcessedInParallel_OriginalsAreNotMixedUp()
        {
            // Regression: photo.jpg and photo.jpeg both used photo_optimized.jpg as intermediate file.
            // Processed at the same time, photo.jpg could be replaced by the image of photo.jpeg (data loss).
            using var temp = new TempDirectory();
            await File.WriteAllBytesAsync(temp.Combine("photo.jpg"), FakeImageOptimizer.CreateSourceFileContent());
            await File.WriteAllBytesAsync(temp.Combine("photo.jpeg"), FakeImageOptimizer.CreateSourceFileContent());

            // Both files write their result before any of them is moved into place
            using var barrier = new Barrier(2);
            var optimizer = new FakeImageOptimizer
            {
                MaxDegreeOfParallelism = 2,
                AfterWrite = () => Task.Run(() => barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
            };

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: false);
            await ServiceFactory.CreateService(options, imageOptimizer: optimizer).RunAsync(options);

            Assert.AreEqual(2, optimizer.MaxConcurrentCalls);
            CollectionAssert.AreEqual(new[] { "photo.jpeg", "photo.jpg" }, temp.GetFileNames());
            Assert.AreEqual("optimized:photo.jpg", FakeImageOptimizer.ReadMarker(temp.Combine("photo.jpg")));
            Assert.AreEqual("optimized:photo.jpeg", FakeImageOptimizer.ReadMarker(temp.Combine("photo.jpeg")));
        }

        [TestMethod]
        public async Task SameNameOtherExtension_KeepOriginalTrue_OptimizedFileIsNotOverwritten()
        {
            using var temp = new TempDirectory();
            await File.WriteAllBytesAsync(temp.Combine("photo.jpg"), FakeImageOptimizer.CreateSourceFileContent());
            await File.WriteAllBytesAsync(temp.Combine("photo.jpeg"), FakeImageOptimizer.CreateSourceFileContent());

            using var barrier = new Barrier(2);
            var optimizer = new FakeImageOptimizer
            {
                MaxDegreeOfParallelism = 2,
                AfterWrite = () => Task.Run(() => barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
            };
            var history = new InMemoryFileCompressionHistoryService();

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: true);
            await ServiceFactory.CreateService(options, history, optimizer).RunAsync(options);

            // One of them gets photo_optimized.jpg, the result of the other one is discarded instead of overwriting it
            CollectionAssert.AreEqual(new[] { "photo.jpeg", "photo.jpg", "photo_optimized.jpg" }, temp.GetFileNames());
            var marker = FakeImageOptimizer.ReadMarker(temp.Combine("photo_optimized.jpg"));
            Assert.IsTrue(marker is "optimized:photo.jpg" or "optimized:photo.jpeg", marker);

            // The next run skips the other file instead of trying again every night
            await ServiceFactory.CreateService(options, history, optimizer).RunAsync(options);
            Assert.AreEqual(marker, FakeImageOptimizer.ReadMarker(temp.Combine("photo_optimized.jpg")));
            Assert.HasCount(1, history.Skipped);
        }

        [TestMethod]
        public async Task LeftoverTemporaryFiles_AreRemoved()
        {
            using var temp = new TempDirectory();
            await File.WriteAllTextAsync(temp.Combine($"~nfc-{Guid.NewGuid():N}.tmp"), "left behind by a power failure");
            await File.WriteAllTextAsync(temp.Combine("~nfc-backup.tmp"), "a file of the user");
            await File.WriteAllTextAsync(temp.Combine("notes.tmp"), "a file of the user");
            TestImageFactory.CreateLargeJpeg(temp.Combine("photo.jpg"));

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: true);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "notes.tmp", "photo.jpg", "photo_optimized.jpg", "~nfc-backup.tmp" }, temp.GetFileNames());
        }

        [TestMethod]
        public async Task LeftoverTemporaryFiles_AnalyzeOnly_AreKept()
        {
            using var temp = new TempDirectory();
            var leftover = temp.Combine($"~nfc-{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(leftover, "left behind by a power failure");

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: true, analyzeOnly: true);
            await ServiceFactory.CreateService(options).RunAsync(options);

            Assert.IsTrue(File.Exists(leftover));
        }

        [TestMethod]
        public async Task ReadOnlyOriginal_KeepOriginalFalse_IsKeptAndRetriedLater()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);
            var originalBytes = await File.ReadAllBytesAsync(sourceFile);
            File.SetAttributes(sourceFile, FileAttributes.ReadOnly);

            try
            {
                if (!File.GetAttributes(sourceFile).HasFlag(FileAttributes.ReadOnly))
                {
                    Assert.Inconclusive("The file system does not report read-only files for this user (e.g. root)");
                }

                var history = new InMemoryFileCompressionHistoryService();
                var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: false);
                await ServiceFactory.CreateService(options, history).RunAsync(options);

                CollectionAssert.AreEqual(new[] { "photo.jpg" }, temp.GetFileNames());
                CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(sourceFile));

                // Not stored: once the write protection is removed, the file is processed
                Assert.IsEmpty(history.Files);
            }
            finally
            {
                File.SetAttributes(sourceFile, FileAttributes.Normal);
            }
        }

        [TestMethod]
        [OSCondition(OperatingSystems.Windows)]
        public async Task Jpeg_KeepOriginalFalse_AttributesCreationTimeAndAlternateDataStreamsAreKept()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);
            var originalSize = new FileInfo(sourceFile).Length;

            var zoneIdentifier = "[ZoneTransfer]\r\nZoneId=3\r\n";
            await File.WriteAllTextAsync($"{sourceFile}:Zone.Identifier", zoneIdentifier);
            var creationTime = new DateTime(2019, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetCreationTimeUtc(sourceFile, creationTime);
            File.SetAttributes(sourceFile, FileAttributes.Hidden | FileAttributes.Archive);

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: false);
            await ServiceFactory.CreateService(options).RunAsync(options);

            CollectionAssert.AreEqual(new[] { "photo.jpg" }, temp.GetFileNames());
            Assert.IsLessThan(originalSize, new FileInfo(sourceFile).Length);
            Assert.IsTrue(File.GetAttributes(sourceFile).HasFlag(FileAttributes.Hidden));
            Assert.AreEqual(creationTime, File.GetCreationTimeUtc(sourceFile));
            Assert.AreEqual(zoneIdentifier, await File.ReadAllTextAsync($"{sourceFile}:Zone.Identifier"));
        }

        [TestMethod]
        [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
        [DataRow(ImageOutputFormat.Jpeg, "photo.jpg")]
        [DataRow(ImageOutputFormat.Webp, "photo.webp")]
        [UnsupportedOSPlatform("windows")]
        public async Task KeepOriginalFalse_UnixPermissionsAreKept(ImageOutputFormat outputFormat, string expectedFileName)
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);
            var originalSize = new FileInfo(sourceFile).Length;

            var fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
            File.SetUnixFileMode(sourceFile, fileMode);

            var options = ServiceFactory.CreateOptions(temp.Path, outputFormat, keepOriginal: false);
            await ServiceFactory.CreateService(options).RunAsync(options);

            var targetFile = temp.Combine(expectedFileName);
            CollectionAssert.AreEqual(new[] { expectedFileName }, temp.GetFileNames());
            Assert.IsLessThan(originalSize, new FileInfo(targetFile).Length);
            Assert.AreEqual(fileMode, File.GetUnixFileMode(targetFile));
        }
    }
}
