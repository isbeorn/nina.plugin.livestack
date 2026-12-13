#nullable disable
using NINA.Core.Utility;
using NINA.Plugin.Livestack.Image;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

// Historical scalar implementation, retained only as an independent calibration oracle.
// This file is also linked into the benchmark project; it is not part of the plugin.
namespace NINA.Plugin.Livestack.TestSupport {

    internal sealed class CalibrationReference : IDisposable {

        internal class CalibrationMaster : IDisposable {

            public CalibrationMaster(CalibrationFrameMeta meta) {
                this.Meta = meta;
                this.dataCache = new float[meta.Height][];
                imageReader = new CFitsioFITSReader(meta.Path);
            }

            public CalibrationFrameMeta Meta { get; }

            private CFitsioFITSReader imageReader;
            private float[][] dataCache;

            public float[] ReadPixelRow(int row) {
                if (dataCache[row] == null) {
                    dataCache[row] = imageReader.ReadPixelRowAsFloat(row);
                }
                return dataCache[row];
            }

            public void Dispose() {
                try {
                    imageReader.Dispose();
                } catch { }
            }
        }

        public IList<CalibrationFrameMeta> FlatLibrary { get; } = new List<CalibrationFrameMeta>();
        public IList<CalibrationFrameMeta> DarkLibrary { get; } = new List<CalibrationFrameMeta>();
        public IList<CalibrationFrameMeta> BiasLibrary { get; } = new List<CalibrationFrameMeta>();
        private Dictionary<CalibrationFrameMeta, CalibrationMaster> masterCache = new Dictionary<CalibrationFrameMeta, CalibrationMaster>();

        public CalibrationReference() {
        }

        public void RegisterBiasMaster(CalibrationFrameMeta calibrationFrameMeta) {
            if (!BiasLibrary.Any(x => x.Equals(calibrationFrameMeta))) {
                BiasLibrary.Add(calibrationFrameMeta);
            }
        }

        public void ClearRegisteredMasters() {
            BiasLibrary.Clear();
            DarkLibrary.Clear();
            FlatLibrary.Clear();
        }

        public void RegisterDarkMaster(CalibrationFrameMeta calibrationFrameMeta) {
            if (!DarkLibrary.Any(x => x.Equals(calibrationFrameMeta))) {
                DarkLibrary.Add(calibrationFrameMeta);
            }
        }

        public void RegisterFlatMaster(CalibrationFrameMeta calibrationFrameMeta) {
            if (!FlatLibrary.Any(x => x.Equals(calibrationFrameMeta))) {
                FlatLibrary.Add(calibrationFrameMeta);
            }
        }

        private static CalibrationFrameMeta SelectByBinning(IList<CalibrationFrameMeta> library, Func<CalibrationFrameMeta, bool> predicate, int binX, int binY) {
            CalibrationFrameMeta best = null;
            int bestScore = -1;
            foreach (CalibrationFrameMeta x in library) {
                if (!predicate(x)) {
                    continue;
                }
                int score = GetBinningMatchScore(x, binX, binY);
                if (score > bestScore) {
                    best = x;
                    bestScore = score;
                    if (bestScore == 3) {
                        break;
                    }
                }
            }
            return best;
        }

        private static int GetBinningMatchScore(CalibrationFrameMeta x, int binX, int binY) {
            bool exactX = x.BinX == binX;
            bool exactY = x.BinY == binY;
            if (!exactX && x.BinX != -1) {
                return -1;
            }
            if (!exactY && x.BinY != -1) {
                return -1;
            }
            return (exactX && x.BinX != -1 ? 2 : 0) + (exactY && x.BinY != -1 ? 1 : 0);
        }

