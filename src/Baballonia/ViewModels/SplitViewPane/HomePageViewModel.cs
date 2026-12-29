using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Baballonia.Contracts;
using Baballonia.Helpers;
using Baballonia.Services;
using Baballonia.Services.events;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.Models;
using Baballonia.Services.Inference.Platforms;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Rect = Avalonia.Rect;

namespace Baballonia.ViewModels.SplitViewPane;

public partial class HomePageViewModel : ViewModelBase, IDisposable
{
    // This feels unorthodox but... i kinda like it?
    public partial class CameraControllerModel : ObservableObject
    {
        public string Name;
        public readonly CropManager CropManager = new();
        public CamViewMode CamViewMode = CamViewMode.Tracking;
        public readonly Camera Camera;
        [ObservableProperty] private bool _shouldAutostart = false;

        public CameraSettings CameraSettings;

        [ObservableProperty] private WriteableBitmap? _bitmap;
        [ObservableProperty] private bool _startButtonEnabled = true;
        [ObservableProperty] private bool _stopButtonEnabled = false;
        [ObservableProperty] private bool _hintEnabled = false;
        [ObservableProperty] private Rect _overlayRectangle;

        // this particular property is used as event indicator lmao
        [ObservableProperty] private bool _importantSettingsProperty;

        [ObservableProperty] private string _displayAddress = "";
        [ObservableProperty] private bool _flipHorizontally = false;
        [ObservableProperty] private bool _flipVertically = false;
        [ObservableProperty] private float _rotation = 0f;
        [ObservableProperty] private float _gamma = 1f;
        [ObservableProperty] private float _contrast = 1f;
        [ObservableProperty] private bool _isCropMode = false;
        [ObservableProperty] private bool _isCameraRunning = false;
        [ObservableProperty] private string _selectedCaptureMethod = "";
        [ObservableProperty] private bool _captureMethodVisible = false;
        public ObservableCollection<string> Suggestions { get; set; } = [];
        public ObservableCollection<string> CaptureMethods { get; set; } = [];

        private readonly ILocalSettingsService _localSettingsService;
        private readonly IPlatformConnector _platformConnector;
        private readonly IDeviceEnumerator _deviceEnumerator;


        public CameraControllerModel(ILocalSettingsService localSettingsService, IPlatformConnector platformConnector,
            IDeviceEnumerator deviceEnumerator,
            string name, string[] cameras,
            Camera camera, IEventBus previewEvents)
        {
            _localSettingsService = localSettingsService;
            _platformConnector = platformConnector;
            _deviceEnumerator = deviceEnumerator;

            Name = name;
            Camera = camera;
            _previewEvents = previewEvents;

            var roi = new RegionOfInterest();
            CameraSettings = new CameraSettings(camera, roi);

            Initialize(cameras);
        }

        private void Initialize(string[] cameras)
        {
            var displayAddress = _localSettingsService.ReadSetting<string>("LastOpened" + Name);
            var camSettings = _localSettingsService.ReadSetting<CameraSettings>(Name) ?? CameraSettings;
            ShouldAutostart = _localSettingsService.ReadSetting("ShouldAutostart" + Name, false);

            UpdateCameraDropDown(cameras);
            DisplayAddress = displayAddress ?? "";
            FlipHorizontally = camSettings.UseHorizontalFlip;
            FlipVertically = camSettings.UseVerticalFlip;
            Rotation = camSettings.RotationRadians;
            Gamma = camSettings.Gamma;
            Contrast = camSettings.Contrast > 0f && float.IsFinite(camSettings.Contrast)
                ? camSettings.Contrast
                : 1f;

            CropManager.SetCropZone(camSettings.Roi);
            OverlayRectangle = CropManager.CropZone.GetRect();

            CameraSettings = camSettings;
            OnCropUpdated();
        }

        partial void OnDisplayAddressChanged(string value) => UpdateCaptureMethods(value, null);

