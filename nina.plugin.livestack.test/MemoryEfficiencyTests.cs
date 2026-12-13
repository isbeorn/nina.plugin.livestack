using NINA.Image.ImageData;
using NINA.Plugin.Livestack.Image;

namespace nina.plugin.livestack.test {
    public class MemoryEfficiencyTests {
        [TestCase(1)]
        [TestCase(2)]
        public void HotPixelCleanupPreservesNeighborsAndCorrectsCenterAndCornerOutliers(int radius) {
            const int width = 15, height = 11;
            float[] image = Enumerable.Repeat(0.1f, width * height).ToArray();
            image[0] = image[^1] = image[5 * width + 7] = 0.9f;
            ImageMath.Instance.RemoveHotPixelOutliers(image, width, height, radius);
            Assert.That(image, Is.All.EqualTo(0.1f).Within(1e-6));
        }

        [Test]
        public void HotPixelCleanupOnBayerDataComparesOnlySameColorPixels() {
            const int width = 32, height = 24;
            float[] image = new float[width * height];
            for (int y = 0; y < height; y++) {
                for (int x = 0; x < width; x++) {
                    float level = (x & 1) == 0 && (y & 1) == 0 ? 0.0086f : (x & 1) == 1 && (y & 1) == 1 ? 0.0217f : 0.0241f;
                    image[y * width + x] = level + 0.0001f * ((x * 7 + y * 13) % 5);
                }
            }
            float[] clean = (float[])image.Clone();
            int hotRed = 10 * width + 12, hotBlue = 11 * width + 13;
            image[hotRed] = image[hotBlue] = 0.9f;

            ImageMath.Instance.RemoveHotPixelOutliers(image, width, height, neighborStep: 2);

            Assert.That(image[hotRed], Is.EqualTo(clean[hotRed]).Within(0.0005f));
            Assert.That(image[hotBlue], Is.EqualTo(clean[hotBlue]).Within(0.0005f));
            image[hotRed] = clean[hotRed];
            image[hotBlue] = clean[hotBlue];
            Assert.That(image, Is.EqualTo(clean));
        }

        [Test]
        public void HotPixelCleanupReusesScratchAfterWarmup() {
            float[] image = Enumerable.Repeat(0.1f, 257 * 129).ToArray();
            ImageMath.Instance.RemoveHotPixelOutliers(image, 257, 129);
            long start = GC.GetTotalAllocatedBytes(true);
            ImageMath.Instance.RemoveHotPixelOutliers(image, 257, 129);
            long allocated = GC.GetTotalAllocatedBytes(true) - start;
            Assert.That(allocated, Is.LessThan(image.Length * sizeof(float)));
        }

        [TestCase(255, false)]
        [TestCase(255, true)]
        [TestCase(65535, false)]
        [TestCase(65535, true)]
        public void CounterPromotionPreservesCountsAndMissingCoverage(int boundary, bool ushortInput) {
            LiveStackBag bag = new("target", "L", new ImageProperties(2, 1, 16, false, 100, 10), new ImageMetaData(), new());
            bag.Add(new[] { 0.2f, 0.2f });
            float[] source = { 0.6f, 0.6f };
            ushort[] source16 = { 39321, 39321 };
            double[,] shifted = AlignmentSafetyTests.Matrix(tx: 1);
            for (int frame = 1; frame < boundary; frame++) {
                if (ushortInput) {
                    bag.AddTransformed(source16, shifted, false);
                } else {
                    bag.AddTransformed(source, shifted, false);
                }
            }
            float[] before = (float[])bag.Stack.Clone();
            Assert.Throws<ArgumentException>(() => bag.AddTransformed(source, AlignmentSafetyTests.Matrix(a: 2), false));
            Assert.That(bag.Stack, Is.EqualTo(before));
            Assert.That(bag.ImageCount, Is.EqualTo(boundary));
            bag.Add(new[] { 0.8f, 0.8f });
            Assert.That(bag.ImageCount, Is.EqualTo(boundary + 1));
            Assert.That(bag.Stack[1], Is.EqualTo(0.5f).Within(1e-6));
            Assert.That(bag.Stack[0], Is.EqualTo((0.2 + 0.6 * (boundary - 1) + 0.8) / (boundary + 1)).Within(1e-4));

            bag.ForcePushReference(bag.Properties, bag.ReferenceImageStars, new[] { 0.2f, 0.2f });
            bag.Add(new[] { 0.6f, 0.6f });
            Assert.That(bag.ImageCount, Is.EqualTo(2));
            Assert.That(bag.Stack, Is.All.EqualTo(0.4f).Within(1e-6));
        }

