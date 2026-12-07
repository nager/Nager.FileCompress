using Nager.FileCompressService.Models;
using Nager.FileCompressService.Services;
using System.Runtime.Versioning;

namespace Nager.FileCompressService.UnitTest
{
    [TestClass]
    [SupportedOSPlatform("windows")]
    public sealed class NtfsAdsFileCompressionHistoryServiceTest
    {
        private static readonly DateTime OriginalTimestamp = new(2020, 5, 17, 10, 30, 0, DateTimeKind.Utc);

        private static string GetStreamPath(string filePath) => $"{filePath}:{NtfsAdsFileCompressionHistoryService.StreamName}";

        [TestMethod]
        [OSCondition(OperatingSystems.Windows)]
        public async Task MarkedFile_IsProcessed_UntilItChanges()
        {
            using var temp = new TempDirectory();
            var filePath = temp.Combine("photo.jpg");
            await File.WriteAllBytesAsync(filePath, new byte[1_000]);
            var history = new NtfsAdsFileCompressionHistoryService();

            Assert.IsFalse(await history.IsCompressedAsync(filePath));

            await history.MarkAsCompressedAsync(filePath);
            Assert.IsTrue(await history.IsCompressedAsync(filePath));
            StringAssert.Contains(await File.ReadAllTextAsync(GetStreamPath(filePath)), "status=compressed");

            // Replaced by another photo with the same name (in place, the stream stays)
            await using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Write))
            {
                stream.SetLength(2_000);
            }

            Assert.IsFalse(await history.IsCompressedAsync(filePath));

            await history.MarkAsCompressedAsync(filePath);
            Assert.IsTrue(await history.IsCompressedAsync(filePath));

            // Same size, but changed
            File.SetLastWriteTimeUtc(filePath, File.GetLastWriteTimeUtc(filePath).AddHours(1));
            Assert.IsFalse(await history.IsCompressedAsync(filePath));
        }

        [TestMethod]
        [OSCondition(OperatingSystems.Windows)]
        public async Task Mark_DoesNotChangeTheLastWriteTimeOfTheFile()
        {
            using var temp = new TempDirectory();
            var filePath = temp.Combine("photo.jpg");
            await File.WriteAllBytesAsync(filePath, new byte[1_000]);
            File.SetLastWriteTimeUtc(filePath, OriginalTimestamp);
            var history = new NtfsAdsFileCompressionHistoryService();

            await history.MarkAsCompressedAsync(filePath);
            Assert.AreEqual(OriginalTimestamp, File.GetLastWriteTimeUtc(filePath));
            Assert.IsTrue(await history.IsCompressedAsync(filePath));

            await history.UnmarkAsCompressedAsync(filePath);
            Assert.AreEqual(OriginalTimestamp, File.GetLastWriteTimeUtc(filePath));
            Assert.IsFalse(File.Exists(GetStreamPath(filePath)));
            Assert.IsFalse(await history.IsCompressedAsync(filePath));
        }

        [TestMethod]
        [OSCondition(OperatingSystems.Windows)]
        public async Task ReadOnlyFile_CanBeMarked_AndStaysReadOnly()
        {
            using var temp = new TempDirectory();
            var filePath = temp.Combine("photo.jpg");
            await File.WriteAllBytesAsync(filePath, new byte[1_000]);
            File.SetAttributes(filePath, FileAttributes.ReadOnly);
            var history = new NtfsAdsFileCompressionHistoryService();

            try
            {
                await history.MarkAsCompressedAsync(filePath);

                Assert.IsTrue(await history.IsCompressedAsync(filePath));
                Assert.IsTrue(File.GetAttributes(filePath).HasFlag(FileAttributes.ReadOnly));
            }
            finally
            {
                File.SetAttributes(filePath, FileAttributes.Normal);
            }
        }

        [TestMethod]
        [OSCondition(OperatingSystems.Windows)]
        public async Task SkippedFile_IsProcessed_WithReason()
        {
            using var temp = new TempDirectory();
            var filePath = temp.Combine("broken.jpg");
            await File.WriteAllBytesAsync(filePath, new byte[1_000]);
            var history = new NtfsAdsFileCompressionHistoryService();

            await history.MarkAsSkippedAsync(filePath, "The image cannot be processed:\r\nline 2");

            Assert.IsTrue(await history.IsCompressedAsync(filePath));
            var content = await File.ReadAllTextAsync(GetStreamPath(filePath));
            StringAssert.Contains(content, "status=skipped");
            StringAssert.Contains(content, "reason=The image cannot be processed: line 2");
        }

        [TestMethod]
        [OSCondition(OperatingSystems.Windows)]
        public async Task EmptyStreamOfOlderVersion_IsTrusted()
        {
            using var temp = new TempDirectory();
            var filePath = temp.Combine("photo.jpg");
            await File.WriteAllBytesAsync(filePath, new byte[1_000]);
            File.Create(GetStreamPath(filePath)).Close();

            Assert.IsTrue(await new NtfsAdsFileCompressionHistoryService().IsCompressedAsync(filePath));
        }

        [TestMethod]
        [OSCondition(OperatingSystems.Windows)]
        public async Task Service_KeepOriginalFalse_ReplacedFileIsMarked_TimestampIsKept_NextRunSkipsIt()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);
            File.SetLastWriteTimeUtc(sourceFile, OriginalTimestamp);
            var originalSize = new FileInfo(sourceFile).Length;
            var history = new NtfsAdsFileCompressionHistoryService();

            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: false, minimumSavingsPercentage: 0);
            await ServiceFactory.CreateService(options, history).RunAsync(options);

            Assert.IsLessThan(originalSize, new FileInfo(sourceFile).Length);
            Assert.AreEqual(OriginalTimestamp, File.GetLastWriteTimeUtc(sourceFile));
            Assert.IsTrue(await history.IsCompressedAsync(sourceFile));

            // With a quality of 1 the second run would compress the file again, if it was not skipped
            var optimizedBytes = await File.ReadAllBytesAsync(sourceFile);
            var secondOptions = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: false, minimumSavingsPercentage: 0, quality: 1);
            await ServiceFactory.CreateService(secondOptions, history).RunAsync(secondOptions);

            CollectionAssert.AreEqual(optimizedBytes, await File.ReadAllBytesAsync(sourceFile));
            CollectionAssert.AreEqual(new[] { "photo.jpg" }, temp.GetFileNames());
        }
    }
}
