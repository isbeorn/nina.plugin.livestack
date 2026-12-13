using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading.Tasks;
using System.Threading;
using System.Windows;
using System.Drawing.Imaging;
using System.Drawing;

namespace NINA.Plugin.Livestack.Image {

    public class ImageMath : IImageMath {
        private const int AbeDefaultBoxSize = 5;
        private const int AbeDefaultBoxSeparation = 5;
        private const int AbeMaxGridAxisSamples = 64;
        private const int AbeMaxAdaptiveBoxSize = 11;
        private const double AbeDefaultGlobalDeviation = 0.8d;
        private const double AbeDefaultGlobalUnbalance = 1.8d;
        private const int AbeDefaultFunctionDegree = 4;

        private static readonly Lazy<ImageMath> lazy = new Lazy<ImageMath>(() => new ImageMath());

        public static ImageMath Instance => lazy.Value;

        private ImageMath() {
        }

        public float[] PercentileClipping(List<CFitsioFITSReader> images, double lowerPercentile, double upperPercentile) {
            return PercentileClipping(images, lowerPercentile, upperPercentile, CancellationToken.None);
        }

        public float[] PercentileClipping(List<CFitsioFITSReader> images, double lowerPercentile, double upperPercentile, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            if (images.Count == 0) { return []; }

            float[] imageMedian = new float[images.Count];
            for (int i = 0; i < images.Count; i++) {
                var image = images[i];
                imageMedian[i] = image.ReadFloatHeader("MEDIAN");
            }
            float[] normalization = new float[images.Count];
            var reference = imageMedian[0];
            for (int i = 0; i < images.Count; i++) {
                normalization[i] = reference / imageMedian[i];
            }

            var first = images.First();
            var width = first.Width;
            var height = first.Height;

            int totalPixels = width * height;
            int numberOfImages = images.Count;

            float[] master = new float[totalPixels];

            float[][] rowBuffers = new float[numberOfImages][];
            float[] pixelValues = ArrayPool<float>.Shared.Rent(numberOfImages);
            float lowerPercentileSingle = (float)lowerPercentile;
            float upperPercentileSingle = (float)upperPercentile;

            try {
                for (int i = 0; i < numberOfImages; i++) {
                    rowBuffers[i] = ArrayPool<float>.Shared.Rent(width);
                }

                for (int idxRow = 0; idxRow < height; idxRow++) {
                    token.ThrowIfCancellationRequested();
                    for (int i = 0; i < numberOfImages; i++) {
                        images[i].ReadPixelRowAsFloat(idxRow, rowBuffers[i]);
                    }

                    int rowOffset = idxRow * width;
                    for (int idxCol = 0; idxCol < width; idxCol++) {
                        for (int i = 0; i < numberOfImages; i++) {
                            pixelValues[i] = rowBuffers[i][idxCol] * normalization[i];
                        }

                        Array.Sort(pixelValues, 0, numberOfImages);
                        float median = GetMedianFromSorted(pixelValues, numberOfImages);
                        float lowerLimit = median - (median * lowerPercentileSingle);
                        float upperLimit = median + (median * upperPercentileSingle);
                        float minAccepted = Math.Min(lowerLimit, upperLimit);
                        float maxAccepted = Math.Max(lowerLimit, upperLimit);

                        float sum = 0f;
                        int count = 0;
                        for (int i = 0; i < numberOfImages; i++) {
                            float pixel = pixelValues[i];
                            if (pixel >= minAccepted && pixel <= maxAccepted) {
                                sum += pixel;
                                count++;
                            }
                        }

                        master[rowOffset + idxCol] = count == 0 ? median : sum / count;
                    }
                }
            } finally {
                for (int i = 0; i < rowBuffers.Length; i++) {
                    if (rowBuffers[i] != null) {
                        ArrayPool<float>.Shared.Return(rowBuffers[i]);
                    }
                }

                ArrayPool<float>.Shared.Return(pixelValues);
            }
            return master;
        }

        private static float GetMedianFromSorted(float[] values, int length) {
            int middle = length / 2;
            if ((length & 1) == 1) {
                return values[middle];
            }

            return (values[middle - 1] + values[middle]) * 0.5f;
        }

        public Bitmap DownsampleGray16(Bitmap input, int factor) {
            if (factor <= 0) {
                throw new ArgumentException("Downsampling factor must be greater than 0.", nameof(factor));
            }

            int originalWidth = input.Width;
            int originalHeight = input.Height;

            int newWidth = (originalWidth + factor - 1) / factor; // Round up
            int newHeight = (originalHeight + factor - 1) / factor; // Round up

            Bitmap output = new Bitmap(newWidth, newHeight, System.Drawing.Imaging.PixelFormat.Format16bppGrayScale);

            BitmapData inputData = input.LockBits(new Rectangle(0, 0, originalWidth, originalHeight), ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format16bppGrayScale);
            BitmapData outputData = output.LockBits(new Rectangle(0, 0, newWidth, newHeight), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format16bppGrayScale);

            int inputStride = inputData.Stride / 2;  // Stride in 16-bit pixels (not bytes)
            int outputStride = outputData.Stride / 2; // Stride in 16-bit pixels (not bytes)

            unsafe {
                ushort* ptrInput = (ushort*)inputData.Scan0;
                ushort* ptrOutput = (ushort*)outputData.Scan0;

                for (int y = 0; y < newHeight; y++) {
                    int startY = y * factor;
                    if (factor == 2 && startY + 1 < originalHeight) {
                        ushort* top = ptrInput + startY * inputStride;
                        ushort* bottom = top + inputStride;
                        ushort* outputRow = ptrOutput + y * outputStride;
                        int pairs = originalWidth / 2;
                        for (int x = 0; x < pairs; x++) {
                            int left = x * 2;
                            outputRow[x] = (ushort)((top[left] + top[left + 1] + bottom[left] + bottom[left + 1]) / 4);
                        }
                        if ((originalWidth & 1) != 0) {
                            outputRow[pairs] = (ushort)((top[originalWidth - 1] + bottom[originalWidth - 1]) / 2);
                        }
                        continue;
                    }
                    for (int x = 0; x < newWidth; x++) {
                        int sum = 0;
                        int count = 0;

                        // Calculate the starting coordinates in the original image
                        int startX = x * factor;

                        // Iterate over the block of pixels in the original image
                        for (int dy = 0; dy < factor; dy++) {
                            int originalY = startY + dy;
                            if (originalY >= originalHeight) break; // Skip out-of-bounds rows

                            for (int dx = 0; dx < factor; dx++) {
                                int originalX = startX + dx;
                                if (originalX >= originalWidth) break; // Skip out-of-bounds columns

                                // Correctly calculate the pixel index using the stride
                                sum += ptrInput[originalY * inputStride + originalX];
                                count++;
                            }
                        }

                        // Compute the average value for the downsampled pixel
                        ptrOutput[y * outputStride + x] = (ushort)(sum / count);
                    }
                }
            }

            input.UnlockBits(inputData);
            output.UnlockBits(outputData);

            return output;
        }

