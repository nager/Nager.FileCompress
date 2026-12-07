using Microsoft.Extensions.Configuration;
using Nager.FileCompressService.Helpers;
using Nager.FileCompressService.Jobs;
using Nager.FileCompressService.Models;
using Quartz;

namespace Nager.FileCompressService.UnitTest
{
    [TestClass]
    public sealed class FileProcessorOptionsValidatorTest
    {
        private static FileProcessorOptions CreateValidOptions()
            => ServiceFactory.CreateOptions(@"C:\Images", ImageOutputFormat.Jpeg, keepOriginal: true, quality: 80);

        [TestMethod]
        public void Validate_ValidOptions_Succeeds()
        {
            var result = new FileProcessorOptionsValidator().Validate(null, CreateValidOptions());
            Assert.IsTrue(result.Succeeded);
        }

        [TestMethod]
        [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
        public void Validate_NtfsAdsHistoryStore_OnLinuxOrMacOS_Fails()
        {
            // "photo.jpg:nagerfilecompress" would be created as a separate file
            var options = CreateValidOptions();
            options.HistoryStore = HistoryStore.NtfsAds;

            var result = new FileProcessorOptionsValidator().Validate(null, options);
            Assert.IsTrue(result.Failed);
        }

        [TestMethod]
        [OSCondition(OperatingSystems.Windows)]
        public void Validate_NtfsAdsHistoryStore_OnWindows_Succeeds()
        {
            var options = CreateValidOptions();
            options.HistoryStore = HistoryStore.NtfsAds;

            var result = new FileProcessorOptionsValidator().Validate(null, options);
            Assert.IsTrue(result.Succeeded);
        }

        [TestMethod]
        [DataRow("ntfsads", HistoryStore.NtfsAds)]
        [DataRow("Sqlite", HistoryStore.Sqlite)]
        public void Bind_HistoryStore_IsCaseInsensitive(string value, HistoryStore expected)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["FileProcessor:HistoryStore"] = value })
                .Build();

