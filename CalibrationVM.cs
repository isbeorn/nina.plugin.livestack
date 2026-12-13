using NINA.Core.Utility;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.Profile.Interfaces;
using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NINA.Core.Utility.Notification;
using NINA.Core.Utility.WindowService;
using NINA.Plugin.Livestack.Image;
using NINA.Plugin.Livestack.LivestackDockables;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using NINA.WPF.Base.ViewModel;
using MathNet.Numerics.Statistics;
using System.Linq;

namespace NINA.Plugin.Livestack {

    public partial class CalibrationVM : BaseVM {

        public CalibrationVM(IProfileService profileService, IImageDataFactory imageDataFactory, IWindowServiceFactory windowServiceFactory, IPluginOptionsAccessor pluginSettings) : base(profileService) {
            this.imageDataFactory = imageDataFactory;
            this.windowServiceFactory = windowServiceFactory;
            this.pluginSettings = pluginSettings;
            InitializeLibraries();

            profileService.ProfileChanged += ProfileService_ProfileChanged;
        }

        private void ProfileService_ProfileChanged(object sender, EventArgs e) {
            InitializeLibraries();
        }

        private void InitializeLibraries() {
            var darkLibrary = new AsyncObservableCollection<CalibrationFrameMeta>(pluginSettings.GetValueString(nameof(DarkLibrary), "").FromStringToList<CalibrationFrameMeta>());
            var darkLibraryInitialCount = darkLibrary.Count;
            var darkLibraryBackfilled = false;
            foreach (var item in darkLibrary.ToList()) {
                if (!File.Exists(item.Path)) {
                    Logger.Warning($"DARK master not found: {item.Path}");
                    darkLibrary.Remove(item);
                } else if (BackfillBinningIfUnknown(item)) {
                    darkLibraryBackfilled = true;
                }
            }
            DarkLibrary = darkLibrary;
            if (darkLibrary.Count != darkLibraryInitialCount || darkLibraryBackfilled) {
                pluginSettings.SetValueString(nameof(DarkLibrary), DarkLibrary.FromListToString());
            }

            var biasLibrary = new AsyncObservableCollection<CalibrationFrameMeta>(pluginSettings.GetValueString(nameof(BiasLibrary), "").FromStringToList<CalibrationFrameMeta>());
            var biasLibraryInitialCount = biasLibrary.Count;
            var biasLibraryBackfilled = false;
            foreach (var item in biasLibrary.ToList()) {
                if (!File.Exists(item.Path)) {
                    Logger.Warning($"BIAS master not found: {item.Path}");
                    biasLibrary.Remove(item);
                } else if (BackfillBinningIfUnknown(item)) {
                    biasLibraryBackfilled = true;
                }
            }
            BiasLibrary = biasLibrary;
            if (biasLibrary.Count != biasLibraryInitialCount || biasLibraryBackfilled) {
                pluginSettings.SetValueString(nameof(BiasLibrary), BiasLibrary.FromListToString());
            }

            var flatLibrary = new AsyncObservableCollection<CalibrationFrameMeta>(pluginSettings.GetValueString(nameof(FlatLibrary), "").FromStringToList<CalibrationFrameMeta>());
            var flatLibraryInitialCount = flatLibrary.Count;
            var flatLibraryBackfilled = false;
            foreach (var item in flatLibrary.ToList()) {
                if (!File.Exists(item.Path)) {
                    Logger.Warning($"Flat master not found: {item.Path}");
                    flatLibrary.Remove(item);
                } else if (double.IsNaN(item.Mean)) {
                    Logger.Warning($"Flat master meta info does not contain calculated mean value: {item.Path}");
                    flatLibrary.Remove(item);
                } else if (BackfillBinningIfUnknown(item)) {
                    flatLibraryBackfilled = true;
                }
            }
            FlatLibrary = flatLibrary;
            if (flatLibrary.Count != flatLibraryInitialCount || flatLibraryBackfilled) {
                pluginSettings.SetValueString(nameof(FlatLibrary), FlatLibrary.FromListToString());
            }

            SessionFlatLibrary = new AsyncObservableCollection<CalibrationFrameMeta>();
        }