        private CalibrationMaster GetBiasMaster(int width, int height, int gain, int offset, int binX, int binY, string inFilter, bool isBayered) {
            var filter = string.IsNullOrWhiteSpace(inFilter) ? LiveStackBag.NOFILTER : inFilter;
            CalibrationFrameMeta meta = null;
            if (BiasLibrary?.Count > 0) {
                meta = SelectByBinning(BiasLibrary, x => x.Gain == gain && x.Offset == offset && x.Width == width && x.Height == height, binX, binY)
                    ?? SelectByBinning(BiasLibrary, x => x.Gain == gain && x.Offset == -1 && x.Width == width && x.Height == height, binX, binY)
                    ?? SelectByBinning(BiasLibrary, x => x.Gain == -1 && x.Offset == offset && x.Width == width && x.Height == height, binX, binY)
                    ?? SelectByBinning(BiasLibrary, x => x.Gain == -1 && x.Offset == -1 && x.Width == width && x.Height == height, binX, binY);
            }
            if (meta == null) {
                return null;
            }
            if (masterCache.ContainsKey(meta)) {
                return masterCache[meta];
            }
            var master = new CalibrationMaster(meta);
            masterCache.Add(meta, master);
            return master;
        }

        private CalibrationMaster GetDarkMaster(int width, int height, double exposureTime, int gain, int offset, int binX, int binY, string inFilter, bool isBayered) {
            var filter = string.IsNullOrWhiteSpace(inFilter) ? LiveStackBag.NOFILTER : inFilter;
            CalibrationFrameMeta meta = null;
            if (DarkLibrary?.Count > 0) {
                meta = SelectByBinning(DarkLibrary, x => x.Gain == gain && x.Offset == offset && x.ExposureTime == exposureTime && x.Width == width && x.Height == height, binX, binY)
                    ?? SelectByBinning(DarkLibrary, x => x.Gain == gain && x.Offset == -1 && x.ExposureTime == exposureTime && x.Width == width && x.Height == height, binX, binY)
                    ?? SelectByBinning(DarkLibrary, x => x.Gain == -1 && x.Offset == offset && x.ExposureTime == exposureTime && x.Width == width && x.Height == height, binX, binY)
                    ?? SelectByBinning(DarkLibrary, x => x.Gain == -1 && x.Offset == -1 && x.ExposureTime == exposureTime && x.Width == width && x.Height == height, binX, binY);
            }
            if (meta == null) {
                return null;
            }
            if (masterCache.ContainsKey(meta)) {
                return masterCache[meta];
            }
            if (meta == null) {
                return null;
            }
            var master = new CalibrationMaster(meta);
            masterCache.Add(meta, master);
            return master;
        }

        private CalibrationMaster GetFlatMaster(int width, int height, int binX, int binY, string inFilter, bool isBayered) {
            var filter = string.IsNullOrWhiteSpace(inFilter) ? LiveStackBag.NOFILTER : inFilter;
            CalibrationFrameMeta meta = null;
            if (FlatLibrary?.Count > 0) {
                meta = SelectByBinning(FlatLibrary, x => x.Filter == filter && x.Width == width && x.Height == height, binX, binY);
            }
            if (meta == null) {
                return null;
            }
            if (masterCache.ContainsKey(meta)) {
                return masterCache[meta];
            }
            if (meta == null) {
                return null;
            }
            var master = new CalibrationMaster(meta);
            masterCache.Add(meta, master);
            return master;
        }

