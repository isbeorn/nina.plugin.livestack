using NINA.Core.Utility;
using NINA.Image.ImageData;
using System;
using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.Plugin.Livestack.Image {
    internal static class LiveStackPreview {
        private const int HistogramBins = ushort.MaxValue + 1;
        private const int RefinedHistogramBins = 4096;
        private const int RefinedInteriorBins = RefinedHistogramBins - 2;
        private const double SufficientMadBins = 32.0;
        private const int MaxRefinementPasses = 3;
        private const double MadToSigma = 1.4826;
        private const double MinimumNormalizedMad = 1e-6;

        internal readonly record struct Settings(double StretchFactor, double BlackClipping,
            bool EnableBackgroundExtraction, double BackgroundExtractionAmount, int Downsample);

        // One expensive renderer across all tabs bounds native bitmaps and managed scratch.
        private static readonly SemaphoreSlim renderLock = new(1, 1);

        internal static async Task RenderAsync(Action render, CancellationToken token) {
            try {
                await renderLock.WaitAsync(token);
                try {
                    await Task.Run(render, token);
                } finally {
                    renderLock.Release();
                }
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                // Canceling a preview keeps the previously published image.
            } catch (Exception ex) {
                Logger.Error(ex);
            }
        }

        // The caller owns the returned bitmap. Source pixels are only read.
        internal static ImageMath.BitmapWithMedian CreateStretchedBitmap(float[] pixels, ImageProperties properties, double stretchFactor, double blackClipping, int downsample, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            int width = properties.Width;
            int height = properties.Height;
            if (width <= 0 || height <= 0 || pixels.Length != checked(width * height)) {
                throw new ArgumentException("Data length does not match width and height dimensions.", nameof(pixels));
            }

            (double median, double mad) = CalculateNormalizedMedianAndMad(pixels, token);
            token.ThrowIfCancellationRequested();

            Bitmap bitmap = CreateStretchedGrayBitmap(pixels, width, height, properties.BitDepth, median, mad, stretchFactor, blackClipping, token);
            try {
                token.ThrowIfCancellationRequested();
                if (downsample > 1) {
                    Bitmap smaller = LivestackMediator.GetImageMath().DownsampleGray16(bitmap, downsample);
                    bitmap.Dispose();
                    bitmap = smaller;
                }

                return new ImageMath.BitmapWithMedian(bitmap, median * ushort.MaxValue, mad * ushort.MaxValue);
            } catch {
                bitmap.Dispose();
                throw;
            }
        }

        internal static (double Median, double MAD) CalculateNormalizedMedianAndMad(float[] pixels, CancellationToken token) {
            int[] counts = ArrayPool<int>.Shared.Rent(HistogramBins);
            try {
                FillCoarseHistogram(pixels, counts, token);

                (double medianBin, double madBins, _, _) = FindMedianAndMadBins(counts, HistogramBins, pixels.Length);
                double binWidth = 1.0 / HistogramBins;
                double median = Math.Clamp((medianBin + 0.5) * binWidth, 0.0, 1.0);
                double mad = madBins * binWidth;

                // Zoom into a local window around the coarse median when 1-ADU binning leaves MAD under-resolved.
                for (int pass = 0; pass < MaxRefinementPasses && madBins < SufficientMadBins; pass++) {
                    token.ThrowIfCancellationRequested();

                    double halfWidth = ((3.0 * madBins) + 3.0) * binWidth;
                    double minHalfWidth = Math.Max(1e-7, Math.Abs(median) * 1e-6);
                    if (halfWidth <= minHalfWidth) {
                        break;
                    }

                    double minVal = median - halfWidth;
                    double maxVal = median + halfWidth;
                    double span = maxVal - minVal;
                    double refinedBinWidth = span / RefinedInteriorBins;

                    FillRefinedHistogram(pixels, counts, minVal, maxVal, token);

                    (double refinedMedianBin, double refinedMadBins, int lowerBoundBin, int upperBoundBin) = FindMedianAndMadBins(counts, RefinedHistogramBins, pixels.Length);
                    if (lowerBoundBin <= 0 || upperBoundBin >= RefinedHistogramBins - 1) {
                        break;
                    }

                    median = Math.Clamp(minVal + ((refinedMedianBin - 0.5) * refinedBinWidth), 0.0, 1.0);
                    mad = refinedMadBins * refinedBinWidth;
                    madBins = refinedMadBins;
                    binWidth = refinedBinWidth;
                }

                return (median, mad);
            } finally {
                ArrayPool<int>.Shared.Return(counts);
            }
        }

        private static void FillCoarseHistogram(float[] pixels, int[] counts, CancellationToken token) {
            Array.Clear(counts, 0, HistogramBins);
            const int lastBin = HistogramBins - 1;
            for (int i = 0; i < pixels.Length; i++) {
                float value = pixels[i];
                int bin;
                if (!(value > 0f)) {
                    bin = 0;
                } else if (value >= 1f) {
                    bin = lastBin;
                } else {
                    bin = (int)(value * HistogramBins);
                    if (bin > lastBin) {
                        bin = lastBin;
                    }
                }
                counts[bin]++;
            }
            token.ThrowIfCancellationRequested();
        }

        private static void FillRefinedHistogram(float[] pixels, int[] counts, double minVal, double maxVal, CancellationToken token) {
            Array.Clear(counts, 0, RefinedHistogramBins);
            double invBinWidth = RefinedInteriorBins / (maxVal - minVal);
            const int lastBin = RefinedHistogramBins - 1;
            const int lastInteriorBin = RefinedHistogramBins - 2;
            for (int i = 0; i < pixels.Length; i++) {
                double clamped = Clamp01(pixels[i]);
                int bin;
                if (clamped < minVal) {
                    bin = 0;
                } else if (clamped >= maxVal) {
                    bin = lastBin;
                } else {
                    bin = 1 + (int)((clamped - minVal) * invBinWidth);
                    if (bin > lastInteriorBin) {
                        bin = lastInteriorBin;
                    }
                }
                counts[bin]++;
            }
            token.ThrowIfCancellationRequested();
        }

        private static (double MedianBin, double MadBins, int LowerBoundBin, int UpperBoundBin) FindMedianAndMadBins(int[] counts, int binCount, int totalCount) {
            int median1 = 0;
            int median2 = 0;
            long occurrences = 0;
            double half = totalCount * 0.5;

            for (int i = 0; i < binCount; i++) {
                occurrences += counts[i];
                if (occurrences > half) {
                    median1 = i;
                    median2 = i;
                    break;
                }
                if (occurrences == half) {
                    median1 = i;
                    for (int j = i + 1; j < binCount; j++) {
                        if (counts[j] > 0) {
                            median2 = j;
                            break;
                        }
                    }
                    break;
                }
            }

            double medianBin = (median1 + median2) * 0.5;
            double madBins = 0.0;
            double? firstMadBins = null;
            occurrences = 0;
            int idxDown = median1;
            int idxUp = median2;

            while (idxDown >= 0 || idxUp < binCount) {
                long added = 0;
                if (idxDown == idxUp) {
                    added = counts[idxUp];
                } else {
                    if (idxDown >= 0) {
                        added += counts[idxDown];
                    }
                    if (idxUp < binCount) {
                        added += counts[idxUp];
                    }
                }

                if (added > 0) {
                    occurrences += added;
                    if (occurrences > half) {
                        double distance = idxUp - medianBin;
                        madBins = firstMadBins.HasValue ? (firstMadBins.Value + distance) * 0.5 : distance;
                        break;
                    }
                    if (occurrences == half) {
                        firstMadBins = idxUp - medianBin;
                    }
                }

                idxDown--;
                idxUp++;
            }

            return (medianBin, madBins, idxDown, idxUp);
        }

        private static Bitmap CreateStretchedGrayBitmap(float[] pixels, int width, int height, int bitDepth, double median, double mad, double stretchFactor, double blackClipping, CancellationToken token) {
            int clampedBitDepth = bitDepth is >= 1 and <= 16 ? bitDepth : 16;
            double bitDepthScale = ushort.MaxValue / (double)((1 << clampedBitDepth) - 1);
            double medianNorm = median * bitDepthScale;
            double effectiveMad = Math.Max(mad * bitDepthScale, MinimumNormalizedMad);

            double shadows;
            double midtones;
            double highlights;
            if (medianNorm > 0.5) {
                shadows = 0.0;
                highlights = medianNorm - (blackClipping * effectiveMad * MadToSigma);
                midtones = MidtonesTransferFunction(stretchFactor, 1.0 - (highlights - medianNorm));
            } else {
                shadows = medianNorm + (blackClipping * effectiveMad * MadToSigma);
                midtones = MidtonesTransferFunction(stretchFactor, medianNorm - shadows);
                highlights = 1.0;
            }

            double offset = (1.0 - highlights) - shadows;
            double mMinus1 = midtones - 1.0;
            double twoMMinus1 = (2.0 * midtones) - 1.0;

            Bitmap grayBitmap = new Bitmap(width, height, PixelFormat.Format16bppGrayScale);
            try {
                Rectangle rect = new Rectangle(0, 0, width, height);
                BitmapData bitmapData = grayBitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format16bppGrayScale);
                try {
                    int stride = bitmapData.Stride / sizeof(ushort);
                    nint scan0 = bitmapData.Scan0;
                    for (int y = 0; y < height; y++) {
                        token.ThrowIfCancellationRequested();
                        StretchRow(pixels, scan0, width, stride, y, bitDepthScale, offset, midtones, mMinus1, twoMMinus1);
                    }
                } finally {
                    grayBitmap.UnlockBits(bitmapData);
                }

                return grayBitmap;
            } catch {
                grayBitmap.Dispose();
                throw;
            }
        }

        private static unsafe void StretchRow(float[] pixels, nint scan0, int width, int stride, int y, double bitDepthScale, double offset, double midtones, double mMinus1, double twoMMinus1) {
            ushort* rowPtr = ((ushort*)scan0) + (y * stride);
            int rowOffset = y * width;
            int x = 0;

            if (Avx2.IsSupported && midtones > 1e-5 && midtones < 0.999 && width >= 8) {
                Vector256<float> zero = Vector256<float>.Zero;
                Vector256<float> half = Vector256.Create(0.5f);
                Vector256<float> one = Vector256.Create(1.0f);
                Vector256<float> scaleVec = Vector256.Create((float)bitDepthScale);
                Vector256<float> offsetVec = Vector256.Create((float)offset);
                Vector256<float> midtonesVec = Vector256.Create((float)midtones);
                Vector256<float> mMinus1Vec = Vector256.Create((float)mMinus1);
                Vector256<float> twoMMinus1Vec = Vector256.Create((float)twoMMinus1);
                Vector256<float> maxUshortVec = Vector256.Create((float)ushort.MaxValue);
                int vectorEnd = width - 7;

                fixed (float* srcBase = pixels) {
                    float* srcRow = srcBase + rowOffset;
                    for (; x < vectorEnd; x += 8) {
                        Vector256<float> value = Vector256.Load(srcRow + x);
                        // Preserve NaN -> 0 behavior matching Clamp01.
                        value = Vector256.ConditionalSelect(Vector256.GreaterThan(value, zero), value, zero);
                        value = Vector256.Min(value, one);

                        Vector256<float> shifted = (value * scaleVec) + offsetVec;
                        shifted = Vector256.Min(Vector256.Max(shifted, zero), one);

                        Vector256<float> stretched = (mMinus1Vec * shifted) / ((twoMMinus1Vec * shifted) - midtonesVec);
                        stretched = Vector256.Min(Vector256.Max(stretched, zero), one);

                        Vector256<float> roundOffset = Vector256.ConditionalSelect(Vector256.LessThan(stretched, half), half, zero);
                        Vector256<float> denorm = (stretched * maxUshortVec) + roundOffset;

                        Vector256<int> ints = Avx.ConvertToVector256Int32WithTruncation(denorm);
                        Vector128<ushort> packed = Sse41.PackUnsignedSaturate(ints.GetLower(), ints.GetUpper());
                        Vector128.Store(packed, rowPtr + x);
                    }
                }
            }

            for (; x < width; x++) {
                double shifted = (Clamp01(pixels[rowOffset + x]) * bitDepthScale) + offset;
                if (shifted <= 0.0) {
                    rowPtr[x] = 0;
                } else if (shifted >= 1.0) {
                    rowPtr[x] = ushort.MaxValue;
                } else {
                    double stretched = (mMinus1 * shifted) / ((twoMMinus1 * shifted) - midtones);
                    rowPtr[x] = DenormalizeUShort(stretched);
                }
            }
        }

        private static double Clamp01(float value) {
            if (!(value > 0f)) {
                return 0.0;
            }
            return value >= 1f ? 1.0 : value;
        }

        private static double MidtonesTransferFunction(double midtones, double x) {
            if (x <= 0.0) {
                return 0.0;
            }
            if (x >= 1.0) {
                return 1.0;
            }
            return ((midtones - 1.0) * x) / ((((2.0 * midtones) - 1.0) * x) - midtones);
        }

        private static ushort DenormalizeUShort(double value) {
            if (!(value > 0.0)) {
                return 0;
            }
            if (value >= 1.0) {
                return ushort.MaxValue;
            }
            return (ushort)((value * ushort.MaxValue) + (value < 0.5 ? 0.5 : 0.0));
        }
    }
}