        public void RemoveHotPixelOutliers(float[] imageData, int width, int height, int neighborSize = 1, double outlierFactor = 10.0, int neighborStep = 1) {
            ArgumentNullException.ThrowIfNull(imageData);
            ArgumentOutOfRangeException.ThrowIfNegative(neighborSize);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(neighborStep);
            if (imageData.Length != AffineResampler.GetLength(width, height)) {
                throw new ArgumentException("Pixels must match the frame dimensions.", nameof(imageData));
            }
            if (neighborSize == 0) {
                return;
            }
            if (neighborSize == 1 && outlierFactor >= 0d && outlierFactor <= 1e18d && width > 2 * neighborStep && height > 2 * neighborStep) {
                RemoveHotPixelOutliersRadius1(imageData, width, height, (float)(outlierFactor * outlierFactor), neighborStep);
                return;
            }

            using ImageBufferLease corrected = ImageBufferPool.Shared.Rent(imageData.Length);
            float[] output = corrected.Buffer;
            double factorSquared = outlierFactor >= 0d ? outlierFactor * outlierFactor : -1d;

            // Read only the original frame until every neighborhood has been evaluated.
            for (int y = 0; y < height; y++) {
                for (int x = 0; x < width; x++) {
                    int index = (y * width) + x;
                    float sum = 0f;
                    float sumSquared = 0f;
                    int count = 0;

                    for (int dy = -neighborSize; dy <= neighborSize; dy++) {
                        int ny = y + (dy * neighborStep);
                        if (ny < 0 || ny >= height) {
                            continue;
                        }
                        int nyOffset = ny * width;
                        for (int dx = -neighborSize; dx <= neighborSize; dx++) {
                            if (dx == 0 && dy == 0) {
                                continue;
                            }
                            int nx = x + (dx * neighborStep);
                            if (nx >= 0 && nx < width) {
                                float neighborValue = imageData[nyOffset + nx];
                                sum += neighborValue;
                                sumSquared += neighborValue * neighborValue;
                                count++;
                            }
                        }
                    }

                    if (count == 0) {
                        output[index] = imageData[index];
                        continue;
                    }

                    float mean = sum / count;
                    float variance = Math.Max((sumSquared / count) - (mean * mean), 0f);
                    float diff = imageData[index] - mean;
                    bool isOutlier = factorSquared >= 0d
                        ? (diff * diff) > (factorSquared * variance)
                        : Math.Abs(diff) > (outlierFactor * Math.Sqrt(variance));
                    output[index] = isOutlier ? mean : imageData[index];
                }
            }
            output.CopyTo(imageData, 0);
        }