        public float[] ApplyLightFrameCalibrationInPlace(CFitsioFITSReader image, int width, int height, double exposureTime, int gain, int offset, int binX, int binY, string inFilter, bool isBayered) {
            CalibrationMaster bias = null;
            if (LivestackMediator.Plugin.UseBiasForLights) {
                bias = GetBiasMaster(width, height, gain, offset, binX, binY, inFilter, isBayered);
            }
            var dark = GetDarkMaster(width, height, exposureTime, gain, offset, binX, binY, inFilter, isBayered);
            var flat = GetFlatMaster(width, height, binX, binY, inFilter, isBayered);

            var sb = new StringBuilder();
            sb.Append($"Calibrating \"{image.FilePath}\";");
            if (bias != null) {
                sb.Append($" using bias \"{bias.Meta.Path}\";");
            }
            if (dark != null) {
                sb.Append($" using dark \"{dark.Meta.Path}\";");
            }
            if (flat != null) {
                sb.Append($" using flat \"{flat.Meta.Path}\";");
            }
            Logger.Info(sb.ToString());

            float[] imageArray = new float[width * height];
            float flatCorrected = 1f;
            float[] biasRow = Array.Empty<float>();
            float[] darkRow = Array.Empty<float>();
            float[] flatRow = Array.Empty<float>();
            for (int idxRow = 0; idxRow < height; idxRow++) {
                if (bias != null) {
                    biasRow = bias.ReadPixelRow(idxRow);
                }
                if (dark != null) {
                    darkRow = dark.ReadPixelRow(idxRow);
                }
                if (flat != null) {
                    flatRow = flat.ReadPixelRow(idxRow);
                }

                var lightRow = image.ReadPixelRowAsFloat(idxRow);

                for (int idxCol = 0; idxCol < width; idxCol++) {
                    var pixelIndex = idxRow * width + idxCol;

                    float lightCorrected = lightRow[idxCol];
                    if (bias != null) {
                        lightCorrected = lightCorrected - biasRow[idxCol];
                    }
                    if (dark != null) {
                        lightCorrected = lightCorrected - darkRow[idxCol];
                    }

                    if (lightCorrected < 0f) { lightCorrected = 0; }
                    if (lightCorrected > 1f) { lightCorrected = 1f; }

                    if (flat != null) {
                        flatCorrected = flatRow[idxCol] / flat.Meta.Mean;
                    }

                    imageArray[pixelIndex] = (lightCorrected / flatCorrected);
                }
            }
            return imageArray;
        }

        public float[] ApplyFlatFrameCalibrationInPlace(CFitsioFITSReader image, int width, int height, double exposureTime, int gain, int offset, int binX, int binY, string inFilter, bool isBayered) {
            var bias = GetBiasMaster(width, height, gain, offset, binX, binY, inFilter, isBayered);
            CalibrationMaster dark = null;
            if (bias == null) {
                dark = GetDarkMaster(width, height, exposureTime, gain, offset, binX, binY, inFilter, isBayered);
            }

            var sb = new StringBuilder();
            sb.Append($"Calibrating \"{image.FilePath}\";");
            if (bias != null) {
                sb.Append($" using bias \"{bias.Meta.Path}\";");
            }
            if (dark != null) {
                sb.Append($" using dark \"{dark.Meta.Path}\";");
            }
            Logger.Info(sb.ToString());

            float[] imageArray = new float[width * height];
            float[] biasRow = Array.Empty<float>();
            float[] darkRow = Array.Empty<float>();
            for (int idxRow = 0; idxRow < height; idxRow++) {
                if (bias != null) {
                    biasRow = bias.ReadPixelRow(idxRow);
                }
                if (dark != null) {
                    darkRow = dark.ReadPixelRow(idxRow);
                }
                var flatRow = image.ReadPixelRowAsFloat(idxRow);

                for (int idxCol = 0; idxCol < width; idxCol++) {
                    var pixelIndex = idxRow * width + idxCol;
                    float flatCorrected = flatRow[idxCol];
                    if (bias != null) {
                        flatCorrected = flatCorrected - biasRow[idxCol];
                    }
                    if (dark != null) {
                        flatCorrected = flatCorrected - darkRow[idxCol];
                    }

                    if (flatCorrected < 0f) { flatCorrected = 0f; }
                    if (flatCorrected > 1f) { flatCorrected = 1f; }

                    imageArray[pixelIndex] = flatCorrected;
                }
            }
            return imageArray;
        }

        public void Dispose() {
            foreach (var item in masterCache) {
                try {
                    item.Value.Dispose();
                } catch { }
            }
            masterCache.Clear();
            BiasLibrary.Clear();
            DarkLibrary.Clear();
            FlatLibrary.Clear();
        }
    }
}
