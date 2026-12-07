using Microsoft.Extensions.Logging.Abstractions;
using Nager.FileCompressService.Optimizer;
using NetVips;

namespace Nager.FileCompressService.UnitTest
{
    [TestClass]
    public sealed class NetVipsImageOptimizerTest
    {
        private static NetVipsImageOptimizer CreateOptimizer() => new(NullLogger<NetVipsImageOptimizer>.Instance);

        [TestMethod]
        public void MaxDegreeOfParallelism_OneFilePerCpuCore_OneLibvipsThreadPerImage()
        {
            var optimizer = CreateOptimizer();

            Assert.AreEqual(Environment.ProcessorCount, optimizer.MaxDegreeOfParallelism);
            Assert.AreEqual(1, NetVips.NetVips.Concurrency);
        }

        [TestMethod]
        public async Task UntrustedLoader_IsBlocked()
        {
            // SVG is loaded by librsvg, which libvips marks as not hardened against malicious files
            var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"400\" height=\"300\"><rect width=\"400\" height=\"300\" fill=\"red\"/><!-- padding to exceed the minimum file size of 200 bytes ................................................. --></svg>"u8.ToArray();

            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("image.jpg");
            await File.WriteAllBytesAsync(sourceFile, svg);

            await Assert.ThrowsAsync<InvalidImageException>(() => CreateOptimizer().CompressJpegAsync(sourceFile, temp.Combine("out.jpg"), quality: 60, minimumSavingsPercentage: 0));
        }

        [TestMethod]
        public void LibraryVersion_IsAvailable()
        {
            StringAssert.Matches(NetVipsImageOptimizer.LibraryVersion, new System.Text.RegularExpressions.Regex(@"^\d+\.\d+\.\d+$"));
        }

        [TestMethod]
        public async Task CompressWebpAsync_Saving_SetsNewFileCreated()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            var outputFile = temp.Combine("photo_optimized.webp");
            TestImageFactory.CreateLargeJpeg(sourceFile);

            var result = await CreateOptimizer().CompressWebpAsync(sourceFile, outputFile, quality: 60);

            Assert.IsTrue(result.NewFileCreated);
            Assert.IsTrue(File.Exists(outputFile));
            Assert.AreEqual(new FileInfo(outputFile).Length, result.CompressedSize);
            Assert.AreEqual(Models.FileType.Webp, Helpers.FileSignatureHelper.DetectFileType(outputFile));
        }

        [TestMethod]
        public async Task CompressJpegAsync_BelowThreshold_WritesNothing()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            var outputFile = temp.Combine("photo_optimized.jpg");
            TestImageFactory.CreateCompressedJpeg(sourceFile);

            var result = await CreateOptimizer().CompressJpegAsync(sourceFile, outputFile, quality: 95);

