using Moq;
using Newtonsoft.Json;
using NINA.Core.Model;
using NINA.Core.Utility.WindowService;
using NINA.Image.FileFormat;
using NINA.Image.FileFormat.FITS;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.Plugin.Livestack;
using NINA.Plugin.Livestack.Image;
using NINA.Plugin.Livestack.Instructions;
using NINA.Plugin.Livestack.TestSupport;
using NINA.Profile;
using NINA.Profile.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using System.Collections;
using System.Reflection;
using CFitsioFITSReader = NINA.Plugin.Livestack.CFitsioFITSReader;

namespace nina.plugin.livestack.test {
    [NonParallelizable]
    [Apartment(ApartmentState.STA)]
    public class CalibrationBinningTests {
        private string directory = null!;
        private Livestack plugin = null!;
        private const int Width = 16, Height = 16;

        [SetUp]
        public void Setup() {
            Mock<IProfileService> profile = new() { DefaultValue = DefaultValue.Mock };
            profile.SetupGet(p => p.ActiveProfile.PluginSettings).Returns(new PluginSettings());
            plugin = new Livestack(profile.Object, Mock.Of<IImageDataFactory>(), Mock.Of<IWindowServiceFactory>()) { UseBiasForLights = true };
            directory = Path.Combine(Path.GetTempPath(), "LivestackBinning-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
        }

        [TearDown]
        public async Task Teardown() {
            await plugin.Teardown();
            Directory.Delete(directory, true);
        }

        [Test]
        public void BiasDarkAndFlatSelectMatchingBinningAndRejectMismatch([Values] bool useReference) {
            string lightPath = WriteFits("light", 0.5f);
            string bias1Path = WriteFits("bias1", 0.05f);
            string bias2Path = WriteFits("bias2", 0.10f);
            string dark1Path = WriteFits("dark1", 0.02f);
            string dark2Path = WriteFits("dark2", 0.04f);
            string flat1Path = WriteFits("flat1", 0.50f);
            string flat2Path = WriteFits("flat2", 0.25f);

            CalibrationFrameMeta[] masters = {
                Meta(CalibrationFrameType.BIAS, bias1Path, 1, 1, 0.05f),
                Meta(CalibrationFrameType.BIAS, bias2Path, 2, 2, 0.10f),
                Meta(CalibrationFrameType.DARK, dark1Path, 1, 1, 0.02f),
                Meta(CalibrationFrameType.DARK, dark2Path, 2, 2, 0.04f),
                Meta(CalibrationFrameType.FLAT, flat1Path, 1, 1, 1.00f),
                Meta(CalibrationFrameType.FLAT, flat2Path, 2, 2, 1.00f)
            };

            float bin1 = CalibrateLightFirstPixel(lightPath, masters, 1, 1, useReference);
            float bin2 = CalibrateLightFirstPixel(lightPath, masters, 2, 2, useReference);
            float bin3 = CalibrateLightFirstPixel(lightPath, masters, 3, 3, useReference);

            // bin 1x1: (0.5 - 0.05 - 0.02) * (1.0 / 0.5) = 0.86
            Assert.That(bin1, Is.EqualTo(0.86f).Within(1e-5));
            // bin 2x2: (0.5 - 0.10 - 0.04) * (1.0 / 0.25) = 1.44
            Assert.That(bin2, Is.EqualTo(1.44f).Within(1e-5));
            // bin 3x3: no masters match -> raw light value 0.5
            Assert.That(bin3, Is.EqualTo(0.50f).Within(1e-5));
        }

        [Test]
        public void SingleAxisIgnoreMatchesCorrectly([Values] bool useReference) {
            string lightPath = WriteFits("light", 0.5f);
            string ignoreXDark = WriteFits("dark_ignx", 0.10f);
            string ignoreYDark = WriteFits("dark_igny", 0.20f);

            CalibrationFrameMeta[] onlyIgnoreX = { Meta(CalibrationFrameType.DARK, ignoreXDark, -1, 2, 0.10f) };
            Assert.That(CalibrateLightFirstPixel(lightPath, onlyIgnoreX, 1, 2, useReference), Is.EqualTo(0.40f).Within(1e-5));
            Assert.That(CalibrateLightFirstPixel(lightPath, onlyIgnoreX, 1, 1, useReference), Is.EqualTo(0.50f).Within(1e-5));

            CalibrationFrameMeta[] onlyIgnoreY = { Meta(CalibrationFrameType.DARK, ignoreYDark, 2, -1, 0.20f) };
            Assert.That(CalibrateLightFirstPixel(lightPath, onlyIgnoreY, 2, 1, useReference), Is.EqualTo(0.30f).Within(1e-5));
            Assert.That(CalibrateLightFirstPixel(lightPath, onlyIgnoreY, 1, 1, useReference), Is.EqualTo(0.50f).Within(1e-5));
        }

        [Test]
        public void ExactBinningBeatsWildcardRegardlessOfRegistrationOrder(
            [Values(CalibrationFrameType.BIAS, CalibrationFrameType.DARK, CalibrationFrameType.FLAT)] CalibrationFrameType type,
            [Values] bool useReference) {
            string lightPath = WriteFits("light", 0.5f);
            string wildcardPath = WriteFits("wildcard", type == CalibrationFrameType.FLAT ? 0.50f : 0.10f);
            string partialPath = WriteFits("partial", type == CalibrationFrameType.FLAT ? 0.40f : 0.15f);
            string exactPath = WriteFits("exact", type == CalibrationFrameType.FLAT ? 0.25f : 0.20f);

            // Register wildcard first, partial second, exact last to verify specificity beats order.
            CalibrationFrameMeta[] allThree = {
                Meta(type, wildcardPath, -1, -1, 1.0f),
                Meta(type, partialPath, 2, -1, 1.0f),
                Meta(type, exactPath, 2, 2, 1.0f)
            };
            float exactExpected = type == CalibrationFrameType.FLAT ? 0.5f * (1.0f / 0.25f) : 0.30f;
            Assert.That(CalibrateLightFirstPixel(lightPath, allThree, 2, 2, useReference), Is.EqualTo(exactExpected).Within(1e-5));

            // Without exact, single-axis match beats dual-axis wildcard.
            CalibrationFrameMeta[] wildcardAndPartial = {
                Meta(type, wildcardPath, -1, -1, 1.0f),
                Meta(type, partialPath, 2, -1, 1.0f)
            };
            float partialExpected = type == CalibrationFrameType.FLAT ? 0.5f * (1.0f / 0.40f) : 0.35f;
            Assert.That(CalibrateLightFirstPixel(lightPath, wildcardAndPartial, 2, 2, useReference), Is.EqualTo(partialExpected).Within(1e-5));

            // Frame 3x3 only matches the dual-axis wildcard.
            float wildcardExpected = type == CalibrationFrameType.FLAT ? 0.5f * (1.0f / 0.50f) : 0.40f;
            Assert.That(CalibrateLightFirstPixel(lightPath, allThree, 3, 3, useReference), Is.EqualTo(wildcardExpected).Within(1e-5));
        }

        [Test]
        public void CachedMasterInvalidatesWhenBinningMetadataChanges() {
            string lightPath = WriteFits("light", 0.5f);
            string darkPath = WriteFits("dark", 0.1f);
            CalibrationFrameMeta dark = Meta(CalibrationFrameType.DARK, darkPath, -1, -1, 0.1f);

            using CalibrationManagerSimd manager = new();
            manager.RegisterDarkMaster(dark);
            using CFitsioFITSReader reader = new(lightPath);

            float[] first = manager.ApplyLightFrameCalibrationInPlace(reader, Width, Height, 60, 100, 10, 2, 2, "L", false);
            Assert.That(first[0], Is.EqualTo(0.4f).Within(1e-5));
            CalibrationManagerSimd.CalibrationMaster cached = SingleCachedMaster(manager);

            // Change metadata from Ignore (-1, -1) to exact (2, 2): still matches 2x2 but cache entry must refresh.
            dark.BinX = 2;
            dark.BinY = 2;
            float[] refreshed = manager.ApplyLightFrameCalibrationInPlace(reader, Width, Height, 60, 100, 10, 2, 2, "L", false);
            Assert.That(refreshed[0], Is.EqualTo(0.4f).Within(1e-5));
            Assert.Throws<ObjectDisposedException>(() => cached.ReadPixelRow(0));

            // Change metadata to 1x1: no longer matches a 2x2 frame.
            dark.BinX = 1;
            dark.BinY = 1;
            float[] unmatched = manager.ApplyLightFrameCalibrationInPlace(reader, Width, Height, 60, 100, 10, 2, 2, "L", false);
            Assert.That(unmatched[0], Is.EqualTo(0.5f).Within(1e-5));
        }

        [Test]
        public void StartupMigrationBackfillsLegacyEntriesAndPreservesExplicitIgnore() {
            string darkBin2 = WriteFits("dark_bin2", 0.1f, binX: 2, binY: 2);
            string biasNoBin = WriteFits("bias_nobin", 0.05f);
            string flatExplicitIgnore = WriteFits("flat_ignore", 0.5f, binX: 2, binY: 2);

            Mock<IProfileService> profile = new() { DefaultValue = DefaultValue.Mock };
            PluginSettings pluginSettings = new();
            profile.SetupGet(p => p.ActiveProfile.PluginSettings).Returns(pluginSettings);
            PluginOptionsAccessor options = new(profile.Object, Guid.NewGuid());

            // Legacy JSON entries without BinX/BinY properties.
            options.SetValueString(nameof(CalibrationVM.DarkLibrary), JsonConvert.SerializeObject(new[] {
                new { Type = CalibrationFrameType.DARK, Path = darkBin2, Gain = 100, Offset = 10, ExposureTime = 60.0, Filter = "L", Width, Height, Mean = 0.1f }
            }));
            options.SetValueString(nameof(CalibrationVM.BiasLibrary), JsonConvert.SerializeObject(new[] {
                new { Type = CalibrationFrameType.BIAS, Path = biasNoBin, Gain = 100, Offset = 10, ExposureTime = 0.0, Filter = "L", Width, Height, Mean = 0.05f }
            }));
            // New JSON entry with explicit -1/-1 ("Ignore") even though the FITS header has 2x2.
            options.SetValueString(nameof(CalibrationVM.FlatLibrary), new List<CalibrationFrameMeta> {
                new(CalibrationFrameType.FLAT, flatExplicitIgnore, -1, -1, -1, -1, 0, "L", Width, Height, 0.5f)
            }.FromListToString());

            CalibrationVM vm = new(profile.Object, Mock.Of<IImageDataFactory>(), Mock.Of<IWindowServiceFactory>(), options);

            Assert.Multiple(() => {
                // Legacy entry with XBINNING=2, YBINNING=2 is backfilled to 2x2.
                Assert.That(vm.DarkLibrary.Single().BinX, Is.EqualTo(2));
                Assert.That(vm.DarkLibrary.Single().BinY, Is.EqualTo(2));

                // Legacy entry without XBINNING/YBINNING stays -1/-1 (not 1x1) and is persisted as migrated.
                Assert.That(vm.BiasLibrary.Single().BinX, Is.EqualTo(-1));
                Assert.That(vm.BiasLibrary.Single().BinY, Is.EqualTo(-1));
                Assert.That(vm.BiasLibrary.Single().HasBinX, Is.True);
                Assert.That(vm.BiasLibrary.Single().HasBinY, Is.True);
                Assert.That(options.GetValueString(nameof(CalibrationVM.BiasLibrary), ""), Does.Contain("\"BinX\":-1"));

                // Explicit Ignore (-1/-1) is NOT overwritten by the FITS header's 2x2.
                Assert.That(vm.FlatLibrary.Single().BinX, Is.EqualTo(-1));
                Assert.That(vm.FlatLibrary.Single().BinY, Is.EqualTo(-1));
            });

            // Simulate a profile reload / restart: explicit Ignore must still survive.
            profile.Raise(p => p.ProfileChanged += null, EventArgs.Empty);
            Assert.Multiple(() => {
                Assert.That(vm.DarkLibrary.Single().BinX, Is.EqualTo(2));
                Assert.That(vm.DarkLibrary.Single().BinY, Is.EqualTo(2));
                Assert.That(vm.BiasLibrary.Single().BinX, Is.EqualTo(-1));
                Assert.That(vm.BiasLibrary.Single().BinY, Is.EqualTo(-1));
                Assert.That(vm.FlatLibrary.Single().BinX, Is.EqualTo(-1));
                Assert.That(vm.FlatLibrary.Single().BinY, Is.EqualTo(-1));
            });
        }

        [Test]
        public void ExtractBinningHandlesMissingPartialValidAndInvalidCards() {
            FITSHeader empty = new(Width, Height);
            Assert.That(CFitsioFITSReader.ExtractBinning(empty, empty.ExtractMetaData()), Is.EqualTo((-1, -1)));

            FITSHeader partial = new(Width, Height);
            partial.Add("XBINNING", 2, "");
            Assert.That(CFitsioFITSReader.ExtractBinning(partial, partial.ExtractMetaData()), Is.EqualTo((2, -1)));

            FITSHeader valid = new(Width, Height);
            valid.Add("XBINNING", 2, "");
            valid.Add("YBINNING", 3, "");
            Assert.That(CFitsioFITSReader.ExtractBinning(valid, valid.ExtractMetaData()), Is.EqualTo((2, 3)));

            FITSHeader invalid = new(Width, Height);
            invalid.Add("XBINNING", "bad", "");
            invalid.Add("YBINNING", 0, "");
            Assert.That(CFitsioFITSReader.ExtractBinning(invalid, invalid.ExtractMetaData()), Is.EqualTo((-1, -1)));
        }

        [TestCase(2, 2, 2, 2)]
        [TestCase(-1, -1, -1, -1)]
        public async Task StackFlatsRecordsBinningOnGeneratedSessionFlatMaster(int inputBinX, int inputBinY, int expectedBinX, int expectedBinY) {
            await using CaptureTestContext host = new();
            StackFlats instruction = new(host.Profile.Object, host.ImageSave.Object, Mock.Of<IApplicationStatusMediator>()) { WaitForStack = true };
            instruction.SequenceBlockInitialize();
            try {
                for (int i = 0; i < 3; i++) {
                    Mock<IImageData> image = host.Image("FLAT");
                    image.Object.MetaData.Camera.BinX = inputBinX;
                    image.Object.MetaData.Camera.BinY = inputBinY;
                    string path = Path.Combine(host.DirectoryPath, Guid.NewGuid().ToString("N") + ".fits");
                    image.Setup(x => x.SaveToDisk(It.IsAny<FileSaveInfo>(), It.IsAny<CancellationToken>(), true, It.IsAny<IList<ImagePattern>>()))
                        .Returns(() => {
                            CFitsioFITSExtendedWriter writer = new(path, Enumerable.Repeat(0.5f, Width * Height).ToArray(), Width, Height);
                            writer.PopulateHeaderCards(image.Object.MetaData);
                            writer.Close();
                            return Task.FromResult(path);
                        });
                    await host.Capture!(host, CaptureTestContext.Event(image.Object));
                }

                await instruction.Execute(null!, CancellationToken.None);
                CalibrationFrameMeta master = LivestackMediator.CalibrationVM.SessionFlatLibrary.Single();
                Assert.That(master.BinX, Is.EqualTo(expectedBinX));
                Assert.That(master.BinY, Is.EqualTo(expectedBinY));
            } finally {
                instruction.SequenceBlockTeardown();
            }
        }

        private float CalibrateLightFirstPixel(string lightPath, CalibrationFrameMeta[] masters, int binX, int binY, bool useReference) {
            using CFitsioFITSReader reader = new(lightPath);
            if (useReference) {
                using CalibrationReference reference = new();
                foreach (CalibrationFrameMeta master in masters) {
                    Register(reference, master);
                }
                return reference.ApplyLightFrameCalibrationInPlace(reader, Width, Height, 60, 100, 10, binX, binY, "L", false)[0];
            }

            using CalibrationManagerSimd simd = new();
            foreach (CalibrationFrameMeta master in masters) {
                Register(simd, master);
            }
            return simd.ApplyLightFrameCalibrationInPlace(reader, Width, Height, 60, 100, 10, binX, binY, "L", false)[0];
        }

        private static void Register(CalibrationReference manager, CalibrationFrameMeta master) {
            switch (master.Type) {
                case CalibrationFrameType.BIAS: manager.RegisterBiasMaster(master); break;
                case CalibrationFrameType.DARK: manager.RegisterDarkMaster(master); break;
                case CalibrationFrameType.FLAT: manager.RegisterFlatMaster(master); break;
            }
        }

        private static void Register(ICalibrationManager manager, CalibrationFrameMeta master) {
            switch (master.Type) {
                case CalibrationFrameType.BIAS: manager.RegisterBiasMaster(master); break;
                case CalibrationFrameType.DARK: manager.RegisterDarkMaster(master); break;
                case CalibrationFrameType.FLAT: manager.RegisterFlatMaster(master); break;
            }
        }

        private static CalibrationManagerSimd.CalibrationMaster SingleCachedMaster(CalibrationManagerSimd manager) {
            IDictionary cache = (IDictionary)typeof(CalibrationManagerSimd).GetField("masterCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager)!;
            return cache.Values.Cast<CalibrationManagerSimd.CalibrationMaster>().Single();
        }

        private static CalibrationFrameMeta Meta(CalibrationFrameType type, string path, int binX, int binY, float mean) =>
            new(type, path, 100, 10, binX, binY, 60, "L", Width, Height, mean);

        private string WriteFits(string name, float value, int? binX = null, int? binY = null) {
            string path = Path.Combine(directory, name + ".fits");
            CFitsioFITSExtendedWriter writer = new(path, Enumerable.Repeat(value, Width * Height).ToArray(), Width, Height);
            if (binX.HasValue) {
                writer.AddHeader("XBINNING", binX.Value, "X axis binning factor");
            }
            if (binY.HasValue) {
                writer.AddHeader("YBINNING", binY.Value, "Y axis binning factor");
            }
            writer.Close();
            return path;
        }
    }
}