        private void UpdateCaptureMethods(string? displayAddress, string? preferred)
        {
            var address = SingleCameraSourceFactory.ResolveAddress(_deviceEnumerator, displayAddress ?? "");
            var availableCaptureFactories = _platformConnector.GetCaptureFactories()
                .Where(factory => factory.CanConnect(address)).ToArray();

            CaptureMethodVisible = availableCaptureFactories.Length >= 2;
            CaptureMethods.Clear();
            if (CaptureMethodVisible)
            {
                CaptureMethods.Add(Assets.Resources.Home_Backend_Default);
                foreach (var match in availableCaptureFactories)
                    CaptureMethods.Add(match.GetProviderName());

                if (string.IsNullOrEmpty(preferred) &&
                    displayAddress == _localSettingsService.ReadSetting<string>("LastOpened" + Name))
                    preferred = _localSettingsService.ReadSetting<string>("LastOpenedPreferredCapture" + Name);

                // Choosing the first DLL here would turn automatic routing into an explicit override.
                SelectedCaptureMethod = preferred != null && CaptureMethods.Contains(preferred)
                    ? preferred : Assets.Resources.Home_Backend_Default;
            }
            else
            {
                SelectedCaptureMethod = "";
            }
        }

        partial void OnSelectedCaptureMethodChanged(string value)
        {
            // Clearing the list during a refresh is not a change of user preference.
            if (string.IsNullOrEmpty(value)) return;
            var setting = value == Assets.Resources.Home_Backend_Default ? "Default" : value;
            var prev = _localSettingsService.ReadSetting<string>("LastOpenedPreferredCapture" + Name);
            if (prev != setting)
                _localSettingsService.SaveSetting("LastOpenedPreferredCapture" + Name, setting);
        }

        partial void OnShouldAutostartChanged(bool value)
        {
            var prev = _localSettingsService.ReadSetting("ShouldAutostart" + Name, false);
            if (prev != value)
                _localSettingsService.SaveSetting("ShouldAutostart" + Name, value);
        }

        public void UpdateCameraDropDown()
        {
            var friendlyNames = _deviceEnumerator.UpdateCameras().Keys.ToArray();
            UpdateCameraDropDown(friendlyNames);
        }

        public void UpdateCameraDropDown(string[] cameras)
        {
            var prev = DisplayAddress;
            var preferred = SelectedCaptureMethod;

            Suggestions.Clear();
            foreach (var key in cameras)
            {
                Suggestions.Add(key);
            }

            DisplayAddress = prev;
            // A hotplug may change the mapped device even if the displayed text is unchanged.
            if (!string.IsNullOrEmpty(prev)) UpdateCaptureMethods(prev, preferred);
        }


        public void OnCropUpdated()
        {
            OverlayRectangle = CropManager.CropZone.GetRect();
            Save();
        }

        private readonly IEventBus _previewEvents;
        private bool _previewActive;
        private CameraPreview? _preview;
        private WriteableBitmap? _backBuffer;

        public void SetPreviewActive(bool active)
        {
            if (_previewActive == active) return;
            _previewActive = active;
            RefreshPreviewMode();
        }

        private void RefreshPreviewMode()
        {
            var visible = _previewActive && IsCameraRunning;
            if (visible && _preview?.IsCropMode == IsCropMode) return;

            _preview?.Dispose();
            _preview = visible
                ? new CameraPreview(_previewEvents, Camera, IsCropMode, PresentPreview,
                    static show => Dispatcher.UIThread.Post(show, DispatcherPriority.Background),
                    usePlanarEyeEvents: true)
                : null;

            // Keep the displayed image for layout when scrolling back. The other
            // bitmap isn't needed until a new frame arrives.
            if (!visible)
            {
                _backBuffer?.Dispose();
                _backBuffer = null;
            }
        }

        partial void OnIsCameraRunningChanged(bool value)
        {
            RefreshPreviewMode();
            if (!value)
                ClearPreview();
        }

        public void ClearPreview()
        {
            // A newly selected camera starts before its first raw preview. A zero
            // extent tells the transformer to use the whole frame until then.
            CropManager.MaxSize = new CameraSize();
            _backBuffer?.Dispose();
            _backBuffer = null;
            var front = Bitmap;
            Bitmap = null;
            front?.Dispose();
        }