            var options = configuration.GetSection(FileProcessorOptions.SectionName).Get<FileProcessorOptions>();
            Assert.AreEqual(expected, options!.HistoryStore);
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(101)]
        public void Validate_InvalidQuality_Fails(int quality)
        {
            var options = CreateValidOptions();
            options.ImageOptimizer!.Quality = quality;

            var result = new FileProcessorOptionsValidator().Validate(null, options);
            Assert.IsTrue(result.Failed);
        }

        [TestMethod]
        public void Validate_MissingOutputFormat_Fails()
        {
            var options = CreateValidOptions();
            options.ImageOptimizer!.OutputFormat = null;

            var result = new FileProcessorOptionsValidator().Validate(null, options);
            Assert.IsTrue(result.Failed);
        }

        [TestMethod]
        public void Validate_MissingSourceDirectory_Fails()
        {
            var options = CreateValidOptions();
            options.SourceDirectory = " ";

            var result = new FileProcessorOptionsValidator().Validate(null, options);
            Assert.IsTrue(result.Failed);
        }

        [TestMethod]
        public void Validate_MissingImageOptimizer_Fails()
        {
            var options = CreateValidOptions();
            options.ImageOptimizer = null;

            var result = new FileProcessorOptionsValidator().Validate(null, options);
            Assert.IsTrue(result.Failed);
        }

        [TestMethod]
        [DataRow("webp", ImageOutputFormat.Webp)]
        [DataRow("WebP", ImageOutputFormat.Webp)]
        [DataRow("JPEG", ImageOutputFormat.Jpeg)]
        [DataRow("jpeg", ImageOutputFormat.Jpeg)]
        public void Bind_OutputFormat_IsCaseInsensitive(string value, ImageOutputFormat expected)
        {
            // Regression: "WebP" or "JPEG" silently did nothing
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["FileProcessor:ImageOptimizer:OutputFormat"] = value
                })
                .Build();

            var options = configuration.GetSection(FileProcessorOptions.SectionName).Get<FileProcessorOptions>();

            Assert.AreEqual(expected, options?.ImageOptimizer?.OutputFormat);
        }

        [TestMethod]
        public void Bind_UnknownOutputFormat_Throws()
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["FileProcessor:ImageOptimizer:OutputFormat"] = "png"
                })
                .Build();

            Assert.ThrowsExactly<InvalidOperationException>(() =>
                configuration.GetSection(FileProcessorOptions.SectionName).Get<FileProcessorOptions>());
        }
    }

    [TestClass]
    public sealed class ServiceInstallHelperTest
    {
        [TestMethod]
        public void BuildCreateArguments_PathWithSpaces_IsQuoted()
        {
            // Regression: unquoted service path (CWE-428)
            var arguments = ServiceInstallHelper.BuildCreateArguments(
                "Nager.FileCompressService",
                @"C:\Program Files\Nager\Nager.FileCompressService.exe");

            CollectionAssert.AreEqual(
                new[] { "create", "Nager.FileCompressService", "binPath=", "\"C:\\Program Files\\Nager\\Nager.FileCompressService.exe\"", "start=", "auto" },
                arguments);
        }

        [TestMethod]
        public void QuoteBinaryPath_AlreadyQuoted_IsNotQuotedTwice()
        {
            Assert.AreEqual("\"C:\\Tools\\app.exe\"", ServiceInstallHelper.QuoteBinaryPath("\"C:\\Tools\\app.exe\""));
        }
    }

    [TestClass]
    public sealed class FileCompressJobTest
    {
        [TestMethod]
        public void Job_DisallowsConcurrentExecution()
        {
            Assert.IsTrue(Attribute.IsDefined(typeof(FileCompressJob), typeof(DisallowConcurrentExecutionAttribute)));
        }
    }

    [TestClass]
    public sealed class CompressSummaryTest
    {
        [TestMethod]
        public void NoCompression_ReportsNoSaving()
        {
            var summary = new CompressSummary { Path = "x", TotalSourceSize = 1000, TotalCompressedSize = 1000 };

            Assert.AreEqual(0, summary.TotalSavingsSize);
            Assert.AreEqual(0, summary.TotalSavingsPercentage);
        }

        [TestMethod]
        public void Compression_ReportsSaving()
        {
            var summary = new CompressSummary { Path = "x", TotalSourceSize = 1000, TotalCompressedSize = 600 };

            Assert.AreEqual(400, summary.TotalSavingsSize);
            Assert.AreEqual(40, summary.TotalSavingsPercentage);
        }

        [TestMethod]
        public void Empty_DoesNotDivideByZero()
        {
            var summary = new CompressSummary { Path = "x" };

            Assert.AreEqual(0, summary.TotalSavingsPercentage);
        }
    }

    [TestClass]
    public sealed class FileSignatureHelperTest
    {
        [TestMethod]
        public void DetectFileType_KnownSignatures()
        {
            using var temp = new TempDirectory();

            var jpeg = temp.Combine("a.jpg");
            TestImageFactory.CreateLargeJpeg(jpeg, 32, 32);
            Assert.AreEqual(FileType.Jpeg, FileSignatureHelper.DetectFileType(jpeg));

            var png = temp.Combine("b.png");
            TestImageFactory.CreatePng(png, 32, 32);
            Assert.AreEqual(FileType.Png, FileSignatureHelper.DetectFileType(png));

            var pdf = temp.Combine("c.jpg");
            File.WriteAllBytes(pdf, [.. "%PDF-1.7"u8]);
            Assert.AreEqual(FileType.Pdf, FileSignatureHelper.DetectFileType(pdf));

            var text = temp.Combine("d.jpg");
            File.WriteAllText(text, "hello world");
            Assert.AreEqual(FileType.Unknown, FileSignatureHelper.DetectFileType(text));

            var empty = temp.Combine("e.jpg");
            File.WriteAllBytes(empty, []);
            Assert.AreEqual(FileType.Unknown, FileSignatureHelper.DetectFileType(empty));
        }
    }
}