        [TestCase(255, sizeof(ushort))]
        [TestCase(65535, sizeof(uint))]
        public void CountStorageGrowsOnlyAtPromotion(int boundary, int bytesPerCount) {
            const int width = 257;
            LiveStackBag bag = new("target", "L", new ImageProperties(width, 1, 16, false, 100, 10), new ImageMetaData(), new());
            bag.Add(new float[width]);
            float[] source = Enumerable.Repeat(0.6f, width).ToArray();
            for (int frame = 1; frame < boundary - 1; frame++) {
                bag.Add(source);
            }
            long ordinary = MeasureAddition();
            long promotion = MeasureAddition();
            long afterPromotion = MeasureAddition();

            Assert.That(promotion - ordinary, Is.InRange((long)width * bytesPerCount, (long)width * bytesPerCount + 1024));
            Assert.That(afterPromotion, Is.LessThanOrEqualTo(ordinary + 128), "Subsequent frames must reuse the promoted count buffer.");

            long MeasureAddition() {
                long start = GC.GetAllocatedBytesForCurrentThread();
                bag.Add(source);
                return GC.GetAllocatedBytesForCurrentThread() - start;
            }
        }

        [TestCase(0.0)]
        [TestCase(0.7)]
        [TestCase(1.0)]
        public void BackgroundPreviewCanReuseItsInputWithoutChangingTheResult(double amount) {
            const int width = 127, height = 91;
            float[] original = Enumerable.Range(0, width * height).Select(i => 0.1f + 0.2f * (i % width) / width + (i % 47 == 0 ? 0.3f : 0)).ToArray();
            float[] expected = ImageMath.Instance.CreateBackgroundExtractedPreview(original, width, height, amount);
            float[] inplace = (float[])original.Clone();
            ImageMath.Instance.CreateBackgroundExtractedPreviewInto(inplace, inplace, width, height, amount);
            FloatAssert.AreEqual(expected, inplace, absTol: 0, relTol: 0);
        }

        [Test]
        public void InitialContributionCountsUseAtMostOneBytePerPixel() {
            const int length = 1000000;
            float[] pixels = new float[length];
            LiveStackBag warmup = new("target", "L", new ImageProperties(1, 1, 16, false, 100, 10), new ImageMetaData(), new());
            warmup.Add(new float[1]);
            LiveStackBag bag = new("target", "L", new ImageProperties(1000, 1000, 16, false, 100, 10), new ImageMetaData(), new());
            long before = GC.GetAllocatedBytesForCurrentThread();
            bag.Add(pixels);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(allocated, Is.LessThan(length + 4096));
            Assert.That(bag.Stack, Is.SameAs(pixels));
        }