            Assert.IsFalse(result.NewFileCreated);
            Assert.IsFalse(File.Exists(outputFile));
            Assert.AreEqual(result.SourceSize, result.CompressedSize);
        }

        [TestMethod]
        public async Task CompressJpegAsync_AnalyzeOnly_WritesNothing()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            var outputFile = temp.Combine("photo_optimized.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);

            var result = await CreateOptimizer().CompressJpegAsync(sourceFile, outputFile, quality: 60, analyzeOnly: true);

            Assert.IsFalse(result.NewFileCreated);
            Assert.IsFalse(File.Exists(outputFile));
            Assert.IsLessThan(result.SourceSize, result.CompressedSize);
        }

        [TestMethod]
        public async Task CompressJpegAsync_ExistingLargerOutput_IsReplacedCompletely()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            var outputFile = temp.Combine("photo_optimized.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);
            await File.WriteAllBytesAsync(outputFile, new byte[5_000_000]);

            var result = await CreateOptimizer().CompressJpegAsync(sourceFile, outputFile, quality: 60);

            Assert.IsTrue(result.NewFileCreated);
            Assert.IsLessThan(result.SourceSize, new FileInfo(outputFile).Length);
            Assert.AreEqual(new FileInfo(outputFile).Length, result.CompressedSize);
        }

        [TestMethod]
        public async Task CompressJpegAsync_TimestampIsCopied()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("photo.jpg");
            var outputFile = temp.Combine("photo_optimized.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);

            var timestamp = new DateTime(2019, 8, 1, 12, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(sourceFile, timestamp);

            await CreateOptimizer().CompressJpegAsync(sourceFile, outputFile, quality: 60);

            Assert.AreEqual(timestamp, File.GetLastWriteTimeUtc(outputFile));
        }

        [TestMethod]
        public async Task CompressJpegAsync_TinyFile_IsSkipped()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("tiny.jpg");
            var outputFile = temp.Combine("tiny_optimized.jpg");
            await File.WriteAllBytesAsync(sourceFile, [0xFF, 0xD8, 0xFF, 0x00]);

            var result = await CreateOptimizer().CompressJpegAsync(sourceFile, outputFile);

            Assert.IsFalse(result.NewFileCreated);
            Assert.AreEqual(0, result.Savings);
        }

        [TestMethod]
        [DataRow("jpg")]
        [DataRow("webp")]
        public async Task Compress_CameraJpeg_IsRotatedAndKeepsMetadata(string outputExtension)
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("camera.jpg");
            var outputFile = temp.Combine($"camera_optimized.{outputExtension}");
            TestImageFactory.CreateCameraJpeg(sourceFile, width: 800, height: 600);

            var optimizer = CreateOptimizer();
            var result = outputExtension == "jpg"
                ? await optimizer.CompressJpegAsync(sourceFile, outputFile, quality: 60)
                : await optimizer.CompressWebpAsync(sourceFile, outputFile, quality: 60);

            Assert.IsTrue(result.NewFileCreated);

            var metadata = TestImageFactory.ReadMetadata(outputFile);
            Assert.AreEqual(600, metadata.Width, "The pixels must be rotated according to the EXIF orientation");
            Assert.AreEqual(800, metadata.Height, "The pixels must be rotated according to the EXIF orientation");
            Assert.AreEqual(1, metadata.Orientation, "The orientation must be reset after the rotation");
            Assert.AreEqual(TestImageFactory.TestDateTimeOriginal, metadata.DateTimeOriginal);
            Assert.AreEqual(TestImageFactory.TestCameraModel, metadata.CameraModel);
            Assert.IsTrue(metadata.HasIccProfile, "The color profile must be kept");
        }

        [TestMethod]
        public async Task CompressJpegAsync_TruncatedJpeg_Throws()
        {
            // libvips would fill the missing part with grey by default
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("truncated.jpg");
            var outputFile = temp.Combine("truncated_optimized.jpg");
            TestImageFactory.CreateLargeJpeg(sourceFile);
            var bytes = await File.ReadAllBytesAsync(sourceFile);
            await File.WriteAllBytesAsync(sourceFile, bytes[..(bytes.Length / 2)]);

            await Assert.ThrowsAsync<InvalidImageException>(() => CreateOptimizer().CompressJpegAsync(sourceFile, outputFile, quality: 60));

            Assert.IsFalse(File.Exists(outputFile));
        }

        [TestMethod]
        [DataRow("animation.gif")]
        [DataRow("animation.webp")]
        public async Task CompressWebpAsync_Animation_IsSkipped(string fileName)
        {
            // Only the first frame could be encoded, the animation would be lost
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine(fileName);
            var outputFile = temp.Combine("animation_optimized.webp");
            TestImageFactory.CreateAnimation(sourceFile);

            var result = await CreateOptimizer().CompressWebpAsync(sourceFile, outputFile, quality: 10, minimumSavingsPercentage: 0);

            Assert.IsFalse(result.NewFileCreated);
            Assert.AreEqual(0, result.Savings);
            Assert.IsFalse(File.Exists(outputFile));
        }

        [TestMethod]
        public async Task CompressJpegAsync_TransparentPng_GetsWhiteBackground()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("transparent.png");
            var outputFile = temp.Combine("transparent_optimized.jpg");
            TestImageFactory.CreateTransparentPng(sourceFile);

            var result = await CreateOptimizer().CompressJpegAsync(sourceFile, outputFile, quality: 80, minimumSavingsPercentage: 0);

            Assert.IsTrue(result.NewFileCreated);
            Assert.AreEqual(3, TestImageFactory.ReadMetadata(outputFile).Bands);
            Assert.IsGreaterThan(250, TestImageFactory.GetAverage(outputFile), "Transparent areas must become white, not black");
        }

        [TestMethod]
        public void OptimizeImage_IsRotatedAndResizedWithinBounds()
        {
            using var temp = new TempDirectory();
            var sourceFile = temp.Combine("camera.jpg");
            var outputFile = temp.Combine("camera_small.jpg");
            TestImageFactory.CreateCameraJpeg(sourceFile, width: 800, height: 600);

            CreateOptimizer().OptimizeImage(sourceFile, outputFile, maxWidth: 300, maxHeight: 300, quality: 80);

            // 800x600 rotated by 90° = 600x800, scaled to fit into 300x300 = 225x300
            var metadata = TestImageFactory.ReadMetadata(outputFile);
            Assert.AreEqual(225, metadata.Width);
            Assert.AreEqual(300, metadata.Height);
        }
    }
}