        private void PresentPreview(Mat image)
        {
            if (image.Empty()) return;
            var size = new PixelSize(image.Width, image.Height);
            var type = image.Type();
            if (type != MatType.CV_8UC1 && type != MatType.CV_8UC3 && type != MatType.CV_8UC4) return;
            if (_backBuffer == null || _backBuffer.PixelSize != size || _backBuffer.Format != PixelFormats.Bgra8888)
            {
                _backBuffer?.Dispose();
                _backBuffer = new WriteableBitmap(size, new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
            }

            // Tracking previews have already been cropped and resized for the model.
            if (IsCropMode)
            {
                CropManager.MaxSize.Height = size.Height;
                CropManager.MaxSize.Width = size.Width;
            }

            using (var buffer = _backBuffer.Lock())
            {
                // Write native Bgra8888 directly so Avalonia.Skia skips per-frame transcoding.
                using var target = Mat.FromPixelData(size.Height, size.Width, MatType.CV_8UC4, buffer.Address, buffer.RowBytes);
                if (type == MatType.CV_8UC1)
                    Cv2.CvtColor(image, target, ColorConversionCodes.GRAY2BGRA);
                else if (type == MatType.CV_8UC3)
                    Cv2.CvtColor(image, target, ColorConversionCodes.BGR2BGRA);
                else
                    image.CopyTo(target);
            }

            var previous = Bitmap;
            Bitmap = _backBuffer;
            _backBuffer = previous;
        }

        partial void OnFlipHorizontallyChanged(bool value)
        {
            Save();
        }

        partial void OnFlipVerticallyChanged(bool value)
        {
            Save();
        }

        partial void OnRotationChanged(float value)
        {
            Save();
        }

        void Save()
        {
            CameraSettings = new CameraSettings(
                Camera,
                CropManager.CropZone,
                Rotation,
                Gamma,
                false,
                FlipHorizontally,
                FlipVertically,
                Contrast
            );
            _localSettingsService.SaveSetting(Name, CameraSettings);
            ImportantSettingsProperty = !ImportantSettingsProperty;
        }

        partial void OnGammaChanged(float value)
        {
            // If the slider is close enough to 1, then we treat it as 1
            var snapped = Math.Abs(value - 1) > 0.1f ? value : 1f;
            if (snapped != value)
            {
                Gamma = snapped;
                return;
            }
            Save();
        }

        partial void OnContrastChanged(float value)
        {
            var clamped = float.IsFinite(value) ? Math.Clamp(value, 0.5f, 2f) : 1f;
            var snapped = Math.Abs(clamped - 1f) > 0.05f ? clamped : 1f;
            if (snapped != value)
            {
                Contrast = snapped;
                return;
            }
            Save();
        }

        partial void OnIsCropModeChanged(bool value)
        {
            RefreshPreviewMode();
            if (value)
            {
                CamViewMode = CamViewMode.Cropping;
            }
            else
            {
                CamViewMode = CamViewMode.Tracking;
            }
        }

        public void SelectWholeFrame()
        {
            CropManager.SelectEntireFrame(Camera);
            OnCropUpdated();
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RequestVRCalibrationCommand))]
    private bool _isChoosingEyeModel;
    public TextBlock SelectedCalibrationTextBlock;

    public bool IsRunningAsAdmin => Utils.HasAdmin;

    [ObservableProperty] private bool _isInitialized = false;
    [ObservableProperty] private CameraControllerModel _leftCamera;
    [ObservableProperty] private CameraControllerModel _rightCamera;
    [ObservableProperty] private CameraControllerModel _faceCamera;


    private readonly DropOverlayService _dropOverlayService;

    private readonly FacePipelineManager _facePipelineManager;
    private readonly IFacePipelineEventBus _facePipelineEventBus;
    private readonly EyePipelineManager _eyePipelineManager;
    private readonly IEyePipelineEventBus _eyePipelineEventBus;
    private readonly IVROverlay _vrOverlay;
    private readonly IDeviceEnumerator _deviceEnumerator;
    private readonly ILocalSettingsService _localSettings;
    private readonly ILogger<HomePageViewModel> _logger;
    private readonly IPlatformConnector _platformConnector;
    private readonly ICalibrationService? _calibrationService;

    public CalibrationRoutine.Routines RequestedVRCalibration = CalibrationRoutine.Map["BasicCalibration"];

