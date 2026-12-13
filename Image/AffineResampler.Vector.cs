using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace NINA.Plugin.Livestack.Image {
    internal static partial class AffineResampler {
        // Keep double intermediates and round sampled pixels to float before averaging
        // so every lane matches the scalar IEEE-754 bits.
        private static unsafe void TransformToFloatFast<TSource>(TSource[] source, float[] destination, int width, int height, double[,] matrix, bool flipped)
                where TSource : unmanaged, INumberBase<TSource> {
            double a = matrix[0, 0], b = matrix[0, 1], tx = matrix[0, 2];
            double c = matrix[1, 0], d = matrix[1, 1], ty = matrix[1, 2];
            Vector256<double> aVec = Vector256.Create(a);
            Vector256<double> cVec = Vector256.Create(c);
            Vector256<double> txVec = Vector256.Create(tx);
            Vector256<double> tyVec = Vector256.Create(ty);
            Vector256<double> colOffsets = Vector256.Create(0d, 1d, 2d, 3d);
            Vector256<double> four = Vector256.Create(4d);
            Vector256<double> maxUshortVec = Vector256.Create((double)ushort.MaxValue);
            Vector128<float> floatMaxVec = Vector128.Create(float.MaxValue);
            bool useAvx = Avx.IsSupported && Sse41.IsSupported;
            bool allowFastRuns = useAvx && !flipped && a > 0d;

            float[] srcFloatArr = typeof(TSource) == typeof(float) ? (float[])(object)source : null;
            ushort[] srcUshortArr = typeof(TSource) == typeof(ushort) ? (ushort[])(object)source : null;

            fixed (float* srcFloat = srcFloatArr)
            fixed (ushort* srcUshort = srcUshortArr)
            fixed (float* dstBase = destination) {
                for (int y = 0; y < height; y++) {
                    double by = b * y;
                    double dy = d * y;
                    Vector256<double> byVec = Vector256.Create(by);
                    Vector256<double> dyVec = Vector256.Create(dy);
                    float* dstRow = dstBase + (y * width);

                    ComputeInteriorSpan(width, height, a, by, tx, c, dy, ty, flipped, out int vecStart, out int vecEnd);

                    for (int x = 0; x < vecStart; x++) {
                        bool valid = TrySample(source, width, height, (a * x) + by + tx, (c * x) + dy + ty, flipped, out float value);
                        dstRow[x] = valid ? value : 0f;
                    }

                    int col = vecStart;
                    if (useAvx) {
                        int limit4 = vecEnd - 3;
                        while (col < limit4) {
                            if (allowFastRuns && TryComputeContiguousRun(col, vecEnd, a, by, tx, c, dy, ty, out int left0, out int top0, out int runEnd)) {
                                Vector256<double> cols = Vector256.Create((double)col) + colOffsets;
                                Vector256<double> lefts = Vector256.Create((double)left0) + colOffsets;
                                Vector256<double> topVec = Vector256.Create((double)top0);
                                int runLimit = runEnd - 3;

                                if (typeof(TSource) == typeof(float)) {
                                    float* row0 = srcFloat + (top0 * width) + left0;
                                    float* row1 = row0 + width;
                                    for (; col < runLimit; col += 4) {
                                        Vector256<double> fx = ((aVec * cols) + byVec + txVec) - lefts;
                                        Vector256<double> fy = ((cVec * cols) + dyVec + tyVec) - topVec;

                                        Vector256<double> p00 = Avx.ConvertToVector256Double(Vector128.Load(row0));
                                        Vector256<double> p01 = Avx.ConvertToVector256Double(Vector128.Load(row0 + 1));
                                        Vector256<double> upper = p00 + ((p01 - p00) * fx);

                                        Vector256<double> p10 = Avx.ConvertToVector256Double(Vector128.Load(row1));
                                        Vector256<double> p11 = Avx.ConvertToVector256Double(Vector128.Load(row1 + 1));
                                        Vector256<double> lower = p10 + ((p11 - p10) * fx);

                                        Vector128<float> values = Avx.ConvertToVector128Single(upper + ((lower - upper) * fy));
                                        if (Vector128.LessThanOrEqualAll(Vector128.Abs(values), floatMaxVec)) {
                                            Vector128.Store(values, dstRow + col);
                                        } else {
                                            for (int k = 0; k < 4; k++) {
                                                int x = col + k;
                                                bool valid = TrySample(source, width, height, (a * x) + by + tx, (c * x) + dy + ty, false, out float value);
                                                dstRow[x] = valid ? value : 0f;
                                            }
                                        }

                                        row0 += 4;
                                        row1 += 4;
                                        cols += four;
                                        lefts += four;
                                    }
                                } else {
                                    ushort* row0 = srcUshort + (top0 * width) + left0;
                                    ushort* row1 = row0 + width;
                                    for (; col < runLimit; col += 4) {
                                        Vector256<double> fx = ((aVec * cols) + byVec + txVec) - lefts;
                                        Vector256<double> fy = ((cVec * cols) + dyVec + tyVec) - topVec;

                                        Vector256<double> p00 = Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(*(ulong*)row0).AsUInt16()));
                                        Vector256<double> p01 = Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(*(ulong*)(row0 + 1)).AsUInt16()));
                                        Vector256<double> upper = p00 + ((p01 - p00) * fx);

                                        Vector256<double> p10 = Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(*(ulong*)row1).AsUInt16()));
                                        Vector256<double> p11 = Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(*(ulong*)(row1 + 1)).AsUInt16()));
                                        Vector256<double> lower = p10 + ((p11 - p10) * fx);

                                        Vector256<double> sample = (upper + ((lower - upper) * fy)) / maxUshortVec;
                                        Vector128.Store(Avx.ConvertToVector128Single(sample), dstRow + col);

                                        row0 += 4;
                                        row1 += 4;
                                        cols += four;
                                        lefts += four;
                                    }
                                }
                                continue;
                            }

                            TransformFourGeneral(source, srcFloat, srcUshort, dstRow, width, height, col, a, by, tx, c, dy, ty, flipped);
                            col += 4;
                        }
                    }

                    for (int x = col; x < width; x++) {
                        bool valid = TrySample(source, width, height, (a * x) + by + tx, (c * x) + dy + ty, flipped, out float value);
                        dstRow[x] = valid ? value : 0f;
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe void TransformFourGeneral<TSource>(TSource[] source, float* srcFloat, ushort* srcUshort, float* dstRow,
                int width, int height, int col, double a, double by, double tx, double c, double dy, double ty, bool flipped)
                where TSource : unmanaged, INumberBase<TSource> {
            Vector256<double> zero = Vector256<double>.Zero;
            Vector256<double> columns = Vector256.Create((double)col) + Vector256.Create(0d, 1d, 2d, 3d);
            Vector256<double> sx = (Vector256.Create(a) * columns) + Vector256.Create(by) + Vector256.Create(tx);
            Vector256<double> sy = (Vector256.Create(c) * columns) + Vector256.Create(dy) + Vector256.Create(ty);
            if (flipped) {
                sx = Vector256.Create(width - 1d) - sx;
                sy = Vector256.Create(height - 1d) - sy;
            }

            Vector256<double> left = Vector256.Floor(sx);
            Vector256<double> top = Vector256.Floor(sy);
            Vector256<double> fx = sx - left;
            Vector256<double> fy = sy - top;

            Vector128<int> leftInt = Avx.ConvertToVector128Int32WithTruncation(left);
            Vector128<int> topInt = Avx.ConvertToVector128Int32WithTruncation(top);
            int i0 = (topInt.GetElement(0) * width) + leftInt.GetElement(0);
            int i1 = (topInt.GetElement(1) * width) + leftInt.GetElement(1);
            int i2 = (topInt.GetElement(2) * width) + leftInt.GetElement(2);
            int i3 = (topInt.GetElement(3) * width) + leftInt.GetElement(3);

            Vector256<double> p00, p01, p10, p11;
            if (typeof(TSource) == typeof(float)) {
                p00 = Avx.ConvertToVector256Double(Vector128.Create(srcFloat[i0], srcFloat[i1], srcFloat[i2], srcFloat[i3]));
                p01 = Avx.ConvertToVector256Double(Vector128.Create(srcFloat[i0 + 1], srcFloat[i1 + 1], srcFloat[i2 + 1], srcFloat[i3 + 1]));
                p10 = Avx.ConvertToVector256Double(Vector128.Create(srcFloat[i0 + width], srcFloat[i1 + width], srcFloat[i2 + width], srcFloat[i3 + width]));
                p11 = Avx.ConvertToVector256Double(Vector128.Create(srcFloat[i0 + width + 1], srcFloat[i1 + width + 1], srcFloat[i2 + width + 1], srcFloat[i3 + width + 1]));
            } else {
                p00 = Vector256.Create((double)srcUshort[i0], srcUshort[i1], srcUshort[i2], srcUshort[i3]);
                p01 = Vector256.Create((double)srcUshort[i0 + 1], srcUshort[i1 + 1], srcUshort[i2 + 1], srcUshort[i3 + 1]);
                p10 = Vector256.Create((double)srcUshort[i0 + width], srcUshort[i1 + width], srcUshort[i2 + width], srcUshort[i3 + width]);
                p11 = Vector256.Create((double)srcUshort[i0 + width + 1], srcUshort[i1 + width + 1], srcUshort[i2 + width + 1], srcUshort[i3 + width + 1]);
            }

            Vector256<double> upper = Interpolate(p00, p01, fx, zero);
            Vector256<double> lower = Interpolate(p10, p11, fx, zero);
            Vector256<double> sample = Interpolate(upper, lower, fy, zero);
            if (typeof(TSource) == typeof(ushort)) {
                sample /= Vector256.Create((double)ushort.MaxValue);
            }
            Vector128<float> values = Avx.ConvertToVector128Single(sample);
            if (Vector128.LessThanOrEqualAll(Vector128.Abs(values), Vector128.Create(float.MaxValue))) {
                Vector128.Store(values, dstRow + col);
            } else {
                for (int k = 0; k < 4; k++) {
                    int x = col + k;
                    bool valid = TrySample(source, width, height, (a * x) + by + tx, (c * x) + dy + ty, flipped, out float value);
                    dstRow[x] = valid ? value : 0f;
                }
            }
        }

        private static unsafe void AccumulateFast<TSource, TCount>(TSource[] source, float[] stack, TCount[] counts, int uniformCount, int width, int height, double[,] matrix, bool flipped)
                where TSource : unmanaged, INumberBase<TSource>
                where TCount : unmanaged, INumberBase<TCount> {
            double a = matrix[0, 0], b = matrix[0, 1], tx = matrix[0, 2];
            double c = matrix[1, 0], d = matrix[1, 1], ty = matrix[1, 2];
            Vector256<double> aVec = Vector256.Create(a);
            Vector256<double> cVec = Vector256.Create(c);
            Vector256<double> txVec = Vector256.Create(tx);
            Vector256<double> tyVec = Vector256.Create(ty);
            Vector256<double> colOffsets = Vector256.Create(0d, 1d, 2d, 3d);
            Vector256<double> four = Vector256.Create(4d);
            Vector256<double> zero = Vector256<double>.Zero;
            Vector256<double> one = Vector256.Create(1d);
            Vector256<double> maxUshortVec = Vector256.Create((double)ushort.MaxValue);
            Vector256<double> uniformCountVec = Vector256.Create((double)uniformCount);
            Vector128<float> floatMaxVec = Vector128.Create(float.MaxValue);
            bool useAvx = Avx.IsSupported && Sse41.IsSupported;
            bool allowFastRuns = useAvx && !flipped && a > 0d;

            float[] srcFloatArr = typeof(TSource) == typeof(float) ? (float[])(object)source : null;
            ushort[] srcUshortArr = typeof(TSource) == typeof(ushort) ? (ushort[])(object)source : null;
            byte[] byteCountArr = counts != null && typeof(TCount) == typeof(byte) ? (byte[])(object)counts : null;
            ushort[] ushortCountArr = counts != null && typeof(TCount) == typeof(ushort) ? (ushort[])(object)counts : null;
            uint[] uintCountArr = counts != null && typeof(TCount) == typeof(uint) ? (uint[])(object)counts : null;

            fixed (float* srcFloat = srcFloatArr)
            fixed (ushort* srcUshort = srcUshortArr)
            fixed (float* stackBase = stack)
            fixed (byte* byteCounts = byteCountArr)
            fixed (ushort* ushortCounts = ushortCountArr)
            fixed (uint* uintCounts = uintCountArr) {
                for (int y = 0; y < height; y++) {
                    double by = b * y;
                    double dy = d * y;
                    Vector256<double> byVec = Vector256.Create(by);
                    Vector256<double> dyVec = Vector256.Create(dy);
                    int rowOffset = y * width;

                    ComputeInteriorSpan(width, height, a, by, tx, c, dy, ty, flipped, out int vecStart, out int vecEnd);

                    for (int x = 0; x < vecStart; x++) {
                        AccumulateScalarPixel(source, stackBase, counts, uniformCount, width, height, rowOffset + x, (a * x) + by + tx, (c * x) + dy + ty, flipped);
                    }

                    int col = vecStart;
                    if (useAvx) {
                        int limit4 = vecEnd - 3;
                        while (col < limit4) {
                            if (allowFastRuns && TryComputeContiguousRun(col, vecEnd, a, by, tx, c, dy, ty, out int left0, out int top0, out int runEnd)) {
                                Vector256<double> cols = Vector256.Create((double)col) + colOffsets;
                                Vector256<double> lefts = Vector256.Create((double)left0) + colOffsets;
                                Vector256<double> topVec = Vector256.Create((double)top0);
                                int runLimit = runEnd - 3;

                                if (typeof(TSource) == typeof(float)) {
                                    float* row0 = srcFloat + (top0 * width) + left0;
                                    float* row1 = row0 + width;
                                    for (; col < runLimit; col += 4) {
                                        Vector256<double> fx = ((aVec * cols) + byVec + txVec) - lefts;
                                        Vector256<double> fy = ((cVec * cols) + dyVec + tyVec) - topVec;

                                        Vector256<double> p00 = Avx.ConvertToVector256Double(Vector128.Load(row0));
                                        Vector256<double> p01 = Avx.ConvertToVector256Double(Vector128.Load(row0 + 1));
                                        Vector256<double> upper = p00 + ((p01 - p00) * fx);

                                        Vector256<double> p10 = Avx.ConvertToVector256Double(Vector128.Load(row1));
                                        Vector256<double> p11 = Avx.ConvertToVector256Double(Vector128.Load(row1 + 1));
                                        Vector256<double> lower = p10 + ((p11 - p10) * fx);

                                        Vector128<float> values = Avx.ConvertToVector128Single(upper + ((lower - upper) * fy));
                                        if (Vector128.LessThanOrEqualAll(Vector128.Abs(values), floatMaxVec)) {
                                            AccumulateFourValues(stackBase, counts, byteCounts, ushortCounts, uintCounts, uniformCountVec, zero, one, rowOffset + col, values);
                                        } else {
                                            for (int k = 0; k < 4; k++) {
                                                int x = col + k;
                                                AccumulateScalarPixel(source, stackBase, counts, uniformCount, width, height, rowOffset + x, (a * x) + by + tx, (c * x) + dy + ty, false);
                                            }
                                        }

                                        row0 += 4;
                                        row1 += 4;
                                        cols += four;
                                        lefts += four;
                                    }
                                } else {
                                    ushort* row0 = srcUshort + (top0 * width) + left0;
                                    ushort* row1 = row0 + width;
                                    for (; col < runLimit; col += 4) {
                                        Vector256<double> fx = ((aVec * cols) + byVec + txVec) - lefts;
                                        Vector256<double> fy = ((cVec * cols) + dyVec + tyVec) - topVec;

                                        Vector256<double> p00 = Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(*(ulong*)row0).AsUInt16()));
                                        Vector256<double> p01 = Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(*(ulong*)(row0 + 1)).AsUInt16()));
                                        Vector256<double> upper = p00 + ((p01 - p00) * fx);

                                        Vector256<double> p10 = Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(*(ulong*)row1).AsUInt16()));
                                        Vector256<double> p11 = Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(*(ulong*)(row1 + 1)).AsUInt16()));
                                        Vector256<double> lower = p10 + ((p11 - p10) * fx);

                                        Vector128<float> values = Avx.ConvertToVector128Single((upper + ((lower - upper) * fy)) / maxUshortVec);
                                        AccumulateFourValues(stackBase, counts, byteCounts, ushortCounts, uintCounts, uniformCountVec, zero, one, rowOffset + col, values);

                                        row0 += 4;
                                        row1 += 4;
                                        cols += four;
                                        lefts += four;
                                    }
                                }
                                continue;
                            }

                            AccumulateFourGeneral(source, srcFloat, srcUshort, stackBase, counts, byteCounts, ushortCounts, uintCounts,
                                uniformCount, width, height, rowOffset, col, a, by, tx, c, dy, ty, flipped);
                            col += 4;
                        }
                    }

                    for (int x = col; x < width; x++) {
                        AccumulateScalarPixel(source, stackBase, counts, uniformCount, width, height, rowOffset + x, (a * x) + by + tx, (c * x) + dy + ty, flipped);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void AccumulateFourValues<TCount>(float* stackBase, TCount[] counts, byte* byteCounts, ushort* ushortCounts, uint* uintCounts,
                Vector256<double> uniformCountVec, Vector256<double> zero, Vector256<double> one, int index, Vector128<float> values)
                where TCount : unmanaged, INumberBase<TCount> {
            Vector256<double> previous = Avx.ConvertToVector256Double(Vector128.Load(stackBase + index));
            Vector256<double> sampled = Avx.ConvertToVector256Double(values);

            Vector256<double> count;
            if (counts == null) {
                count = uniformCountVec;
            } else if (typeof(TCount) == typeof(byte)) {
                byte* cp = byteCounts + index;
                count = Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(*(uint*)cp).AsByte()));
                // Byte counts are promoted before reaching byte.MaxValue, so +1 per lane cannot carry.
                *(uint*)cp += 0x01010101u;
            } else if (typeof(TCount) == typeof(ushort)) {
                ushort* cp = ushortCounts + index;
                count = Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(*(ulong*)cp).AsUInt16()));
                cp[0]++;
                cp[1]++;
                cp[2]++;
                cp[3]++;
            } else if (typeof(TCount) == typeof(uint)) {
                uint* cp = uintCounts + index;
                count = Vector256.Create((double)cp[0], cp[1], cp[2], cp[3]);
                cp[0]++;
                cp[1]++;
                cp[2]++;
                cp[3]++;
            } else {
                count = Vector256.Create(double.CreateChecked(counts[index]), double.CreateChecked(counts[index + 1]),
                    double.CreateChecked(counts[index + 2]), double.CreateChecked(counts[index + 3]));
                counts[index] = TCount.CreateChecked(count.GetElement(0) + 1d);
                counts[index + 1] = TCount.CreateChecked(count.GetElement(1) + 1d);
                counts[index + 2] = TCount.CreateChecked(count.GetElement(2) + 1d);
                counts[index + 3] = TCount.CreateChecked(count.GetElement(3) + 1d);
            }

            Vector256<double> average = previous + ((sampled - previous) / (count + one));
            average = Vector256.ConditionalSelect(Vector256.Equals(count, zero), sampled, average);
            Vector128.Store(Avx.ConvertToVector128Single(average), stackBase + index);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe void AccumulateFourGeneral<TSource, TCount>(TSource[] source, float* srcFloat, ushort* srcUshort,
                float* stackBase, TCount[] counts, byte* byteCounts, ushort* ushortCounts, uint* uintCounts,
                int uniformCount, int width, int height, int rowOffset, int col,
                double a, double by, double tx, double c, double dy, double ty, bool flipped)
                where TSource : unmanaged, INumberBase<TSource>
                where TCount : unmanaged, INumberBase<TCount> {
            Vector256<double> zero = Vector256<double>.Zero;
            Vector256<double> columns = Vector256.Create((double)col) + Vector256.Create(0d, 1d, 2d, 3d);
            Vector256<double> sx = (Vector256.Create(a) * columns) + Vector256.Create(by) + Vector256.Create(tx);
            Vector256<double> sy = (Vector256.Create(c) * columns) + Vector256.Create(dy) + Vector256.Create(ty);
            if (flipped) {
                sx = Vector256.Create(width - 1d) - sx;
                sy = Vector256.Create(height - 1d) - sy;
            }

            Vector256<double> left = Vector256.Floor(sx);
            Vector256<double> top = Vector256.Floor(sy);
            Vector256<double> fx = sx - left;
            Vector256<double> fy = sy - top;

            Vector128<int> leftInt = Avx.ConvertToVector128Int32WithTruncation(left);
            Vector128<int> topInt = Avx.ConvertToVector128Int32WithTruncation(top);
            int i0 = (topInt.GetElement(0) * width) + leftInt.GetElement(0);
            int i1 = (topInt.GetElement(1) * width) + leftInt.GetElement(1);
            int i2 = (topInt.GetElement(2) * width) + leftInt.GetElement(2);
            int i3 = (topInt.GetElement(3) * width) + leftInt.GetElement(3);

            Vector256<double> p00, p01, p10, p11;
            if (typeof(TSource) == typeof(float)) {
                p00 = Avx.ConvertToVector256Double(Vector128.Create(srcFloat[i0], srcFloat[i1], srcFloat[i2], srcFloat[i3]));
                p01 = Avx.ConvertToVector256Double(Vector128.Create(srcFloat[i0 + 1], srcFloat[i1 + 1], srcFloat[i2 + 1], srcFloat[i3 + 1]));
                p10 = Avx.ConvertToVector256Double(Vector128.Create(srcFloat[i0 + width], srcFloat[i1 + width], srcFloat[i2 + width], srcFloat[i3 + width]));
                p11 = Avx.ConvertToVector256Double(Vector128.Create(srcFloat[i0 + width + 1], srcFloat[i1 + width + 1], srcFloat[i2 + width + 1], srcFloat[i3 + width + 1]));
            } else {
                p00 = Vector256.Create((double)srcUshort[i0], srcUshort[i1], srcUshort[i2], srcUshort[i3]);
                p01 = Vector256.Create((double)srcUshort[i0 + 1], srcUshort[i1 + 1], srcUshort[i2 + 1], srcUshort[i3 + 1]);
                p10 = Vector256.Create((double)srcUshort[i0 + width], srcUshort[i1 + width], srcUshort[i2 + width], srcUshort[i3 + width]);
                p11 = Vector256.Create((double)srcUshort[i0 + width + 1], srcUshort[i1 + width + 1], srcUshort[i2 + width + 1], srcUshort[i3 + width + 1]);
            }

            Vector256<double> upper = Interpolate(p00, p01, fx, zero);
            Vector256<double> lower = Interpolate(p10, p11, fx, zero);
            Vector256<double> sample = Interpolate(upper, lower, fy, zero);
            if (typeof(TSource) == typeof(ushort)) {
                sample /= Vector256.Create((double)ushort.MaxValue);
            }
            Vector128<float> values = Avx.ConvertToVector128Single(sample);
            if (Vector128.LessThanOrEqualAll(Vector128.Abs(values), Vector128.Create(float.MaxValue))) {
                AccumulateFourValues(stackBase, counts, byteCounts, ushortCounts, uintCounts, Vector256.Create((double)uniformCount), zero, Vector256.Create(1d), rowOffset + col, values);
            } else {
                for (int k = 0; k < 4; k++) {
                    int x = col + k;
                    AccumulateScalarPixel(source, stackBase, counts, uniformCount, width, height, rowOffset + x, (a * x) + by + tx, (c * x) + dy + ty, flipped);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryComputeContiguousRun(int col, int vecEnd, double a, double by, double tx, double c, double dy, double ty,
                out int left0, out int top0, out int runEnd) {
            const double eps = 1e-8;
            double sx0 = ((a * col) + by) + tx;
            double sy0 = ((c * col) + dy) + ty;
            left0 = (int)Math.Floor(sx0);
            top0 = (int)Math.Floor(sy0);
            double fx0 = sx0 - left0;
            double fy0 = sy0 - top0;
            if (fx0 < eps || fx0 > 1d - eps || fy0 < eps || fy0 > 1d - eps) {
                runEnd = col;
                return false;
            }

            int maxPixels = vecEnd - col;
            double da = a - 1d;
            if (da > 0d) {
                double k = ((1d - eps) - fx0) / da;
                if (k < maxPixels) {
                    maxPixels = (int)Math.Floor(k);
                }
            } else if (da < 0d) {
                double k = (eps - fx0) / da;
                if (k < maxPixels) {
                    maxPixels = (int)Math.Floor(k);
                }
            }

            if (c > 0d) {
                double k = ((1d - eps) - fy0) / c;
                if (k < maxPixels) {
                    maxPixels = (int)Math.Floor(k);
                }
            } else if (c < 0d) {
                double k = (eps - fy0) / c;
                if (k < maxPixels) {
                    maxPixels = (int)Math.Floor(k);
                }
            }

            if (maxPixels < 4) {
                runEnd = col;
                return false;
            }

            runEnd = col + maxPixels;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void AccumulateScalarPixel<TSource, TCount>(TSource[] source, float* stackBase, TCount[] counts, int uniformCount,
                int width, int height, int index, double sx, double sy, bool flipped)
                where TSource : unmanaged, INumberBase<TSource>
                where TCount : unmanaged, INumberBase<TCount> {
            if (!TrySample(source, width, height, sx, sy, flipped, out float value)) {
                return;
            }
            uint scalarCount = counts == null ? (uint)uniformCount : uint.CreateChecked(counts[index]);
            stackBase[index] = scalarCount == 0 ? value : (float)(stackBase[index] + (((double)value - stackBase[index]) / (scalarCount + 1d)));
            if (counts != null) {
                counts[index] = TCount.CreateChecked(scalarCount + 1);
            }
        }

        private static void ComputeInteriorSpan(int width, int height, double a, double by, double tx, double c, double dy, double ty, bool flipped, out int startX, out int endX) {
            // Solve strictly interior [margin, limit - margin] bounds once per row so the vector loop needs no bounds checks.
            const double margin = 1e-4;
            double lo = 0d;
            double hi = width - 1d;

            double xSlope = flipped ? -a : a;
            double xBase = flipped ? (width - 1d) - (by + tx) : by + tx;
            double ySlope = flipped ? -c : c;
            double yBase = flipped ? (height - 1d) - (dy + ty) : dy + ty;

            IntersectLinearInterval(xSlope, xBase, margin, (width - 1d) - margin, ref lo, ref hi);
            IntersectLinearInterval(ySlope, yBase, margin, (height - 1d) - margin, ref lo, ref hi);

            if (lo > hi) {
                startX = width;
                endX = width;
                return;
            }

            startX = Math.Clamp((int)Math.Ceiling(lo), 0, width);
            endX = Math.Clamp((int)Math.Floor(hi) + 1, startX, width);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void IntersectLinearInterval(double slope, double intercept, double minVal, double maxVal, ref double lo, ref double hi) {
            if (minVal > maxVal) {
                lo = 1d;
                hi = 0d;
                return;
            }
            if (slope == 0d) {
                if (intercept < minVal || intercept > maxVal) {
                    lo = 1d;
                    hi = 0d;
                }
                return;
            }

            double t0 = (minVal - intercept) / slope;
            double t1 = (maxVal - intercept) / slope;
            if (t0 > t1) {
                (t0, t1) = (t1, t0);
            }
            if (t0 > lo) {
                lo = t0;
            }
            if (t1 < hi) {
                hi = t1;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<double> Interpolate(Vector256<double> first, Vector256<double> second, Vector256<double> fraction, Vector256<double> zero) {
            return Vector256.ConditionalSelect(Vector256.Equals(fraction, zero), first, first + ((second - first) * fraction));
        }
    }
}
