using Moq;
using NINA.Core.Model;
using NINA.Image.FileFormat;
using NINA.Image.ImageAnalysis;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.Plugin.Interfaces;
using NINA.Plugin.Livestack;
using NINA.Plugin.Livestack.Instructions;
using NINA.Plugin.Livestack.LivestackDockables;
using NINA.WPF.Base.Interfaces.Mediator;
using CfitsioNative = NINA.Image.FileFormat.FITS.CfitsioNative;

namespace nina.plugin.livestack.test {
    /// <summary>File name patterns can push working files past the classic 259 character Windows path limit.</summary>
    [NonParallelizable]
    [Apartment(ApartmentState.STA)]
    public class LongPathTests {
        private const string CaptureName = "DATE_2026-12-24_00-09-53_Sii3_SkyEye62AM(USB2.0)(High Conversion Gain) 1x1_125g_20o_300.00s_0000 (0.54rms 3.89fwhm 0.36e -9.90C -10.00C °) {IC 1805}_SESSION_1";

        [TestCase(259)]
        [TestCase(260)]
        [TestCase(261)]
        [TestCase(400)]
        public void FitsFilesRoundTripAtAnyPathLength(int length) {
            string root = Path.Combine(Path.GetTempPath(), "LivestackLongPath-" + Guid.NewGuid().ToString("N"));
            try {
                string path = PathOfLength(root, length);
                float[] pixels = Enumerable.Range(0, 256).Select(i => i / 256f).ToArray();
                foreach (CfitsioNative.COMPRESSION compression in new[] { CfitsioNative.COMPRESSION.NOCOMPRESS, CfitsioNative.COMPRESSION.GZIP_2 }) {
                    File.Delete(path);
                    CFitsioFITSExtendedWriter writer = new(path, pixels, 16, 16, compression);
                    writer.Close();
                    Assert.That(File.Exists(path), Is.True);
                    using CFitsioFITSReader reader = new(path);
                    FloatAssert.AreEqual(pixels, reader.ReadAllPixelsAsFloat());
                }
            } finally {
                if (Directory.Exists(root)) { Directory.Delete(root, true); }
            }
        }

        [TestCase(@"C:\folder\frame.fits", @"\\?\C:\folder\frame.fits")]
        [TestCase(@"C:/folder/sub/../frame.fits", @"\\?\C:\folder\frame.fits")]
        [TestCase(@"\\server\share\frame.fits", @"\\?\UNC\server\share\frame.fits")]
        [TestCase(@"\\?\C:\folder\frame.fits", @"\\?\C:\folder\frame.fits")]
        public void ExtendedLengthFormCoversDrivesAndNetworkShares(string path, string expected) {
            Assert.That(CFitsioExtensions.ToExtendedLengthPath(path), Is.EqualTo(expected));
        }

        [Test]
        public async Task LightWithLongNameIsStackedAndItsCalibratedCopyKeepsTheName() {
            await using CaptureTestContext host = new();
            UseLongNames(host);
            host.Plugin.SaveCalibratedLights = true;
            Mock<IImageData> image = host.Image();
            image.SetupGet(i => i.Properties).Returns(new ImageProperties(1000, 1000, 16, false, 100, 10));
            image.SetupGet(i => i.StarDetectionAnalysis).Returns(new StarDetectionAnalysis {
                DetectedStars = 40,
                HFR = 3,
                StarList = AlignmentSafetyTests.CreateCatalog(40, 106).Select((point, i) => new DetectedStar {
                    Position = point,
                    HFR = 3,
                    MaxBrightness = 20000 + (i * 20),
                    Background = 500,
                    BoundingBox = new System.Drawing.Rectangle((int)point.X - 4, (int)point.Y - 4, 8, 8)
                }).ToList()
            });
            SaveThroughNina(host, image, 1000);
            TaskCompletionSource stacked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Broker.Setup(b => b.Publish(It.IsAny<IMessage>())).Callback<IMessage>(message => {
                if (message is LivestackBroadcast) { stacked.TrySetResult(); }
            }).Returns(Task.CompletedTask);
            Task run = host.Dockable.StartLiveStackCommand.ExecuteAsync(null);
            await host.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try {
                await host.Capture!(host, CaptureTestContext.Event(image.Object));
                await stacked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            } finally {
                await host.Dockable.StopAsync();
                await run.WaitAsync(TimeSpan.FromSeconds(5));
            }
            string calibrated = Directory.GetFiles(Path.Combine(host.Plugin.WorkingDirectory, "calibrated"), "*.fits", SearchOption.AllDirectories).Single();
            Assert.That(Path.GetFileName(calibrated), Is.EqualTo(CaptureName + "_c.fits"));
            Assert.That(calibrated.Length, Is.GreaterThan(259));
            Assert.That(Directory.GetFiles(Path.Combine(host.Plugin.WorkingDirectory, "temp"), "*", SearchOption.AllDirectories), Is.Empty);
        }

        [Test]
        public async Task FlatsWithLongNamesProduceAMaster() {
            await using CaptureTestContext host = new();
            UseLongNames(host);
            StackFlats instruction = new(host.Profile.Object, host.ImageSave.Object, Mock.Of<IApplicationStatusMediator>()) { WaitForStack = true };
            instruction.SequenceBlockInitialize();
            try {
                for (int i = 0; i < 3; i++) {
                    Mock<IImageData> image = host.Image("FLAT");
                    SaveThroughNina(host, image, 16);
                    await host.Capture!(host, CaptureTestContext.Event(image.Object));
                }
                await instruction.Execute(null!, CancellationToken.None);
                Assert.That(LivestackMediator.CalibrationVM.SessionFlatLibrary, Has.Count.EqualTo(1));
            } finally {
                instruction.SequenceBlockTeardown();
            }
        }

        private static void UseLongNames(CaptureTestContext host) {
            string working = Path.Combine(host.DirectoryPath, new string('w', 100));
            Directory.CreateDirectory(working);
            host.Plugin.WorkingDirectory = working;
            host.Profile.Setup(p => p.ActiveProfile.ImageFileSettings.GetFilePattern(It.IsAny<string>())).Returns(CaptureName);
        }

        private static void SaveThroughNina(CaptureTestContext host, Mock<IImageData> image, int size) {
            BaseImageData original = new(Enumerable.Repeat((ushort)5000, size * size).ToArray(), size, size, 16, false,
                image.Object.MetaData, host.Profile.Object, host.StarDetection.Object, Mock.Of<IStarAnnotator>());
            image.Setup(i => i.SaveToDisk(It.IsAny<FileSaveInfo>(), It.IsAny<CancellationToken>(), true, It.IsAny<IList<ImagePattern>>()))
                .Returns(async (FileSaveInfo info, CancellationToken token, bool force, IList<ImagePattern> patterns) => {
                    string path = await original.SaveToDisk(info, token, force, patterns);
                    Assert.That(path.Length, Is.GreaterThan(259));
                    return path;
                });
        }

        private static string PathOfLength(string root, int length) {
            string folder = root;
            while (length - folder.Length > 150) {
                folder = Path.Combine(folder, new string('d', 80));
            }
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, new string('f', length - folder.Length - 6) + ".fits");
            Assert.That(path.Length, Is.EqualTo(length));
            return path;
        }
    }
}