    public HomePageViewModel(FacePipelineManager facePipelineManager,
        EyePipelineManager eyePipelineManager,
        IFacePipelineEventBus facePipelineEventBus,
        IEyePipelineEventBus eyePipelineEventBus,
        IVROverlay vrOverlay,
        IDeviceEnumerator deviceEnumerator,
        ILocalSettingsService localSettings,
        ILogger<HomePageViewModel> logger,
        DropOverlayService dropOverlayService,
        IPlatformConnector platformConnector,
        ICalibrationService? calibrationService = null)
    {
        _facePipelineManager = facePipelineManager;
        _eyePipelineManager = eyePipelineManager;
        _facePipelineEventBus = facePipelineEventBus;
        _eyePipelineEventBus = eyePipelineEventBus;
        _vrOverlay = vrOverlay;
        _deviceEnumerator = deviceEnumerator;
        _localSettings = localSettings;
        _logger = logger;
        _dropOverlayService = dropOverlayService;
        _platformConnector = platformConnector;
        _calibrationService = calibrationService;

        Initialize();
    }

    private void Initialize()
    {
        var hasRead = _localSettings.ReadSetting<bool>("EyeDataOptInRead");
        if (!hasRead)
        {
            _dropOverlayService.Show();
        }

        var cameras = _deviceEnumerator.UpdateCameras();
        var cameraNames = cameras.Keys.ToArray();

        LeftCamera = new CameraControllerModel(_localSettings, _platformConnector, _deviceEnumerator, "LeftCamera",
            cameraNames, Camera.Left, _eyePipelineEventBus);
        RightCamera = new CameraControllerModel(_localSettings, _platformConnector, _deviceEnumerator, "RightCamera",
            cameraNames, Camera.Right, _eyePipelineEventBus);
        FaceCamera = new CameraControllerModel(_localSettings, _platformConnector, _deviceEnumerator, "FaceCamera",
            cameraNames, Camera.Face, _facePipelineEventBus);

        FaceCamera.PropertyChanged += CameraControllerModel_PropertyChanged;
        LeftCamera.PropertyChanged += CameraControllerModel_PropertyChanged;
        RightCamera.PropertyChanged += CameraControllerModel_PropertyChanged;

        OnCameraModelUpdate(FaceCamera);
        OnCameraModelUpdate(LeftCamera);
        OnCameraModelUpdate(RightCamera);

        _facePipelineEventBus.Subscribe<FacePipelineEvents.ExceptionEvent>(FacePipelineExceptionHandler);
        _eyePipelineEventBus.Subscribe<EyePipelineEvents.ExceptionEvent>(EyePipelineExceptionHandler);

        IsInitialized = true;

        _ = TryStartCamerasAsync();
    }

    public void SetPreviewActive(bool face, bool left, bool right)
    {
        if (_disposed) return;
        FaceCamera.SetPreviewActive(face);
        LeftCamera.SetPreviewActive(left);
        RightCamera.SetPreviewActive(right);
    }