        private bool BackfillBinningIfUnknown(CalibrationFrameMeta item) {
            if (item.HasBinX && item.HasBinY) {
                return false;
            }
            try {
                using (var fits = new CFitsioFITSReader(item.Path)) {
                    var header = fits.ReadHeader();
                    var metaData = header.ExtractMetaData();
                    var (binX, binY) = CFitsioFITSReader.ExtractBinning(header, metaData);
                    if (!item.HasBinX) {
                        item.BinX = binX;
                    }
                    if (!item.HasBinY) {
                        item.BinY = binY;
                    }
                }
                return true;
            } catch (Exception ex) {
                Logger.Warning($"Failed to read binning from FITS header for {item.Path}: {ex.Message}");
                return false;
            }
        }

        [ObservableProperty]
        private AsyncObservableCollection<CalibrationFrameMeta> biasLibrary;

        [ObservableProperty]
        private AsyncObservableCollection<CalibrationFrameMeta> darkLibrary;

        [ObservableProperty]
        private AsyncObservableCollection<CalibrationFrameMeta> flatLibrary;

        [ObservableProperty]
        private AsyncObservableCollection<CalibrationFrameMeta> sessionFlatLibrary;

        private readonly IImageDataFactory imageDataFactory;
        private readonly IWindowServiceFactory windowServiceFactory;
        private readonly IPluginOptionsAccessor pluginSettings;

        [RelayCommand]
        private void DeleteBiasMaster(CalibrationFrameMeta c) {
            BiasLibrary.Remove(c);
            pluginSettings.SetValueString(nameof(BiasLibrary), BiasLibrary.FromListToString());
        }

        [RelayCommand]
        private void DeleteDarkMaster(CalibrationFrameMeta c) {
            DarkLibrary.Remove(c);
            pluginSettings.SetValueString(nameof(DarkLibrary), DarkLibrary.FromListToString());
        }

        [RelayCommand]
        private void DeleteFlatMaster(CalibrationFrameMeta c) {
            FlatLibrary.Remove(c);
            pluginSettings.SetValueString(nameof(FlatLibrary), FlatLibrary.FromListToString());
        }

        [RelayCommand]
        private void DeleteSessionFlatMaster(CalibrationFrameMeta c) {
            SessionFlatLibrary.Remove(c);
        }

        public void AddCalibrationFrame(CalibrationFrameMeta frame) {
            if (frame.Type == CalibrationFrameType.BIAS) {
                BiasLibrary.Add(frame);
                pluginSettings.SetValueString(nameof(BiasLibrary), BiasLibrary.FromListToString());
            } else if (frame.Type == CalibrationFrameType.DARK) {
                DarkLibrary.Add(frame);
                pluginSettings.SetValueString(nameof(DarkLibrary), DarkLibrary.FromListToString());
            } else if (frame.Type == CalibrationFrameType.FLAT) {
                FlatLibrary.Add(frame);
                pluginSettings.SetValueString(nameof(FlatLibrary), FlatLibrary.FromListToString());
            }
        }

        public void AddSessionFlatMaster(CalibrationFrameMeta frame) {
            SessionFlatLibrary.Add(frame);
        }

        [RelayCommand]
        private async Task AddSessionFlatMaster() {
            var dialog = new OpenFileDialog();
            dialog.Title = "Add Calibration Frame";
            dialog.FileName = "";
            dialog.DefaultExt = ".fits";
            dialog.Filter = "Flexible Image Transport System|*.fits;*.fit";

            if (dialog.ShowDialog() == true) {
                var width = 0;
                var height = 0;
                int gain = -1;
                int offset = -1;
                int binX = -1;
                int binY = -1;
                string filter = "";
                double exposureTime = 0;
                float mean = float.NaN;
                string imageType = "";

                var extension = Path.GetExtension(dialog.FileName).ToLower();
                if (extension == ".fits" || extension == ".fit") {
                    using (var fits = new CFitsioFITSReader(dialog.FileName)) {
                        var header = fits.ReadHeader();
                        var metaData = header.ExtractMetaData();

                        imageType = metaData.Image.ImageType;
                        gain = metaData.Camera.Gain;
                        offset = metaData.Camera.Offset;
                        (binX, binY) = CFitsioFITSReader.ExtractBinning(header, metaData);
                        filter = metaData.FilterWheel.Filter;
                        exposureTime = double.IsNaN(metaData.Image.ExposureTime) ? 0 : metaData.Image.ExposureTime;
                        width = fits.Width;
                        height = fits.Height;

                        mean = (float)fits.ReadAllPixelsAsFloat().Mean();
                    }
                } else {
                    Notification.ShowError("Unsupported file format");
                    return;
                }

                CalibrationFrameMeta frame = new CalibrationFrameMeta();
                frame.Path = dialog.FileName;
                if (imageType.ToLower() == "flat" || imageType.ToLower() == "'flat'") {
                    frame.Type = CalibrationFrameType.FLAT;
                }

                frame.Gain = gain;
                frame.Offset = offset;
                frame.BinX = binX;
                frame.BinY = binY;
                frame.Filter = filter;
                frame.ExposureTime = exposureTime;
                frame.Width = width;
                frame.Height = height;
                frame.Mean = mean;

                var service = windowServiceFactory.Create();
                var prompt = new CalibrationFramePrompt(frame);
                await service.ShowDialog(prompt, "Calibration Frame Wizard", System.Windows.ResizeMode.NoResize, System.Windows.WindowStyle.ToolWindow);

                if (prompt.Continue) {
                    if (string.IsNullOrEmpty(frame.Filter)) { frame.Filter = LiveStackBag.NOFILTER; }
                    if (frame.Type == CalibrationFrameType.FLAT) {
                        SessionFlatLibrary.Add(frame);
                    }
                }
            }
        }