        private static unsafe void RemoveHotPixelOutliersRadius1(float[] imageData, int width, int height, float factorSquared, int step) {
            int ringSize = step + 1;
            float[][] ring = new float[ringSize][];
            try {
                for (int i = 0; i < ringSize; i++) {
                    ring[i] = ArrayPool<float>.Shared.Rent(width);
                }

                int interiorEndX = width - step;
                Vector256<float> inv8Vec = Vector256.Create(0.125f);
                Vector256<float> zeroVec = Vector256<float>.Zero;
                Vector256<float> factorSqVec = Vector256.Create(factorSquared);

                for (int y = 0; y < height; y++) {
                    int rowOffset = y * width;
                    float[] currRow = ring[y % ringSize];
                    Array.Copy(imageData, rowOffset, currRow, 0, width);

                    bool hasPrev = y >= step;
                    bool hasNext = y + step < height;
                    float[] prevRow = hasPrev ? ring[(y - step) % ringSize] : null;
                    int nextRowOffset = hasNext ? (y + step) * width : -1;

                    if (!hasPrev || !hasNext) {
                        for (int x = 0; x < width; x++) {
                            imageData[rowOffset + x] = EvaluateRadius1Border(prevRow, currRow, imageData, nextRowOffset, x, width, step, factorSquared);
                        }
                        continue;
                    }

                    for (int x = 0; x < step; x++) {
                        imageData[rowOffset + x] = EvaluateRadius1Border(prevRow, currRow, imageData, nextRowOffset, x, width, step, factorSquared);
                    }

                    int col = step;
                    if (Avx2.IsSupported && interiorEndX - col >= 8) {
                        int vectorEnd = interiorEndX - 7;
                        fixed (float* prevPtr = prevRow)
                        fixed (float* currPtr = currRow)
                        fixed (float* imgBase = imageData) {
                            float* nextPtr = imgBase + nextRowOffset;
                            float* dstRow = imgBase + rowOffset;

                            for (; col < vectorEnd; col += 8) {
                                Vector256<float> n0 = Vector256.Load(prevPtr + col - step);
                                Vector256<float> n1 = Vector256.Load(prevPtr + col);
                                Vector256<float> n2 = Vector256.Load(prevPtr + col + step);
                                Vector256<float> n3 = Vector256.Load(currPtr + col - step);
                                Vector256<float> n4 = Vector256.Load(currPtr + col + step);
                                Vector256<float> n5 = Vector256.Load(nextPtr + col - step);
                                Vector256<float> n6 = Vector256.Load(nextPtr + col);
                                Vector256<float> n7 = Vector256.Load(nextPtr + col + step);

                                Vector256<float> sum = ((n0 + n1) + (n2 + n3)) + ((n4 + n5) + (n6 + n7));
                                Vector256<float> sumSq;
                                if (Fma.IsSupported) {
                                    Vector256<float> s0 = Fma.MultiplyAdd(n1, n1, n0 * n0);
                                    Vector256<float> s1 = Fma.MultiplyAdd(n3, n3, n2 * n2);
                                    Vector256<float> s2 = Fma.MultiplyAdd(n5, n5, n4 * n4);
                                    Vector256<float> s3 = Fma.MultiplyAdd(n7, n7, n6 * n6);
                                    sumSq = (s0 + s1) + (s2 + s3);
                                } else {
                                    sumSq = (((n0 * n0) + (n1 * n1)) + ((n2 * n2) + (n3 * n3)))
                                        + (((n4 * n4) + (n5 * n5)) + ((n6 * n6) + (n7 * n7)));
                                }

                                Vector256<float> mean = sum * inv8Vec;
                                Vector256<float> variance = Vector256.Max((sumSq * inv8Vec) - (mean * mean), zeroVec);
                                Vector256<float> center = Vector256.Load(currPtr + col);
                                Vector256<float> diff = center - mean;
                                Vector256<float> isOutlier = Vector256.GreaterThan(diff * diff, factorSqVec * variance);
                                Vector256.Store(Vector256.ConditionalSelect(isOutlier, mean, center), dstRow + col);
                            }
                        }
                    }

                    for (; col < interiorEndX; col++) {
                        float n0 = prevRow[col - step];
                        float n1 = prevRow[col];
                        float n2 = prevRow[col + step];
                        float n3 = currRow[col - step];
                        float n4 = currRow[col + step];
                        float n5 = imageData[nextRowOffset + col - step];
                        float n6 = imageData[nextRowOffset + col];
                        float n7 = imageData[nextRowOffset + col + step];

                        float sum = ((n0 + n1) + (n2 + n3)) + ((n4 + n5) + (n6 + n7));
                        float sumSq = (((n0 * n0) + (n1 * n1)) + ((n2 * n2) + (n3 * n3)))
                            + (((n4 * n4) + (n5 * n5)) + ((n6 * n6) + (n7 * n7)));
                        float mean = sum * 0.125f;
                        float variance = Math.Max((sumSq * 0.125f) - (mean * mean), 0f);
                        float center = currRow[col];
                        float diff = center - mean;
                        imageData[rowOffset + col] = (diff * diff) > (factorSquared * variance) ? mean : center;
                    }

                    for (int x = interiorEndX; x < width; x++) {
                        imageData[rowOffset + x] = EvaluateRadius1Border(prevRow, currRow, imageData, nextRowOffset, x, width, step, factorSquared);
                    }
                }
            } finally {
                for (int i = 0; i < ringSize; i++) {
                    if (ring[i] != null) {
                        ArrayPool<float>.Shared.Return(ring[i]);
                    }
                }
            }
        }

        private static float EvaluateRadius1Border(float[] prevRow, float[] currRow, float[] imageData, int nextRowOffset, int x, int width, int step, float factorSquared) {
            float sum = 0f;
            float sumSq = 0f;
            int count = 0;
            bool hasLeft = x >= step;
            bool hasRight = x + step < width;

            if (prevRow != null) {
                if (hasLeft) { float v = prevRow[x - step]; sum += v; sumSq += v * v; count++; }
                { float v = prevRow[x]; sum += v; sumSq += v * v; count++; }
                if (hasRight) { float v = prevRow[x + step]; sum += v; sumSq += v * v; count++; }
            }
            if (hasLeft) { float v = currRow[x - step]; sum += v; sumSq += v * v; count++; }
            if (hasRight) { float v = currRow[x + step]; sum += v; sumSq += v * v; count++; }
            if (nextRowOffset >= 0) {
                if (hasLeft) { float v = imageData[nextRowOffset + x - step]; sum += v; sumSq += v * v; count++; }
                { float v = imageData[nextRowOffset + x]; sum += v; sumSq += v * v; count++; }
                if (hasRight) { float v = imageData[nextRowOffset + x + step]; sum += v; sumSq += v * v; count++; }
            }

            float center = currRow[x];
            if (count == 0) {
                return center;
            }

            float mean = sum / count;
            float variance = Math.Max((sumSq / count) - (mean * mean), 0f);
            float diff = center - mean;
            return (diff * diff) > (factorSquared * variance) ? mean : center;
        }

        public Bitmap MergeGray16ToRGB48(Bitmap red, Bitmap green, Bitmap blue) {
            // Ensure all input bitmaps are of the same size
            int width = red.Width;
            int height = red.Height;

            // Create a new Bitmap for RGB48 (Format48bppRgb)
            Bitmap rgb48Bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format48bppRgb);