    private void CameraControllerModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != "ImportantSettingsProperty") return;

        if (sender is CameraControllerModel model)
            OnCameraModelUpdate(model);
    }

    private void OnCameraModelUpdate(CameraControllerModel model)
    {
        var copy = model.CameraSettings with { Roi = model.CameraSettings.Roi with { } };
        switch (model.Camera)
        {
            case Camera.Face:
                _facePipelineManager.SetTransformation(copy);
                break;
            case Camera.Left:
                _eyePipelineManager.SetLeftTransformation(copy);
                break;
            case Camera.Right:
                _eyePipelineManager.SetRightTransformation(copy);
                break;
        }
    }

    private void SetCameraRunning(CameraControllerModel model)
    {
        model.IsCameraRunning = true;
        SetButtons(model, false, true);
    }

    private async Task TryStartCamerasAsync()
    {
        if (!FaceCamera.IsCameraRunning && FaceCamera.ShouldAutostart)
            await StartCameraWithMaximization(FaceCamera, startMaximized: false);

        if (!LeftCamera.IsCameraRunning && LeftCamera.ShouldAutostart)
            await StartCameraWithMaximization(LeftCamera, startMaximized: false);

        if (!RightCamera.IsCameraRunning && RightCamera.ShouldAutostart)
            await StartCameraWithMaximization(RightCamera, startMaximized: false);
    }

    private void EyePipelineExceptionHandler(EyePipelineEvents.ExceptionEvent e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => EyePipelineExceptionHandler(e));
            return;
        }
        if (_disposed) return;
        LeftCamera.StartButtonEnabled = true;
        LeftCamera.StopButtonEnabled = false;
        LeftCamera.IsCameraRunning = false;

        RightCamera.StartButtonEnabled = true;
        RightCamera.StopButtonEnabled = false;
        RightCamera.IsCameraRunning = false;
    }

    private void FacePipelineExceptionHandler(FacePipelineEvents.ExceptionEvent e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => FacePipelineExceptionHandler(e));
            return;
        }
        if (_disposed) return;
        FaceCamera.StartButtonEnabled = true;
        FaceCamera.StopButtonEnabled = false;

        FaceCamera.IsCameraRunning = false;
    }

    [RelayCommand]
    public void StopCamera(CameraControllerModel model)
    {
        switch (model.Camera)
        {
            case Camera.Face:
                _facePipelineManager.StopCamera();
                FaceCamera.ShouldAutostart = false;
                SetButtons(FaceCamera, true, false);
                break;
            case Camera.Left:
                if (_eyePipelineManager.IsUsingSameCamera())
                {
                    _eyePipelineManager.StopAllCameras();
                    LeftCamera.IsCameraRunning = false;
                    RightCamera.IsCameraRunning = false;
                    SetButtons(LeftCamera, true, false);
                    SetButtons(RightCamera, true, false);
                    LeftCamera.ShouldAutostart = false;
                    RightCamera.ShouldAutostart = false;
                }
                else
                {
                    _eyePipelineManager.StopLeftCamera();
                    SetButtons(LeftCamera, true, false);
                    LeftCamera.ShouldAutostart = false;
                }

                break;
            case Camera.Right:
                if (_eyePipelineManager.IsUsingSameCamera())
                {
                    _eyePipelineManager.StopAllCameras();
                    LeftCamera.IsCameraRunning = false;
                    RightCamera.IsCameraRunning = false;
                    SetButtons(LeftCamera, true, false);
                    SetButtons(RightCamera, true, false);
                    LeftCamera.ShouldAutostart = false;
                    RightCamera.ShouldAutostart = false;
                }
                else
                {
                    _eyePipelineManager.StopRightCamera();
                    SetButtons(RightCamera, true, false);
                    RightCamera.ShouldAutostart = false;
                }

                break;
        }

        model.IsCameraRunning = false;
    }


    [RelayCommand]
    public async Task StartCamera(CameraControllerModel model)
    {
        await StartCameraWithMaximization(model, startMaximized: true);
    }

	private async Task StartCameraWithMaximization(CameraControllerModel model, bool startMaximized)
    {
        try
        {
            SetButtons(model, false, false);
            var address = model.DisplayAddress;
            var backend = model.SelectedCaptureMethod;
            if (!model.CaptureMethodVisible || backend == Assets.Resources.Home_Backend_Default)
                backend = "";


            var success = false;
            switch (model.Camera)
            {
                case Camera.Face:
                    success = await _facePipelineManager.TryStartIfNotRunning(address, backend);
                    FaceCamera.ShouldAutostart = true;
                    break;
                case Camera.Left:
                    success = await _eyePipelineManager.TryStartLeftIfNotRunning(address, backend);
                    LeftCamera.ShouldAutostart = true;
                    break;
                case Camera.Right:
                    success = await _eyePipelineManager.TryStartRightIfNotRunning(address, backend);
                    RightCamera.ShouldAutostart = true;
                    break;
            }

            if (success)
            {
                // Only select the entire frame if and only if
                // 1) This call originates from the UI, IE a user has requested it
                // 2) The current camera differs from the previous (IE, an existing connection was interrupted)
                var lastOpenedCameraName = _localSettings.ReadSetting<string>("LastOpened" + model.Name);
                if (startMaximized && lastOpenedCameraName != model.DisplayAddress)
                {
                    model.SelectWholeFrame();
                }

                SetCameraRunning(model);
                _localSettings.SaveSetting("LastOpened" + model.Name, model.DisplayAddress);
            }
            else
            {
                SetButtons(model, true, false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("{}", ex);
            SetButtons(model, true, false);
        }
    }

    private void SetButtons(CameraControllerModel model, bool startEnabled, bool stopEnabled)
    {
        model.StartButtonEnabled = startEnabled;
        model.StopButtonEnabled = stopEnabled;
    }


    [RelayCommand]
    private void SelectWholeFrame(CameraControllerModel model)
    {
        model.SelectWholeFrame();
    }

    private bool CanRequestVRCalibration() => !IsChoosingEyeModel;

    [RelayCommand(CanExecute = nameof(CanRequestVRCalibration))]
    private async Task RequestVRCalibration()
    {
        var routine = RequestedVRCalibration;
        var res = await Task.Run(async () =>
            {
                try
                {
                    return await _vrOverlay.EyeTrackingCalibrationRequested(routine);
                }
                catch (Exception ex)
                {
                    return (false, ex.Message);
                }
            }
        );
        if (_disposed) return;
        if (res.Item1)
        {
            SelectedCalibrationTextBlock.Foreground = new SolidColorBrush(Colors.Green);
        }
        else
        {
            SelectedCalibrationTextBlock.Foreground = new SolidColorBrush(Colors.Red);
            _logger.LogError("Calibration failed: {Status}", res.Item2);
        }

        var previousText = SelectedCalibrationTextBlock.Text;
        SelectedCalibrationTextBlock.Text = res.Item2;
        await Task.Delay(5000);
        if (_disposed) return;
        SelectedCalibrationTextBlock.Text = previousText;
        SelectedCalibrationTextBlock.Foreground = new SolidColorBrush(GetBaseHighColor());
    }

    public Color GetBaseHighColor()
    {
        var color = Colors.White;
        switch (Application.Current!.ActualThemeVariant.ToString())
        {
            case "Light":
                color = Colors.Black;
                break;
            case "Dark":
                color = Colors.White;
                break;
        }

        return color;
    }

    public void Dispose()
    {
        CleanupResources();
    }

    public void OnCropUpdated(CameraControllerModel model)
    {
        var copy = model.CameraSettings with { Roi = model.CameraSettings.Roi with { } };
        switch (model.Camera)
        {
            case Camera.Face:
                _facePipelineManager.SetTransformation(copy);
                break;
            case Camera.Left:
                _eyePipelineManager.SetLeftTransformation(copy);
                break;
            case Camera.Right:
                _eyePipelineManager.SetRightTransformation(copy);
                break;
        }
    }

    internal async Task<(bool success, string status)?> ChooseEyeModelAsync(IStorageProvider storage)
    {
        if (_disposed || IsChoosingEyeModel || RequestVRCalibrationCommand.IsRunning) return null;
        IsChoosingEyeModel = true;
        string? name = null;
        try
        {
            // The desktop picker can fail before it returns a file, for example
            // when a Linux session has no working file chooser.
            using var folder = await storage.TryGetFolderFromPathAsync(Utils.ModelsDirectory);
            if (_disposed) return null;
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select ONNX Model",
                AllowMultiple = false,
                SuggestedStartLocation = folder,
                FileTypeFilter = [new FilePickerFileType("ONNX Models") { Patterns = ["*.onnx"] }]
            });
            if (files.Count == 0) return null;
            using var file = files[0];
            if (_disposed) return null;
            name = file.Name;
            var modelPath = file.TryGetLocalPath();
            if (modelPath == null) return (false, name);
            var persistedPath = await _eyePipelineManager.SelectModelAndPersistAsync(modelPath);
            _calibrationService?.SetActiveProfileEyeModel(persistedPath);
            return (true, name);
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not select eye model {Model}", name);
            return (false, name ?? ex.Message);
        }
        finally
        {
            IsChoosingEyeModel = false;
        }
    }

    private bool _disposed = false;

    private void CleanupResources()
    {
        if (_disposed) return;
        SetPreviewActive(false, false, false);
        _disposed = true;
        FaceCamera.CamViewMode = CamViewMode.Tracking;
        LeftCamera.CamViewMode = CamViewMode.Tracking;
        RightCamera.CamViewMode = CamViewMode.Tracking;

        FaceCamera.PropertyChanged -= CameraControllerModel_PropertyChanged;
        LeftCamera.PropertyChanged -= CameraControllerModel_PropertyChanged;
        RightCamera.PropertyChanged -= CameraControllerModel_PropertyChanged;

        _facePipelineEventBus.Unsubscribe<FacePipelineEvents.ExceptionEvent>(FacePipelineExceptionHandler);
        _eyePipelineEventBus.Unsubscribe<EyePipelineEvents.ExceptionEvent>(EyePipelineExceptionHandler);

        FaceCamera.ClearPreview();
        LeftCamera.ClearPreview();
        RightCamera.ClearPreview();
    }
}
