using Nager.FileCompressService.Models;
using Nager.FileCompressService.Services;

namespace Nager.FileCompressService.UnitTest
{
    [TestClass]
    public sealed class ParallelismTest
    {
        [TestMethod]
        [DataRow(0, 4, 4, DisplayName = "0 = the engine decides")]
        [DataRow(2, 4, 2, DisplayName = "configured value is an upper limit")]
        [DataRow(8, 4, 4, DisplayName = "configured value never exceeds the engine")]
        [DataRow(0, 1, 1, DisplayName = "engine that uses all cores itself")]
        [DataRow(3, 1, 1, DisplayName = "engine that uses all cores itself, with limit")]
        [DataRow(0, 0, 1, DisplayName = "at least one file")]
        public void GetMaxDegreeOfParallelism(int configured, int engine, int expected)
        {
            Assert.AreEqual(expected, ImageCompressionService.GetMaxDegreeOfParallelism(configured, engine));
        }

        [TestMethod]
        [DataRow(0, 1, 1)]
        [DataRow(2, 3, 2)]
        public async Task Service_ProcessesNotMoreFilesAtTheSameTimeThanAllowed(int configured, int engine, int expectedMaximum)
        {
            using var temp = new TempDirectory();
            for (var i = 0; i < 6; i++)
            {
                await File.WriteAllBytesAsync(temp.Combine($"photo{i}.jpg"), FakeImageOptimizer.CreateSourceFileContent());
            }

            var optimizer = new FakeImageOptimizer { MaxDegreeOfParallelism = engine };
            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: true, analyzeOnly: true);
            options.MaxDegreeOfParallelism = configured;

            await ServiceFactory.CreateService(options, imageOptimizer: optimizer).RunAsync(options);

            Assert.IsGreaterThanOrEqualTo(1, optimizer.MaxConcurrentCalls);
            Assert.IsLessThanOrEqualTo(expectedMaximum, optimizer.MaxConcurrentCalls);
        }

        [TestMethod]
        public async Task Service_EngineAllowsParallelism_FilesAreProcessedAtTheSameTime()
        {
            using var temp = new TempDirectory();
            await File.WriteAllBytesAsync(temp.Combine("photo1.jpg"), FakeImageOptimizer.CreateSourceFileContent());
            await File.WriteAllBytesAsync(temp.Combine("photo2.jpg"), FakeImageOptimizer.CreateSourceFileContent());

            // Only completes if both files are processed at the same time
            using var barrier = new Barrier(2);
            var optimizer = new FakeImageOptimizer
            {
                MaxDegreeOfParallelism = 2,
                AfterWrite = () => Task.Run(() => barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
            };
            var options = ServiceFactory.CreateOptions(temp.Path, ImageOutputFormat.Jpeg, keepOriginal: true, analyzeOnly: true);
            options.MaxDegreeOfParallelism = 0;

            await ServiceFactory.CreateService(options, imageOptimizer: optimizer).RunAsync(options);

            Assert.AreEqual(2, optimizer.MaxConcurrentCalls);
        }
    }
}
