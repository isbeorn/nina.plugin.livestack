using NINA.Image.ImageAnalysis;
using NINA.Image.ImageData;
using NINA.Plugin.Livestack;
using NINA.Plugin.Livestack.Image;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace nina.plugin.livestack.test {
    public class PreviewPixelTests {
        [TestCase(1, 1)]
        [TestCase(1, 5)]
        [TestCase(5, 1)]
        [TestCase(2, 2)]
        [TestCase(6, 4)]
        [TestCase(7, 5)]
        [TestCase(257, 129)]
        public void DownsamplingKeepsExactBlockAveragesIncludingPartialEdges(int width, int height) {
            using Bitmap source = new(width, height, PixelFormat.Format16bppGrayScale);
            ushort[] pixels = Enumerable.Range(0, width * height).Select(i => (ushort)((i * 7919L) % 65536)).ToArray();
            pixels[0] = ushort.MaxValue;
            BitmapData input = source.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format16bppGrayScale);
            try {
                for (int y = 0; y < height; y++) {
                    for (int x = 0; x < width; x++) {
                        Marshal.WriteInt16(input.Scan0 + y * input.Stride + x * 2, unchecked((short)pixels[y * width + x]));
                    }
                }
            } finally {
                source.UnlockBits(input);
            }
            foreach (int factor in new[] { 1, 2, 3, 4 }) {
                using Bitmap result = ImageMath.Instance.DownsampleGray16(source, factor);
                Assert.That(result.Width, Is.EqualTo((width + factor - 1) / factor));
                Assert.That(result.Height, Is.EqualTo((height + factor - 1) / factor));
                BitmapData output = result.LockBits(new Rectangle(0, 0, result.Width, result.Height), ImageLockMode.ReadOnly, PixelFormat.Format16bppGrayScale);
                try {
                    for (int y = 0; y < result.Height; y++) {
                        for (int x = 0; x < result.Width; x++) {
                            IEnumerable<int> samples = from yy in Enumerable.Range(y * factor, Math.Min(factor, height - y * factor))
                                                       from xx in Enumerable.Range(x * factor, Math.Min(factor, width - x * factor))
                                                       select (int)pixels[yy * width + xx];
                            ushort expected = (ushort)(samples.Sum() / samples.Count());
                            ushort actual = unchecked((ushort)Marshal.ReadInt16(output.Scan0 + y * output.Stride + x * 2));
                            Assert.That(actual, Is.EqualTo(expected), $"Factor {factor}, pixel ({x}, {y})");
                        }
                    }
                } finally {
                    result.UnlockBits(output);
                }
            }
        }

        [Test]
        public void SaturationPreservesEveryUshortLevelAndAdjacentFloatBoundaries() {
            for (int level = 0; level <= ushort.MaxValue; level++) {
                float normalized = level / (float)ushort.MaxValue;
                foreach (float value in new[] { normalized, MathF.BitDecrement(normalized), MathF.BitIncrement(normalized) }) {
                    ushort expected = (ushort)Math.Clamp(value * ushort.MaxValue, 0, ushort.MaxValue);
                    Assert.That(Extensions.ToUShort(value), Is.EqualTo(expected), $"Level {level}, value {value:R}");
                }
            }
        }

        [TestCase(0f, 0)]
        [TestCase(0.5f, 32767)]
        [TestCase(1f, 65535)]
        [TestCase(1.1f, 65535)]
        [TestCase(-0.1f, 0)]
        [TestCase(float.PositiveInfinity, 65535)]
        [TestCase(float.NegativeInfinity, 0)]
        [TestCase(float.NaN, 0)]
        public void BitmapAndOscConversionSaturateWithoutChangingSource(float value, int expected) {
            float[] pixels = { value };
            using ImageMath.BitmapWithMedian preview = ImageMath.Instance.CreateGrayBitmap(pixels, 1, 1);
            BitmapData data = preview.Bitmap.LockBits(new Rectangle(0, 0, 1, 1), ImageLockMode.ReadOnly, PixelFormat.Format16bppGrayScale);
            try {
                Assert.That(unchecked((ushort)Marshal.ReadInt16(data.Scan0)), Is.EqualTo(expected));
            } finally {
                preview.Bitmap.UnlockBits(data);
            }
            Assert.That(pixels.ToUShortArray()[0], Is.EqualTo(expected));
            Assert.That(pixels[0], Is.EqualTo(value));
        }

        [TestCase(3.0)]
        [TestCase(0.8)]
        [TestCase(0.5)]
        [TestCase(0.2)]
        public void SubAduStackPreviewResolvesMadAndStretchesSmoothlyAcrossOffsets(double sigmaAdu) {
            const int width = 256;
            const int height = 256;
            const double stretchFactor = 0.2;
            const double blackClipping = -2.8;
            double expectedMadAdu = sigmaAdu * 0.67448975;
            ImageProperties properties = new(width, height, 16, false, 100, 10);

            foreach (double offset in new[] { 0.0, 0.2, 0.4, 0.6, 0.8 }) {
                float[] pixels = CreateGaussianPixels(width * height, 300.0 + offset, sigmaAdu, seed: 1000 + (int)(offset * 10));
                using ImageMath.BitmapWithMedian preview = LiveStackPreview.CreateStretchedBitmap(pixels, properties, stretchFactor, blackClipping, downsample: 1, CancellationToken.None);

                Assert.That(preview.Median, Is.EqualTo(300.0 + offset).Within(0.05), $"sigma={sigmaAdu}, offset={offset}");
                Assert.That(preview.MedianAbsoluteDeviation, Is.EqualTo(expectedMadAdu).Within(Math.Max(0.02, expectedMadAdu * 0.05)), $"sigma={sigmaAdu}, offset={offset}");

                ushort[] stretched = ReadGray16Pixels(preview.Bitmap);
                int distinctLevels = stretched.Distinct().Count();
                int extremeCount = stretched.Count(p => p == 0 || p == ushort.MaxValue);
                Array.Sort(stretched);
                ushort stretchedMedian = stretched[stretched.Length / 2];

                Assert.That(distinctLevels, Is.GreaterThan(500), $"Sub-ADU stretch should stay smooth instead of posterizing (sigma={sigmaAdu}, offset={offset}).");
                Assert.That(extremeCount, Is.LessThan(stretched.Length / 10), $"Background must not collapse into a black/white threshold (sigma={sigmaAdu}, offset={offset}).");
                Assert.That(stretchedMedian, Is.EqualTo(stretchFactor * ushort.MaxValue).Within(250), $"Stretched median should track target stretch factor (sigma={sigmaAdu}, offset={offset}).");
            }
        }

        [TestCase(0f)]
        [TestCase(0.4f)]
        [TestCase(1f)]
        public void FlatOrEmptyChannelsDoNotCollapseToBinaryThreshold(float level) {
            const int width = 64;
            const int height = 64;
            const double stretchFactor = 0.2;
            float[] pixels = Enumerable.Repeat(level, width * height).ToArray();
            ImageProperties properties = new(width, height, 16, false, 100, 10);

            using ImageMath.BitmapWithMedian preview = LiveStackPreview.CreateStretchedBitmap(pixels, properties, stretchFactor, -2.8, downsample: 1, CancellationToken.None);
            ushort[] stretched = ReadGray16Pixels(preview.Bitmap);
            ushort expected = (ushort)Math.Round(stretchFactor * ushort.MaxValue);

            Assert.That(preview.Median, Is.EqualTo(level * ushort.MaxValue).Within(0.01));
            Assert.That(preview.MedianAbsoluteDeviation, Is.EqualTo(0.0).Within(1e-4));
            Assert.That(stretched.Distinct().Count(), Is.EqualTo(1));
            Assert.That(stretched[0], Is.EqualTo(expected).Within(50));
        }

        [Test]
        public void SingleUlpFloatJitterOnFlatChannelStaysUniform() {
            const int width = 64;
            const int height = 64;
            float[] pixels = new float[width * height];
            for (int i = 0; i < pixels.Length; i++) {
                pixels[i] = (i & 1) == 0 ? 0.4f : MathF.BitIncrement(0.4f);
            }
            ImageProperties properties = new(width, height, 16, false, 100, 10);

            using ImageMath.BitmapWithMedian preview = LiveStackPreview.CreateStretchedBitmap(pixels, properties, 0.2, -2.8, downsample: 1, CancellationToken.None);
            ushort[] stretched = ReadGray16Pixels(preview.Bitmap);

            Assert.That(stretched.Max() - stretched.Min(), Is.LessThan(500));
            Assert.That(stretched, Has.None.EqualTo(0));
            Assert.That(stretched, Has.None.EqualTo(ushort.MaxValue));
        }

        [Test]
        public void LargeSubAduFrameMatchesExpectedMedianAndMad() {
            const int width = 600;
            const int height = 600;
            const double meanAdu = 300.4;
            const double sigmaAdu = 0.4;
            float[] pixels = CreateGaussianPixels(width * height, meanAdu, sigmaAdu, seed: 4242);
            ImageProperties properties = new(width, height, 16, false, 100, 10);

            using ImageMath.BitmapWithMedian preview = LiveStackPreview.CreateStretchedBitmap(pixels, properties, 0.2, -2.8, downsample: 1, CancellationToken.None);
            ushort[] stretched = ReadGray16Pixels(preview.Bitmap);

            Assert.That(preview.Median, Is.EqualTo(meanAdu).Within(0.02));
            Assert.That(preview.MedianAbsoluteDeviation, Is.EqualTo(sigmaAdu * 0.67448975).Within(0.015));
            Assert.That(stretched.Distinct().Count(), Is.GreaterThan(1000));
        }

        [TestCase(16, 1200.0, 20.0)]
        [TestCase(16, 45000.0, 20.0)]
        [TestCase(12, 300.0, 15.0)]
        public void NormalNoiseStretchMatchesNinaRemappingAcrossBitDepthsAndBrightness(int bitDepth, double meanAdu, double sigmaAdu) {
            const int width = 128;
            const int height = 128;
            const double stretchFactor = 0.2;
            const double blackClipping = -2.8;
            float[] pixels = CreateGaussianPixels(width * height, meanAdu, sigmaAdu, seed: bitDepth * 100 + (int)meanAdu);
            ImageProperties properties = new(width, height, bitDepth, false, 100, 10);

            using ImageMath.BitmapWithMedian actual = LiveStackPreview.CreateStretchedBitmap(pixels, properties, stretchFactor, blackClipping, downsample: 1, CancellationToken.None);
            using ImageMath.BitmapWithMedian baseline = ImageMath.Instance.CreateGrayBitmap(pixels, width, height);
            ColorRemappingGeneral filter = ImageUtility.GetColorRemappingFilter(new MedianOnlyStatistics(actual.Median, actual.MedianAbsoluteDeviation, bitDepth), stretchFactor, blackClipping, PixelFormats.Gray16);
            filter.ApplyInPlace(baseline.Bitmap);

            ushort[] actualPixels = ReadGray16Pixels(actual.Bitmap);
            ushort[] baselinePixels = ReadGray16Pixels(baseline.Bitmap);
            double meanAbsoluteDiff = actualPixels.Zip(baselinePixels, (a, b) => Math.Abs(a - b)).Average();

            Assert.That(meanAbsoluteDiff, Is.LessThan(200.0), "Direct float stretch should match N.I.N.A. remapping up to integer-input quantization.");
        }

        private static float[] CreateGaussianPixels(int length, double meanAdu, double sigmaAdu, int seed) {
            Random rng = new(seed);
            float[] pixels = new float[length];
            for (int i = 0; i < length; i += 2) {
                double u1 = 1.0 - rng.NextDouble();
                double u2 = 1.0 - rng.NextDouble();
                double mag = Math.Sqrt(-2.0 * Math.Log(u1));
                double z0 = mag * Math.Cos(2.0 * Math.PI * u2);
                double z1 = mag * Math.Sin(2.0 * Math.PI * u2);
                pixels[i] = (float)((meanAdu + (sigmaAdu * z0)) / ushort.MaxValue);
                if (i + 1 < length) {
                    pixels[i + 1] = (float)((meanAdu + (sigmaAdu * z1)) / ushort.MaxValue);
                }
            }
            return pixels;
        }

        private static ushort[] ReadGray16Pixels(Bitmap bitmap) {
            ushort[] pixels = new ushort[bitmap.Width * bitmap.Height];
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format16bppGrayScale);
            try {
                for (int y = 0; y < bitmap.Height; y++) {
                    for (int x = 0; x < bitmap.Width; x++) {
                        pixels[(y * bitmap.Width) + x] = unchecked((ushort)Marshal.ReadInt16(data.Scan0 + (y * data.Stride) + (x * 2)));
                    }
                }
            } finally {
                bitmap.UnlockBits(data);
            }
            return pixels;
        }
    }
}