        [RelayCommand]
        private async Task AddCalibrationFrame() {
            var dialog = new OpenFileDialog();
            dialog.Title = "Add Calibration Frame";
            dialog.FileName = "";
            dialog.DefaultExt = ".fits";
            dialog.Filter = "Flexible Image Transport System|*.fits;*.fit;*.fits.fz";

            if (dialog.ShowDialog() == true) {
                var width = 0;
                var height = 0;
                int gain = -1;
                int offset = -1;
                int binX = -1;
                int binY = -1;
                string filter = "";
                double exposureTime = 0;
                float mean = float.NaN;
                string imageType = "";

                var extension = Path.GetExtension(dialog.FileName).ToLower();
                if (extension == ".fits" || extension == ".fit") {
                    using (var fits = new CFitsioFITSReader(dialog.FileName)) {
                        var header = fits.ReadHeader();
                        var metaData = header.ExtractMetaData();

                        imageType = metaData.Image.ImageType;
                        gain = metaData.Camera.Gain;
                        offset = metaData.Camera.Offset;
                        (binX, binY) = CFitsioFITSReader.ExtractBinning(header, metaData);
                        filter = metaData.FilterWheel.Filter;
                        exposureTime = double.IsNaN(metaData.Image.ExposureTime) ? 0 : metaData.Image.ExposureTime;
                        width = fits.Width;
                        height = fits.Height;

                        mean = (float)fits.ReadAllPixelsAsFloat().Mean();
                    }
                } else {
                    Notification.ShowError("Unsupported file format");
                    return;
                }

                CalibrationFrameMeta frame = new CalibrationFrameMeta();
                frame.Path = dialog.FileName;
                if (imageType.ToLower() == "dark" || imageType.ToLower() == "'dark'") {
                    frame.Type = CalibrationFrameType.DARK;
                } else if (imageType.ToLower() == "bias" || imageType.ToLower() == "'bias'") {
                    frame.Type = CalibrationFrameType.BIAS;
                } else if (imageType.ToLower() == "flat" || imageType.ToLower() == "'flat'") {
                    frame.Type = CalibrationFrameType.FLAT;
                }

                frame.Gain = gain;
                frame.Offset = offset;
                frame.BinX = binX;
                frame.BinY = binY;
                frame.Filter = filter;
                frame.ExposureTime = exposureTime;
                frame.Width = width;
                frame.Height = height;
                frame.Mean = mean;

                var service = windowServiceFactory.Create();
                var prompt = new CalibrationFramePrompt(frame);
                await service.ShowDialog(prompt, "Calibration Frame Wizard", System.Windows.ResizeMode.NoResize, System.Windows.WindowStyle.ToolWindow);

                if (prompt.Continue) {
                    if (string.IsNullOrEmpty(frame.Filter)) { frame.Filter = LiveStackBag.NOFILTER; }
                    if (frame.Type == CalibrationFrameType.BIAS) {
                        BiasLibrary.Add(frame);
                        pluginSettings.SetValueString(nameof(BiasLibrary), BiasLibrary.FromListToString());
                    } else if (frame.Type == CalibrationFrameType.DARK) {
                        DarkLibrary.Add(frame);
                        pluginSettings.SetValueString(nameof(DarkLibrary), DarkLibrary.FromListToString());
                    } else if (frame.Type == CalibrationFrameType.FLAT) {
                        FlatLibrary.Add(frame);
                        pluginSettings.SetValueString(nameof(FlatLibrary), FlatLibrary.FromListToString());
                    }
                }
            }
        }
    }
}