            // Lock the bits for direct access to pixel data
            BitmapData redData = red.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format16bppGrayScale);
            BitmapData greenData = green.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format16bppGrayScale);
            BitmapData blueData = blue.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format16bppGrayScale);
            BitmapData rgb48Data = rgb48Bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format48bppRgb);

            unsafe {
                // Pointers to the image data as ushort*
                ushort* ptrGray1 = (ushort*)redData.Scan0;
                ushort* ptrGray2 = (ushort*)greenData.Scan0;
                ushort* ptrGray3 = (ushort*)blueData.Scan0;
                ushort* ptrRGB = (ushort*)rgb48Data.Scan0;

                // Strides in terms of ushort (divide by 2 since each ushort is 2 bytes)
                int strideGray = redData.Stride / 2;
                int strideRGB = rgb48Data.Stride / 2;

                // Process each pixel row by row
                for (int y = 0; y < height; y++) {
                    ushort* rowGray1 = ptrGray1 + y * strideGray;
                    ushort* rowGray2 = ptrGray2 + y * strideGray;
                    ushort* rowGray3 = ptrGray3 + y * strideGray;
                    ushort* rowRGB = ptrRGB + y * strideRGB;

                    for (int x = 0; x < width; x++) {
                        // Assign grayscale values to the RGB channels
                        rowRGB[x * 3] = rowGray1[x];     // Red channel
                        rowRGB[x * 3 + 1] = rowGray2[x]; // Green channel
                        rowRGB[x * 3 + 2] = rowGray3[x]; // Blue channel
                    }
                }
            }

            // Unlock the bits after manipulation
            red.UnlockBits(redData);
            green.UnlockBits(greenData);
            blue.UnlockBits(blueData);
            rgb48Bitmap.UnlockBits(rgb48Data);

            return rgb48Bitmap;
        }

        public BitmapWithMedian CreateGrayBitmap(float[] data, int width, int height) {
            if (data.Length != width * height)
                throw new ArgumentException("Data length does not match width and height dimensions.");

            // Create a Bitmap with Format16bppGrayScale (assuming the platform supports it)
            Bitmap grayBitmap = new Bitmap(width, height, PixelFormat.Format16bppGrayScale);

            // Lock the bits for direct pixel manipulation
            var rect = new Rectangle(0, 0, width, height);
            BitmapData bitmapData = grayBitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format16bppGrayScale);

            int bytesPerPixel = 2; // 16 bits per pixel (2 bytes per pixel)
            int stride = bitmapData.Stride / bytesPerPixel; // Adjust for row alignment

            int[] pixelValueCounts = new int[ushort.MaxValue + 1];
            // Copy the data row by row to handle potential stride padding
            unsafe {
                ushort* ptr = (ushort*)bitmapData.Scan0;
                for (int y = 0; y < height; y++) {
                    for (int x = 0; x < width; x++) {
                        ushort pixel = Extensions.ToUShort(data[y * width + x]);
                        pixelValueCounts[pixel]++;
                        ptr[y * stride + x] = pixel;
                    }
                }
            }

            // Unlock the bitmap
            grayBitmap.UnlockBits(bitmapData);

            var (median, mad) = CalculateMedianAndMAD(pixelValueCounts, width * height);

            return new(grayBitmap, median, mad);
        }

        public class BitmapWithMedian : IDisposable {

            public BitmapWithMedian(Bitmap bitmap, double median, double medianAbsoluteDeviation) {
                Bitmap = bitmap;
                Median = median;
                MedianAbsoluteDeviation = medianAbsoluteDeviation;
            }

            public Bitmap Bitmap { get; }
            public double Median { get; }
            public double MedianAbsoluteDeviation { get; }

            public void Dispose() {
                Bitmap.Dispose();
            }
        }

        public (double Median, double MAD) CalculateMedianAndMAD(int[] pixelValueCounts, int originalDataLength) {
            int median1 = 0, median2 = 0;
            var occurrences = 0;
            var medianlength = originalDataLength / 2.0;
            for (ushort i = 0; i < ushort.MaxValue; i++) {
                occurrences += pixelValueCounts[i];
                if (occurrences > medianlength) {
                    median1 = i;
                    median2 = i;
                    break;
                } else if (occurrences == medianlength) {
                    median1 = i;
                    for (int j = i + 1; j <= ushort.MaxValue; j++) {
                        if (pixelValueCounts[j] > 0) {
                            median2 = j;
                            break;
                        }
                    }
                    break;
                }
            }
            var median = (median1 + median2) / 2.0;

            var medianAbsoluteDeviation = 0.0d;
            occurrences = 0;
            var idxDown = median1;
            var idxUp = median2;
            while (true) {
                if (idxDown >= 0 && idxDown != idxUp) {
                    occurrences += pixelValueCounts[idxDown] + pixelValueCounts[idxUp];
                } else {
                    occurrences += pixelValueCounts[idxUp];
                }

                if (occurrences > medianlength) {
                    medianAbsoluteDeviation = Math.Abs(idxUp - median);
                    break;
                }

                idxUp++;
                idxDown--;
                if (idxUp > ushort.MaxValue) {
                    break;
                }
            }

            return (median, medianAbsoluteDeviation);
        }

        public float[] CreateBackgroundExtractedPreview(float[] data, int width, int height, double amount) {
            float[] output = GC.AllocateUninitializedArray<float>(AffineResampler.GetLength(width, height));
            CreateBackgroundExtractedPreviewInto(data, output, width, height, amount);
            return output;
        }

        public void CreateBackgroundExtractedPreviewInto(float[] data, float[] output, int width, int height, double amount) {
            if (width <= 0) {
                throw new ArgumentOutOfRangeException(nameof(width), "Width must be greater than zero.");
            }
            if (height <= 0) {
                throw new ArgumentOutOfRangeException(nameof(height), "Height must be greater than zero.");
            }
            if (data.Length != checked(width * height) || output.Length != data.Length) {
                throw new ArgumentException("Data length does not match width and height dimensions.", nameof(data));
            }

            float strength = (float)Math.Clamp(amount, 0d, 1d);
            if (strength <= 0f) {
                Array.Copy(data, output, data.Length);
                return;
            }

            List<BackgroundSample> samples = GenerateAutomaticBackgroundSamples(data, width, height);
            int degree = GetBestPolynomialDegree(samples.Count);
            if (degree == 0 || !TryFitAbePolynomial(samples, degree, out double[] coefficients, out float globalBackground)) {
                Array.Copy(data, output, data.Length);
                return;
            }

            ApplyPolynomialBackgroundCorrection(data, output, width, height, coefficients, degree, globalBackground, strength);

        }

        private readonly struct BackgroundSample {

            public BackgroundSample(double x, double y, double value) {
                X = x;
                Y = y;
                Value = value;
            }

            public double X { get; }
            public double Y { get; }
            public double Value { get; }
        }

        private static List<BackgroundSample> GenerateAutomaticBackgroundSamples(float[] data, int width, int height) {
            int defaultPitch = Math.Max(1, AbeDefaultBoxSize + AbeDefaultBoxSeparation);
            int maxDim = Math.Max(width, height);
            int samplePitch = Math.Max(defaultPitch, (maxDim + AbeMaxGridAxisSamples - 1) / AbeMaxGridAxisSamples);
            int desiredBoxSize = samplePitch > defaultPitch
                ? Math.Clamp(samplePitch / 12, AbeDefaultBoxSize, AbeMaxAdaptiveBoxSize)
                : AbeDefaultBoxSize;
            int boxSize = Math.Min(desiredBoxSize, Math.Min(width, height));
            int columns = Math.Max(1, 1 + Math.Max(0, width - boxSize) / samplePitch);
            int rows = Math.Max(1, 1 + Math.Max(0, height - boxSize) / samplePitch);
            List<BackgroundSample> samples = new List<BackgroundSample>(columns * rows);
            double invWidthSpan = width <= 1 ? 0d : 1d / (width - 1d);
            double invHeightSpan = height <= 1 ? 0d : 1d / (height - 1d);

            for (int row = 0; row < rows; row++) {
                int startY = Math.Min(row * samplePitch, Math.Max(0, height - boxSize));
                int endY = Math.Min(height, startY + boxSize);
                double y = height <= 1 ? 0d : ((startY + endY - 1d) * invHeightSpan) - 1d;

                for (int column = 0; column < columns; column++) {
                    int startX = Math.Min(column * samplePitch, Math.Max(0, width - boxSize));
                    int endX = Math.Min(width, startX + boxSize);

                    if (TryEstimateCellBackground(data, width, startX, endX, startY, endY, out float background)) {
                        double x = width <= 1 ? 0d : ((startX + endX - 1d) * invWidthSpan) - 1d;
                        samples.Add(new BackgroundSample(x, y, background));
                    }
                }
            }

            return samples;
        }

        private static int GetBestPolynomialDegree(int sampleCount) {
            for (int degree = AbeDefaultFunctionDegree; degree >= 1; degree--) {
                if (sampleCount >= GetPolynomialTermCount(degree)) {
                    return degree;
                }
            }

            return 0;
        }

        private static int GetPolynomialTermCount(int degree) {
            return ((degree + 1) * (degree + 2)) / 2;
        }

        private static bool TryFitAbePolynomial(List<BackgroundSample> samples, int degree, out double[] coefficients, out float globalBackground) {
            coefficients = [];
            globalBackground = 0f;

            if (samples.Count == 0) {
                return false;
            }

            double[] values = ArrayPool<double>.Shared.Rent(samples.Count);
            try {
                for (int i = 0; i < samples.Count; i++) {
                    values[i] = samples[i].Value;
                }

                double median = GetMedian(values, samples.Count);
                double mad = GetMedianAbsoluteDeviation(values, samples.Count, median);
                double sigma = mad * 1.4826d;
                globalBackground = (float)Math.Clamp(median, 0d, 1d);

                bool[] included = new bool[samples.Count];
                int includedCount = 0;
                double lowerLimit = sigma > 0.0000001d ? median - (AbeDefaultGlobalDeviation * AbeDefaultGlobalUnbalance * sigma) : double.NegativeInfinity;
                double upperLimit = sigma > 0.0000001d ? median + (AbeDefaultGlobalDeviation * sigma) : double.PositiveInfinity;
                for (int i = 0; i < samples.Count; i++) {
                    bool keep = samples[i].Value >= lowerLimit && samples[i].Value <= upperLimit;
                    included[i] = keep;
                    if (keep) {
                        includedCount++;
                    }
                }

                int termCount = GetPolynomialTermCount(degree);
                if (includedCount < termCount) {
                    Array.Fill(included, true);
                }

                return TryFitPolynomial(samples, included, degree, out coefficients);
            } finally {
                ArrayPool<double>.Shared.Return(values);
            }
        }

        private static bool TryFitPolynomial(List<BackgroundSample> samples, bool[] included, int degree, out double[] coefficients) {
            int termCount = GetPolynomialTermCount(degree);
            double[,] matrix = new double[termCount, termCount];
            double[] rhs = new double[termCount];
            double[] terms = new double[termCount];
            int includedCount = 0;

            for (int i = 0; i < samples.Count; i++) {
                if (!included[i]) {
                    continue;
                }

                includedCount++;
                FillPolynomialTerms(samples[i].X, samples[i].Y, degree, terms);
                for (int row = 0; row < termCount; row++) {
                    rhs[row] += terms[row] * samples[i].Value;
                    for (int column = 0; column < termCount; column++) {
                        matrix[row, column] += terms[row] * terms[column];
                    }
                }
            }

            if (includedCount < termCount) {
                coefficients = [];
                return false;
            }

            for (int i = 0; i < termCount; i++) {
                matrix[i, i] += 0.0000000001d;
            }

            return TrySolveLinearSystem(matrix, rhs, out coefficients);
        }

        private static bool TrySolveLinearSystem(double[,] matrix, double[] rhs, out double[] solution) {
            int size = rhs.Length;
            double[,] a = (double[,])matrix.Clone();
            double[] b = (double[])rhs.Clone();

            for (int pivot = 0; pivot < size; pivot++) {
                int bestRow = pivot;
                double bestValue = Math.Abs(a[pivot, pivot]);
                for (int row = pivot + 1; row < size; row++) {
                    double value = Math.Abs(a[row, pivot]);
                    if (value > bestValue) {
                        bestRow = row;
                        bestValue = value;
                    }
                }

                if (bestValue < 0.000000000001d) {
                    solution = [];
                    return false;
                }

                if (bestRow != pivot) {
                    for (int column = pivot; column < size; column++) {
                        (a[pivot, column], a[bestRow, column]) = (a[bestRow, column], a[pivot, column]);
                    }

                    (b[pivot], b[bestRow]) = (b[bestRow], b[pivot]);
                }

                double pivotValue = a[pivot, pivot];
                for (int column = pivot; column < size; column++) {
                    a[pivot, column] /= pivotValue;
                }
                b[pivot] /= pivotValue;

                for (int row = 0; row < size; row++) {
                    if (row == pivot) {
                        continue;
                    }

                    double factor = a[row, pivot];
                    if (factor == 0d) {
                        continue;
                    }

                    for (int column = pivot; column < size; column++) {
                        a[row, column] -= factor * a[pivot, column];
                    }
                    b[row] -= factor * b[pivot];
                }
            }

            solution = b;
            return true;
        }

        private static void FillPolynomialTerms(double x, double y, int degree, double[] terms) {
            int index = 0;
            terms[index++] = 1d;

            if (degree < 1) {
                return;
            }

            terms[index++] = x;
            terms[index++] = y;

            if (degree < 2) {
                return;
            }

            double x2 = x * x;
            double y2 = y * y;
            terms[index++] = x2;
            terms[index++] = x * y;
            terms[index++] = y2;

            if (degree < 3) {
                return;
            }

            double x3 = x2 * x;
            double y3 = y2 * y;
            terms[index++] = x3;
            terms[index++] = x2 * y;
            terms[index++] = x * y2;
            terms[index++] = y3;

            if (degree < 4) {
                return;
            }

            terms[index++] = x3 * x;
            terms[index++] = x3 * y;
            terms[index++] = x2 * y2;
            terms[index++] = x * y3;
            terms[index] = y3 * y;
        }

        private static double EvaluatePolynomial(double[] coefficients, int degree, double x, double y) {
            int index = 0;
            double model = coefficients[index++];

            if (degree >= 1) {
                model += (coefficients[index++] * x) + (coefficients[index++] * y);
            }

            if (degree >= 2) {
                double x2 = x * x;
                double y2 = y * y;
                model += (coefficients[index++] * x2) + (coefficients[index++] * x * y) + (coefficients[index++] * y2);

                if (degree >= 3) {
                    double x3 = x2 * x;
                    double y3 = y2 * y;
                    model += (coefficients[index++] * x3) + (coefficients[index++] * x2 * y) + (coefficients[index++] * x * y2) + (coefficients[index++] * y3);

                    if (degree >= 4) {
                        model += (coefficients[index++] * x3 * x) + (coefficients[index++] * x3 * y) + (coefficients[index++] * x2 * y2) + (coefficients[index++] * x * y3) + (coefficients[index] * y3 * y);
                    }
                }
            }

            return model;
        }

        private static unsafe void ApplyPolynomialBackgroundCorrection(float[] data, float[] output, int width, int height, double[] coefficients, int degree, float globalBackground, float strength) {
            float xStep = width > 1 ? 2f / (width - 1) : 0f;
            float yStep = height > 1 ? 2f / (height - 1) : 0f;
            Vector256<float> offsets8 = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);
            Vector256<float> xStepVec = Vector256.Create(xStep);
            Vector256<float> xStepOffsets = offsets8 * xStepVec;
            Vector256<float> xStep8 = Vector256.Create(8f * xStep);
            Vector256<float> xStep16 = Vector256.Create(16f * xStep);
            Vector256<float> xStep24 = Vector256.Create(24f * xStep);
            Vector256<float> xStep32 = Vector256.Create(32f * xStep);
            Vector256<float> zero = Vector256<float>.Zero;
            Vector256<float> one = Vector256.Create(1f);
            Vector256<float> xBase = Vector256.Create(width > 1 ? -1f : 0f) + xStepOffsets;

            fixed (float* srcBase = data)
            fixed (float* dstBase = output) {
                for (int y = 0; y < height; y++) {
                    double yNormalized = height > 1 ? -1d + (y * (double)yStep) : 0d;
                    ComputeRowPolynomialCoefficients(coefficients, degree, yNormalized, globalBackground, strength, out float q0, out float q1, out float q2, out float q3, out float q4);

                    int rowOffset = y * width;
                    float* srcRow = srcBase + rowOffset;
                    float* dstRow = dstBase + rowOffset;
                    int x = 0;

                    if (Avx2.IsSupported && width >= 8) {
                        Vector256<float> q0Vec = Vector256.Create(q0);
                        Vector256<float> q1Vec = Vector256.Create(q1);
                        Vector256<float> q2Vec = Vector256.Create(q2);
                        Vector256<float> q3Vec = Vector256.Create(q3);
                        Vector256<float> q4Vec = Vector256.Create(q4);
                        Vector256<float> xVec0 = xBase;

                        if (Fma.IsSupported && width >= 32) {
                            Vector256<float> xVec1 = xVec0 + xStep8;
                            Vector256<float> xVec2 = xVec0 + xStep16;
                            Vector256<float> xVec3 = xVec0 + xStep24;
                            int unrollEnd = width - 31;

                            for (; x < unrollEnd; x += 32) {
                                Vector256<float> c0 = Fma.MultiplyAdd(q4Vec, xVec0, q3Vec);
                                Vector256<float> c1 = Fma.MultiplyAdd(q4Vec, xVec1, q3Vec);
                                Vector256<float> c2 = Fma.MultiplyAdd(q4Vec, xVec2, q3Vec);
                                Vector256<float> c3 = Fma.MultiplyAdd(q4Vec, xVec3, q3Vec);

                                c0 = Fma.MultiplyAdd(c0, xVec0, q2Vec);
                                c1 = Fma.MultiplyAdd(c1, xVec1, q2Vec);
                                c2 = Fma.MultiplyAdd(c2, xVec2, q2Vec);
                                c3 = Fma.MultiplyAdd(c3, xVec3, q2Vec);

                                c0 = Fma.MultiplyAdd(c0, xVec0, q1Vec);
                                c1 = Fma.MultiplyAdd(c1, xVec1, q1Vec);
                                c2 = Fma.MultiplyAdd(c2, xVec2, q1Vec);
                                c3 = Fma.MultiplyAdd(c3, xVec3, q1Vec);

                                c0 = Fma.MultiplyAdd(c0, xVec0, q0Vec);
                                c1 = Fma.MultiplyAdd(c1, xVec1, q0Vec);
                                c2 = Fma.MultiplyAdd(c2, xVec2, q0Vec);
                                c3 = Fma.MultiplyAdd(c3, xVec3, q0Vec);

                                Vector256<float> v0 = Vector256.Load(srcRow + x) + c0;
                                Vector256<float> v1 = Vector256.Load(srcRow + x + 8) + c1;
                                Vector256<float> v2 = Vector256.Load(srcRow + x + 16) + c2;
                                Vector256<float> v3 = Vector256.Load(srcRow + x + 24) + c3;

                                v0 = Vector256.Min(Vector256.ConditionalSelect(Vector256.GreaterThan(v0, zero), v0, zero), one);
                                v1 = Vector256.Min(Vector256.ConditionalSelect(Vector256.GreaterThan(v1, zero), v1, zero), one);
                                v2 = Vector256.Min(Vector256.ConditionalSelect(Vector256.GreaterThan(v2, zero), v2, zero), one);
                                v3 = Vector256.Min(Vector256.ConditionalSelect(Vector256.GreaterThan(v3, zero), v3, zero), one);

                                Vector256.Store(v0, dstRow + x);
                                Vector256.Store(v1, dstRow + x + 8);
                                Vector256.Store(v2, dstRow + x + 16);
                                Vector256.Store(v3, dstRow + x + 24);

                                xVec0 += xStep32;
                                xVec1 += xStep32;
                                xVec2 += xStep32;
                                xVec3 += xStep32;
                            }
                        }

                        int vectorEnd = width - 7;
                        for (; x < vectorEnd; x += 8) {
                            Vector256<float> corr;
                            if (Fma.IsSupported) {
                                corr = Fma.MultiplyAdd(q4Vec, xVec0, q3Vec);
                                corr = Fma.MultiplyAdd(corr, xVec0, q2Vec);
                                corr = Fma.MultiplyAdd(corr, xVec0, q1Vec);
                                corr = Fma.MultiplyAdd(corr, xVec0, q0Vec);
                            } else {
                                corr = (((((q4Vec * xVec0) + q3Vec) * xVec0) + q2Vec) * xVec0 + q1Vec) * xVec0 + q0Vec;
                            }

                            Vector256<float> value = Vector256.Load(srcRow + x) + corr;
                            value = Vector256.Min(Vector256.ConditionalSelect(Vector256.GreaterThan(value, zero), value, zero), one);
                            Vector256.Store(value, dstRow + x);
                            xVec0 += xStep8;
                        }
                    }

                    for (; x < width; x++) {
                        float xNormalized = width > 1 ? -1f + (x * xStep) : 0f;
                        float corr = (((((q4 * xNormalized) + q3) * xNormalized + q2) * xNormalized) + q1) * xNormalized + q0;
                        float value = srcRow[x] + corr;
                        if (float.IsNaN(value) || float.IsInfinity(value)) {
                            value = 0f;
                        }
                        dstRow[x] = Math.Clamp(value, 0f, 1f);
                    }
                }
            }
        }

        private static void ComputeRowPolynomialCoefficients(double[] c, int degree, double y, double globalBackground, double strength,
                out float q0, out float q1, out float q2, out float q3, out float q4) {
            double p0 = c[0];
            double p1 = 0d;
            double p2 = 0d;
            double p3 = 0d;
            double p4 = 0d;

            if (degree >= 1) {
                p1 = c[1];
                p0 += c[2] * y;
            }
            if (degree >= 2) {
                double y2 = y * y;
                p2 = c[3];
                p1 += c[4] * y;
                p0 += c[5] * y2;
                if (degree >= 3) {
                    double y3 = y2 * y;
                    p3 = c[6];
                    p2 += c[7] * y;
                    p1 += c[8] * y2;
                    p0 += c[9] * y3;
                    if (degree >= 4) {
                        p4 = c[10];
                        p3 += c[11] * y;
                        p2 += c[12] * y2;
                        p1 += c[13] * y3;
                        p0 += c[14] * (y3 * y);
                    }
                }
            }

            q0 = (float)((globalBackground - p0) * strength);
            q1 = (float)(-p1 * strength);
            q2 = (float)(-p2 * strength);
            q3 = (float)(-p3 * strength);
            q4 = (float)(-p4 * strength);
        }

        private static double GetMedian(double[] values, int count) {
            Array.Sort(values, 0, count);
            int middle = count / 2;
            if ((count & 1) == 1) {
                return values[middle];
            }

            return (values[middle - 1] + values[middle]) * 0.5d;
        }

        private static double GetMedianAbsoluteDeviation(double[] values, int count, double median) {
            for (int i = 0; i < count; i++) {
                values[i] = Math.Abs(values[i] - median);
            }

            return GetMedian(values, count);
        }

        private static bool TryEstimateCellBackground(float[] data, int width, int startX, int endX, int startY, int endY, out float background) {
            int cellWidth = endX - startX;
            int cellHeight = endY - startY;
            int cellPixels = cellWidth * cellHeight;
            if (cellPixels <= 0) {
                background = 0f;
                return false;
            }

            const int maxSamples = 256;
            int step = cellPixels <= maxSamples ? 1 : Math.Max(1, (int)Math.Ceiling(Math.Sqrt(cellPixels / (double)maxSamples)));
            Span<float> samples = stackalloc float[maxSamples];
            int count = 0;
            int minimumSampleCount = Math.Min(8, cellPixels);

            for (int y = startY; y < endY; y += step) {
                int rowOffset = y * width;
                for (int x = startX; x < endX; x += step) {
                    float value = data[rowOffset + x];
                    if (float.IsFinite(value)) {
                        samples[count++] = value;
                    }
                }
            }

            if (count < minimumSampleCount) {
                background = 0f;
                return false;
            }

            Span<float> filled = samples.Slice(0, count);
            if (count <= 32) {
                InsertionSort(filled);
            } else {
                filled.Sort();
            }

            int lower = 0;
            int upper = count;
            double clippedMean = 0d;
            double clippedMedian = 0d;
            double clippedSigma = 0d;
            for (int iteration = 0; iteration < 5; iteration++) {
                CalculateSortedRangeStatistics(filled, lower, upper, out clippedMean, out clippedMedian, out clippedSigma);
                if (clippedSigma <= 0d) {
                    break;
                }

                int nextLower = LowerBound(filled, lower, upper, clippedMedian - (3d * clippedSigma));
                int nextUpper = UpperBound(filled, lower, upper, clippedMedian + (3d * clippedSigma));
                if (nextUpper - nextLower < minimumSampleCount || (nextLower == lower && nextUpper == upper)) {
                    break;
                }

                lower = nextLower;
                upper = nextUpper;
                if (iteration == 4) {
                    CalculateSortedRangeStatistics(filled, lower, upper, out clippedMean, out clippedMedian, out clippedSigma);
                }
            }

            double mode = (2.5d * clippedMedian) - (1.5d * clippedMean);
            if (clippedSigma > 0d && ((clippedMean - clippedMedian) / clippedSigma) > 0.3d) {
                mode = clippedMedian;
            }

            background = Math.Clamp((float)mode, 0f, 1f);
            return true;
        }

        private static void InsertionSort(Span<float> values) {
            for (int i = 1; i < values.Length; i++) {
                float key = values[i];
                int j = i - 1;
                while (j >= 0 && values[j] > key) {
                    values[j + 1] = values[j];
                    j--;
                }
                values[j + 1] = key;
            }
        }

        private static void CalculateSortedRangeStatistics(ReadOnlySpan<float> sortedValues, int lower, int upper, out double mean, out double median, out double sigma) {
            int count = upper - lower;
            if (count <= 0) {
                mean = 0d;
                median = 0d;
                sigma = 0d;
                return;
            }

            double sum = 0d;
            double sumSquares = 0d;
            for (int i = lower; i < upper; i++) {
                double value = sortedValues[i];
                sum += value;
                sumSquares += value * value;
            }

            mean = sum / count;
            int middle = lower + (count / 2);
            median = (count & 1) == 1 ? sortedValues[middle] : (sortedValues[middle - 1] + sortedValues[middle]) * 0.5d;
            double variance = (sumSquares / count) - (mean * mean);
            sigma = Math.Sqrt(Math.Max(variance, 0d));
        }

        private static int LowerBound(ReadOnlySpan<float> sortedValues, int lower, int upper, double value) {
            int left = lower;
            int right = upper;
            while (left < right) {
                int middle = left + ((right - left) / 2);
                if (sortedValues[middle] < value) {
                    left = middle + 1;
                } else {
                    right = middle;
                }
            }

            return left;
        }

        private static int UpperBound(ReadOnlySpan<float> sortedValues, int lower, int upper, double value) {
            int left = lower;
            int right = upper;
            while (left < right) {
                int middle = left + ((right - left) / 2);
                if (sortedValues[middle] <= value) {
                    left = middle + 1;
                } else {
                    right = middle;
                }
            }

            return left;
        }

        public void ApplyGreenDeNoiseInPlace(Bitmap colorBitmap, double amount) {
            Rectangle rect = new Rectangle(0, 0, colorBitmap.Width, colorBitmap.Height);
            BitmapData bmpData = colorBitmap.LockBits(rect, ImageLockMode.ReadWrite, colorBitmap.PixelFormat);

            int stride = bmpData.Stride;
            unsafe {
                byte* ptr = (byte*)bmpData.Scan0;

                for (int y = 0; y < colorBitmap.Height; y++) {
                    ushort* row = (ushort*)(ptr + y * stride);

                    for (int x = 0; x < colorBitmap.Width; x++) {
                        ushort* pixel = row + x * 3; // 3 channels (ushort each)

                        // Access RGB channels
                        ushort blue = pixel[0];  // Blue channel
                        ushort green = pixel[1]; // Green channel
                        ushort red = pixel[2];   // Red channel

                        // Compute average using bit-shifting
                        ushort m = (ushort)((red + blue) >> 1);

                        // Write back the value
                        pixel[1] = (ushort)(green * (1 - amount) + Math.Min(green, m) * amount);
                    }
                }
            }

            // Unlock the bits.
            colorBitmap.UnlockBits(bmpData);
        }
    }
}