        [TestCase(1)]
        [TestCase(2)]
        public void HotPixelCleanupVectorizedPathMatchesReferenceAcrossAllRegions(int step) {
            const int width = 131, height = 97;
            Random rng = new(900 + step);
            float[] original = new float[width * height];
            for (int y = 0; y < height; y++) {
                for (int x = 0; x < width; x++) {
                    float baseLevel = step == 2
                        ? (((x & 1) == 0 && (y & 1) == 0) ? 0.1f : ((x & 1) == 1 && (y & 1) == 1) ? 0.25f : 0.18f)
                        : 0.15f;
                    original[(y * width) + x] = baseLevel + (float)((rng.NextDouble() - 0.5) * 0.004);
                }
            }
            // Inject hot and cold outliers on corners, borders, AVX2 interior and scalar tail.
            foreach (int idx in new[] { 0, width - 1, (height - 1) * width, (height * width) - 1, 1 * width + 1, 10 * width + 12, 50 * width + 129, 95 * width + 64 }) {
                original[idx] = (idx & 1) == 0 ? 0.95f : 0.001f;
            }

            float[] expected = new float[original.Length];
            for (int y = 0; y < height; y++) {
                for (int x = 0; x < width; x++) {
                    float sum = 0f, sumSq = 0f;
                    int count = 0;
                    for (int dy = -1; dy <= 1; dy++) {
                        for (int dx = -1; dx <= 1; dx++) {
                            if (dx == 0 && dy == 0) { continue; }
                            int nx = x + (dx * step), ny = y + (dy * step);
                            if (nx >= 0 && nx < width && ny >= 0 && ny < height) {
                                float v = original[(ny * width) + nx];
                                sum += v;
                                sumSq += v * v;
                                count++;
                            }
                        }
                    }
                    float mean = sum / count;
                    float stdDev = (float)Math.Sqrt(Math.Max((sumSq / count) - (mean * mean), 0f));
                    int index = (y * width) + x;
                    expected[index] = Math.Abs(original[index] - mean) > 10.0 * stdDev ? mean : original[index];
                }
            }

            float[] actual = (float[])original.Clone();
            ImageMath.Instance.RemoveHotPixelOutliers(actual, width, height, neighborSize: 1, outlierFactor: 10.0, neighborStep: step);
            FloatAssert.AreEqual(expected, actual, absTol: 1e-6f, relTol: 1e-6f);
        }

        [Test]
        public void LargeFrameBackgroundExtractionFlattensGradientWhilePreservingStars() {
            const int width = 1291, height = 967;
            float[] original = new float[width * height];
            Random rng = new(5150);
            for (int y = 0; y < height; y++) {
                double yn = (2.0 * y / (height - 1)) - 1.0;
                for (int x = 0; x < width; x++) {
                    double xn = (2.0 * x / (width - 1)) - 1.0;
                    double gradient = 0.25 + (0.08 * xn) - (0.06 * yn) + (0.04 * xn * xn) + (0.03 * yn * yn) - (0.02 * xn * yn);
                    original[(y * width) + x] = (float)(gradient + ((rng.NextDouble() - 0.5) * 0.002));
                }
            }
            // Place synthetic stars across the frame.
            int[] starIndices = { 200 * width + 300, 480 * width + 640, 750 * width + 1000 };
            foreach (int star in starIndices) {
                original[star] = 0.92f;
            }

            float[] extracted = ImageMath.Instance.CreateBackgroundExtractedPreview(original, width, height, 1.0);
            float[] inplace = (float[])original.Clone();
            ImageMath.Instance.CreateBackgroundExtractedPreviewInto(inplace, inplace, width, height, 1.0);
            FloatAssert.AreEqual(extracted, inplace, absTol: 0, relTol: 0);

            // Sample background corners and center: gradient range (~0.24) should collapse to < 0.005.
            float[] bgSamples = {
                extracted[20 * width + 20],
                extracted[20 * width + (width - 21)],
                extracted[(height - 21) * width + 20],
                extracted[(height - 21) * width + (width - 21)],
                extracted[(height / 2) * width + (width / 2)]
            };
            Assert.That(bgSamples.Max() - bgSamples.Min(), Is.LessThan(0.005f), "Large-frame ABE must flatten 2D gradients across corners and center.");
            foreach (int star in starIndices) {
                Assert.That(extracted[star], Is.GreaterThan(0.75f), "ABE must preserve bright stars.");
            }
        }
    }
}
