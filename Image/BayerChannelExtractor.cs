using NINA.Core.Enum;
using NINA.Image.ImageData;
using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace NINA.Plugin.Livestack.Image {
    /// <summary>Extracts OSC channels without constructing an unused RGB display bitmap.</summary>
    internal static class BayerChannelExtractor {
        private const uint DivideBy5Magic = 0xCCCCCCCDu;

        internal static bool TryExtract(float[] source, int width, int height, SensorType pattern, out LRGBArrays channels) {
            channels = null;
            // Keep NINA's bitmap path for other layouts, including padded odd-width rows.
            int redPhase = pattern switch {
                SensorType.RGGB => 0,
                SensorType.GRBG => 1,
                SensorType.GBRG => 2,
                SensorType.BGGR => 3,
                _ => -1
            };
            if (redPhase < 0 || width < 2 || height < 2 || (width & 1) != 0) {
                return false;
            }
            ArgumentNullException.ThrowIfNull(source);
            int length = checked(width * height);
            if (source.Length != length) {
                throw new ArgumentException("Source length must match the frame dimensions.", nameof(source));
            }

            ushort[] red = GC.AllocateUninitializedArray<ushort>(length);
            ushort[] green = GC.AllocateUninitializedArray<ushort>(length);
            ushort[] blue = GC.AllocateUninitializedArray<ushort>(length);

            ushort[] row0 = ArrayPool<ushort>.Shared.Rent(width);
            ushort[] row1 = ArrayPool<ushort>.Shared.Rent(width);
            ushort[] row2 = ArrayPool<ushort>.Shared.Rent(width);
            try {
                // Convert each source row once into a 3-row rolling buffer instead of 9x per pixel.
                ConvertRowToUShort(source, 0, row0, width);
                ConvertRowToUShort(source, width, row1, width);

                ExtractBorderRow(row0, row0, row1, width, 0, height, redPhase, red, green, blue);

                ushort[] top = row0;
                ushort[] mid = row1;
                ushort[] bot = row2;
                int redRowParity = redPhase >> 1;
                bool evenIsRed = (redPhase & 1) == 0;

                for (int y = 1; y < height - 1; y++) {
                    ConvertRowToUShort(source, (y + 1) * width, bot, width);

                    int rowOffset = y * width;
                    ExtractBorderPixel(top, mid, bot, width, 0, y, height, redPhase, out red[rowOffset], out green[rowOffset], out blue[rowOffset]);

                    bool isRedRow = (y & 1) == redRowParity;
                    ExtractInteriorRow(top, mid, bot, red, green, blue, rowOffset, width, isRedRow, evenIsRed);

                    int lastIndex = rowOffset + width - 1;
                    ExtractBorderPixel(top, mid, bot, width, width - 1, y, height, redPhase, out red[lastIndex], out green[lastIndex], out blue[lastIndex]);

                    (top, mid, bot) = (mid, bot, top);
                }

                // After the loop, top holds row height-2 and mid holds row height-1.
                ExtractBorderRow(top, mid, mid, width, height - 1, height, redPhase, red, green, blue);
            } finally {
                ArrayPool<ushort>.Shared.Return(row0);
                ArrayPool<ushort>.Shared.Return(row1);
                ArrayPool<ushort>.Shared.Return(row2);
            }

            channels = new LRGBArrays(Array.Empty<ushort>(), red, green, blue);
            return true;
        }

        private static unsafe void ConvertRowToUShort(float[] source, int sourceOffset, ushort[] destination, int width) {
            int x = 0;
            if (Avx2.IsSupported && width >= 8) {
                Vector256<float> zero = Vector256<float>.Zero;
                Vector256<float> one = Vector256.Create(1.0f);
                Vector256<float> maxUshort = Vector256.Create((float)ushort.MaxValue);
                int vectorEnd = width - 7;

                fixed (float* srcPtr = source)
                fixed (ushort* dstPtr = destination) {
                    float* srcRow = srcPtr + sourceOffset;
                    for (; x < vectorEnd; x += 8) {
                        Vector256<float> v = Vector256.Load(srcRow + x);
                        v = Vector256.ConditionalSelect(Vector256.GreaterThan(v, zero), v, zero);
                        v = Vector256.Min(v, one);
                        Vector256<int> ints = Avx.ConvertToVector256Int32WithTruncation(v * maxUshort);
                        Vector128<ushort> packed = Sse41.PackUnsignedSaturate(ints.GetLower(), ints.GetUpper());
                        Vector128.Store(packed, dstPtr + x);
                    }
                }
            }

            for (; x < width; x++) {
                destination[x] = Extensions.ToUShort(source[sourceOffset + x]);
            }
        }

        private static unsafe void ExtractInteriorRow(ushort[] top, ushort[] mid, ushort[] bot,
                ushort[] red, ushort[] green, ushort[] blue, int rowOffset, int width, bool isRedRow, bool evenIsRed) {
            int x = 1;
            int endX = width - 1;

            if (Avx2.IsSupported && endX - x >= 8) {
                // Lanes 0,2,4,6 are odd x (starting at x = 1); lanes 1,3,5,7 are even x.
                // On a red row, red sits on even x when evenIsRed (blend mask 0xAA picks odd lanes = even x).
                // On a blue row, blue sits on odd x when evenIsRed (blend mask 0x55 picks even lanes = odd x).
                bool primaryOnOddLanes = isRedRow ? evenIsRed : !evenIsRed;
                Vector256<uint> magic5 = Vector256.Create(DivideBy5Magic);
                int vectorEnd = endX - 7;

                fixed (ushort* topPtr = top)
                fixed (ushort* midPtr = mid)
                fixed (ushort* botPtr = bot)
                fixed (ushort* redPtr = red)
                fixed (ushort* greenPtr = green)
                fixed (ushort* bluePtr = blue) {
                    ushort* redRow = redPtr + rowOffset;
                    ushort* greenRow = greenPtr + rowOffset;
                    ushort* blueRow = bluePtr + rowOffset;

                    for (; x < vectorEnd; x += 8) {
                        Vector256<int> c = Avx2.ConvertToVector256Int32(Vector128.Load(midPtr + x));
                        Vector256<int> h = Avx2.Add(
                            Avx2.ConvertToVector256Int32(Vector128.Load(midPtr + x - 1)),
                            Avx2.ConvertToVector256Int32(Vector128.Load(midPtr + x + 1)));
                        Vector256<int> v = Avx2.Add(
                            Avx2.ConvertToVector256Int32(Vector128.Load(topPtr + x)),
                            Avx2.ConvertToVector256Int32(Vector128.Load(botPtr + x)));
                        Vector256<int> d = Avx2.Add(
                            Avx2.Add(
                                Avx2.ConvertToVector256Int32(Vector128.Load(topPtr + x - 1)),
                                Avx2.ConvertToVector256Int32(Vector128.Load(topPtr + x + 1))),
                            Avx2.Add(
                                Avx2.ConvertToVector256Int32(Vector128.Load(botPtr + x - 1)),
                                Avx2.ConvertToVector256Int32(Vector128.Load(botPtr + x + 1))));

                        Vector256<int> gAtPrimary = Avx2.ShiftRightLogical(Avx2.Add(h, v), 2);
                        Vector256<int> dDiv4 = Avx2.ShiftRightLogical(d, 2);
                        Vector256<int> hDiv2 = Avx2.ShiftRightLogical(h, 1);
                        Vector256<int> vDiv2 = Avx2.ShiftRightLogical(v, 1);
                        Vector256<int> gAtGreen = DivideBy5(Avx2.Add(c, d), magic5);

                        Vector256<int> outR;
                        Vector256<int> outG;
                        Vector256<int> outB;

                        if (isRedRow) {
                            if (primaryOnOddLanes) {
                                outR = Avx2.Blend(hDiv2, c, 0xAA);
                                outG = Avx2.Blend(gAtGreen, gAtPrimary, 0xAA);
                                outB = Avx2.Blend(vDiv2, dDiv4, 0xAA);
                            } else {
                                outR = Avx2.Blend(c, hDiv2, 0xAA);
                                outG = Avx2.Blend(gAtPrimary, gAtGreen, 0xAA);
                                outB = Avx2.Blend(dDiv4, vDiv2, 0xAA);
                            }
                        } else {
                            if (primaryOnOddLanes) {
                                outR = Avx2.Blend(vDiv2, dDiv4, 0xAA);
                                outG = Avx2.Blend(gAtGreen, gAtPrimary, 0xAA);
                                outB = Avx2.Blend(hDiv2, c, 0xAA);
                            } else {
                                outR = Avx2.Blend(dDiv4, vDiv2, 0xAA);
                                outG = Avx2.Blend(gAtPrimary, gAtGreen, 0xAA);
                                outB = Avx2.Blend(c, hDiv2, 0xAA);
                            }
                        }

                        Vector128.Store(Sse41.PackUnsignedSaturate(outR.GetLower(), outR.GetUpper()), redRow + x);
                        Vector128.Store(Sse41.PackUnsignedSaturate(outG.GetLower(), outG.GetUpper()), greenRow + x);
                        Vector128.Store(Sse41.PackUnsignedSaturate(outB.GetLower(), outB.GetUpper()), blueRow + x);
                    }
                }
            }

            for (; x < endX; x++) {
                int index = rowOffset + x;
                int center = mid[x];
                int horizontal = mid[x - 1] + mid[x + 1];
                int vertical = top[x] + bot[x];
                int diagonal = top[x - 1] + top[x + 1] + bot[x - 1] + bot[x + 1];
                bool isEven = (x & 1) == 0;

                if (isRedRow) {
                    if (isEven == evenIsRed) {
                        red[index] = (ushort)center;
                        green[index] = (ushort)((horizontal + vertical) >> 2);
                        blue[index] = (ushort)(diagonal >> 2);
                    } else {
                        red[index] = (ushort)(horizontal >> 1);
                        green[index] = (ushort)((center + diagonal) / 5);
                        blue[index] = (ushort)(vertical >> 1);
                    }
                } else {
                    if (isEven != evenIsRed) {
                        red[index] = (ushort)(diagonal >> 2);
                        green[index] = (ushort)((horizontal + vertical) >> 2);
                        blue[index] = (ushort)center;
                    } else {
                        red[index] = (ushort)(vertical >> 1);
                        green[index] = (ushort)((center + diagonal) / 5);
                        blue[index] = (ushort)(horizontal >> 1);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<int> DivideBy5(Vector256<int> sum, Vector256<uint> magic5) {
            // Exact floor(n / 5) for all uint n via ((ulong)n * 0xCCCCCCCD) >> 34.
            Vector256<ulong> evenProducts = Avx2.Multiply(sum.AsUInt32(), magic5);
            Vector256<ulong> oddProducts = Avx2.Multiply(Avx2.ShiftRightLogical(sum.AsUInt64(), 32).AsUInt32(), magic5);
            Vector256<uint> evenQ = Avx2.ShiftRightLogical(evenProducts, 34).AsUInt32();
            Vector256<uint> oddQ = Avx2.ShiftRightLogical(oddProducts, 2).AsUInt32();
            return Avx2.Blend(evenQ, oddQ, 0xAA).AsInt32();
        }

        private static void ExtractBorderRow(ushort[] top, ushort[] mid, ushort[] bot, int width, int y, int height, int redPhase,
                ushort[] red, ushort[] green, ushort[] blue) {
            int rowOffset = y * width;
            for (int x = 0; x < width; x++) {
                ExtractBorderPixel(top, mid, bot, width, x, y, height, redPhase, out red[rowOffset + x], out green[rowOffset + x], out blue[rowOffset + x]);
            }
        }

        private static void ExtractBorderPixel(ushort[] top, ushort[] mid, ushort[] bot, int width, int x, int y, int height, int redPhase,
                out ushort red, out ushort green, out ushort blue) {
            int redSum = 0, greenSum = 0, blueSum = 0;
            int redCount = 0, greenCount = 0, blueCount = 0;
            int minX = Math.Max(0, x - 1);
            int maxX = Math.Min(width - 1, x + 1);
            int minY = Math.Max(0, y - 1);
            int maxY = Math.Min(height - 1, y + 1);

            for (int yy = minY; yy <= maxY; yy++) {
                ushort[] row = yy < y ? top : (yy > y ? bot : mid);
                for (int xx = minX; xx <= maxX; xx++) {
                    int value = row[xx];
                    int phase = (xx & 1) | ((yy & 1) << 1);
                    if (phase == redPhase) {
                        redSum += value;
                        redCount++;
                    } else if (phase == (redPhase ^ 3)) {
                        blueSum += value;
                        blueCount++;
                    } else {
                        greenSum += value;
                        greenCount++;
                    }
                }
            }
            red = (ushort)(redSum / redCount);
            green = (ushort)(greenSum / greenCount);
            blue = (ushort)(blueSum / blueCount);
        }
    }
}
