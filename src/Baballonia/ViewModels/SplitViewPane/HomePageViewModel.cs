using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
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
using System.Diagnostics;
using System.Linq;
using System.Threading;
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

        [ObservableProperty] private string _displayAddress;
        [ObservableProperty] private bool _flipHorizontally = false;
        [ObservableProperty] private bool _flipVertically = false;
        [ObservableProperty] private float _rotation = 0f;
        [ObservableProperty] private float _gamma = 1f;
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
            Camera camera)
        {
            _localSettingsService = localSettingsService;
            _platformConnector = platformConnector;
            _deviceEnumerator = deviceEnumerator;

            Name = name;
            Camera = camera;

            var roi = new RegionOfInterest();
            CameraSettings = new CameraSettings(camera, roi);

            Initialize(cameras);
        }

        private void Initialize(string[] cameras)
        {
            var displayAddress = _localSettingsService.ReadSetting<string>("LastOpened" + Name);
            var camSettings = _localSettingsService.ReadSetting<CameraSettings>(Name) ?? CameraSettings;
            ShouldAutostart = _localSettingsService.ReadSetting("ShouldAutostart" + Name, false);
            var preferredCapture = _localSettingsService.ReadSetting<string>("LastOpenedPreferredCapture" + Name);
            if (preferredCapture == "Default") preferredCapture = Assets.Resources.Home_Backend_Default;

            UpdateCameraDropDown(cameras);
            DisplayAddress = displayAddress;
            FlipHorizontally = camSettings.UseHorizontalFlip;
            FlipVertically = camSettings.UseVerticalFlip;
            Rotation = camSettings.RotationRadians;
            Gamma = camSettings.Gamma;
            SelectedCaptureMethod = preferredCapture;


            CropManager.SetCropZone(camSettings.Roi);
            OverlayRectangle = CropManager.CropZone.GetRect();

            CameraSettings = camSettings;
            OnCropUpdated();
        }

        partial void OnDisplayAddressChanged(string value)
        {
            // "it looks like shit" be damned, i've seen *way* too many instances of people needing to force
            // a capture backend and this stupid visual preference garbage is getting in the way of it.
            // we're going to get more support tickets from people who can't find this when they're on linux or
            // using vive face trackers.
            // if you think it looks bad, suck it, make it look better yourself, it has to be here,
            // the NEED take precedent over visual preferences.
            //var advancedEnabled = _localSettingsService.ReadSetting<bool>("AppSettings_AdvancedOptions");
            var advancedEnabled = true;
            var availableCaptureFactories = _platformConnector.GetCaptureFactories()
                .Where(factory => factory.CanConnect(value)).ToArray();

            var shouldShow = advancedEnabled && availableCaptureFactories.Length >= 2;
            CaptureMethodVisible = shouldShow;

            CaptureMethods.Clear();
            // IF YOU'RE TRYING TO ENABLE A SPECIFIC BACKEND FOR A CAPTURE, DO NOT TOUCH THIS!
            // THIS IS NOT WHERE YOU FORCE A BACKEND
            // OVERRIDE THE CANCAPTURE() METHOD INSIDE THE CAPTURE'S CAPTURE FACTORY
            if (shouldShow)
            {
                CaptureMethods.Add(Assets.Resources.Home_Backend_Default);
                foreach (var match in availableCaptureFactories)
                    CaptureMethods.Add(match.GetProviderName());

                SelectedCaptureMethod = availableCaptureFactories.First().GetProviderName();
            }
            else
            {
                SelectedCaptureMethod = "";
            }
        }

        partial void OnSelectedCaptureMethodChanged(string value)
        {
            var prev = _localSettingsService.ReadSetting<string>("LastOpenedPreferredCapture" + Name);
            if (prev != value)
                _localSettingsService.SaveSetting("LastOpenedPreferredCapture" + Name,
                    value == Assets.Resources.Home_Backend_Default ? "Default" : value);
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

            Suggestions.Clear();
            foreach (var key in cameras)
            {
                Suggestions.Add(key);
            }

            DisplayAddress = prev;
        }


        public void OnCropUpdated()
        {
            OverlayRectangle = CropManager.CropZone.GetRect();
            Save();
        }

        private enum PreviewMode { Hidden, Crop, Tracking }

        // Only the UI thread changes the mode. Inference reads this one snapshot instead of
        // touching the view model's bound properties or waiting for the dispatcher.
        private volatile PreviewMode _previewMode;
        private bool _previewActive;
        private long _lastPreviewTick;
        private WriteableBitmap? _backBuffer;
        private sealed record PreviewFrame(Mat Image, PreviewMode Mode);
        private PreviewFrame? _pendingPreview;

        public void SetPreviewActive(bool active)
        {
            _previewActive = active;
            RefreshPreviewMode();
        }

        private void RefreshPreviewMode()
        {
            _previewMode = !_previewActive || !IsCameraRunning
                ? PreviewMode.Hidden
                : IsCropMode ? PreviewMode.Crop : PreviewMode.Tracking;
        }

        partial void OnIsCameraRunningChanged(bool value)
        {
            RefreshPreviewMode();
            if (!value)
                ClearPreview();
        }

        public void ClearPreview()
        {
            Interlocked.Exchange(ref _pendingPreview, null)?.Image.Dispose();
            _backBuffer?.Dispose();
            _backBuffer = null;
            var front = Bitmap;
            Bitmap = null;
            front?.Dispose();
        }

        public void FaceNewImageUpdateEventHandler(FacePipelineEvents.NewFrameEvent e) =>
            QueuePreview(e.image, PreviewMode.Crop);

        public void FaceNewTransformedUpdateEventHandler(FacePipelineEvents.NewTransformedFrameEvent e) =>
            QueuePreview(e.image, PreviewMode.Tracking);

        public void EyeNewImageUpdateEventHandler(EyePipelineEvents.NewFrameEvent e) =>
            QueuePreview(e.image, PreviewMode.Crop);

        public void EyeNewTransformedUpdateEventHandler(EyePipelineEvents.NewTransformedFrameEvent e) =>
            QueuePreview(e.image, PreviewMode.Tracking);

        private void QueuePreview(Mat image, PreviewMode mode)
        {
            if (mode != _previewMode)
                return;

            // Limit only preview copies to 30 Hz. The pipeline disposes its Mat when this
            // synchronous event returns, so copy just the requested camera now.
            var now = Stopwatch.GetTimestamp();
            if (now - _lastPreviewTick < Stopwatch.Frequency / 30 || image.Empty())
                return;
            _lastPreviewTick = now;

            Mat copy;
            if (Camera == Camera.Face)
            {
                copy = image.Clone();
            }
            else if (image.Channels() == 2)
            {
                copy = new Mat();
                Cv2.ExtractChannel(image, copy, Camera == Camera.Left ? 0 : 1);
            }
            else
            {
                var width = image.Width / 2;
                if (width == 0) return;
                var x = Camera == Camera.Left ? 0 : width;
                using var half = new Mat(image, new OpenCvSharp.Rect(x, 0, width, image.Height));
                copy = half.Clone();
            }

            // A nonempty slot already has a callback queued. Replace its frame rather than
            // accumulating stale previews if the UI thread is busy.
            var previous = Interlocked.Exchange(ref _pendingPreview, new PreviewFrame(copy, mode));
            if (previous == null)
                Dispatcher.UIThread.Post(PresentPreview, DispatcherPriority.Background);
            else
                previous.Image.Dispose();
        }

        private void PresentPreview()
        {
            var pending = Interlocked.Exchange(ref _pendingPreview, null);
            if (pending == null) return;
            using var image = pending.Image;
            if (_previewMode != pending.Mode) return;

            var size = new PixelSize(image.Width, image.Height);
            var type = image.Type();
            if (type != MatType.CV_8UC1 && type != MatType.CV_8UC3) return;
            var format = type == MatType.CV_8UC3 ? PixelFormats.Bgr24 : PixelFormats.Gray8;
            if (_backBuffer == null || _backBuffer.PixelSize != size || _backBuffer.Format != format)
            {
                _backBuffer?.Dispose();
                _backBuffer = new WriteableBitmap(size, new Vector(96, 96), format, AlphaFormat.Opaque);
            }

            CropManager.MaxSize.Height = size.Height;
            CropManager.MaxSize.Width = size.Width;

            using (var buffer = _backBuffer.Lock())
            {
                // Framebuffer rows may be padded even if the camera snapshot is contiguous.
                using var target = Mat.FromPixelData(size.Height, size.Width, type, buffer.Address, buffer.RowBytes);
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
                FlipVertically
            );
            _localSettingsService.SaveSetting(Name, CameraSettings);
            ImportantSettingsProperty = !ImportantSettingsProperty;
        }

        partial void OnGammaChanged(float value)
        {
            // If the slider is close enough to 1, then we treat it as 1
            Gamma = Math.Abs(value - 1) > 0.1f ? value : 1f;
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

    // Necessary evil to store some globals that don't really have place to go :( _sob_
    private static bool _hasPerformedFirstTimeSetup = false;

    private int _messagesRecvd;
    [ObservableProperty] private string _messagesInPerSecCount;

    private int _messagesSent;
    [ObservableProperty] private string _messagesOutPerSecCount;

    [ObservableProperty] private bool _shouldEnableEyeCalibration;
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
        IPlatformConnector platformConnector)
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

        _localSettings.Load(this);

        MessagesInPerSecCount = "0";
        MessagesOutPerSecCount = "0";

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
            cameraNames, Camera.Left);
        RightCamera = new CameraControllerModel(_localSettings, _platformConnector, _deviceEnumerator, "RightCamera",
            cameraNames, Camera.Right);
        FaceCamera = new CameraControllerModel(_localSettings, _platformConnector, _deviceEnumerator, "FaceCamera",
            cameraNames, Camera.Face);

        FaceCamera.PropertyChanged += CameraControllerModel_PropertyChanged;
        LeftCamera.PropertyChanged += CameraControllerModel_PropertyChanged;
        RightCamera.PropertyChanged += CameraControllerModel_PropertyChanged;

        OnCameraModelUpdate(FaceCamera);
        OnCameraModelUpdate(LeftCamera);
        OnCameraModelUpdate(RightCamera);

        _facePipelineEventBus.Subscribe<FacePipelineEvents.NewFrameEvent>(FaceCamera.FaceNewImageUpdateEventHandler);
        _facePipelineEventBus.Subscribe<FacePipelineEvents.NewTransformedFrameEvent>(FaceCamera
            .FaceNewTransformedUpdateEventHandler);

        _eyePipelineEventBus.Subscribe<EyePipelineEvents.NewFrameEvent>(LeftCamera.EyeNewImageUpdateEventHandler);
        _eyePipelineEventBus.Subscribe<EyePipelineEvents.NewTransformedFrameEvent>(LeftCamera
            .EyeNewTransformedUpdateEventHandler);

        _eyePipelineEventBus.Subscribe<EyePipelineEvents.NewFrameEvent>(RightCamera.EyeNewImageUpdateEventHandler);
        _eyePipelineEventBus.Subscribe<EyePipelineEvents.NewTransformedFrameEvent>(RightCamera
            .EyeNewTransformedUpdateEventHandler);

        _facePipelineEventBus.Subscribe<FacePipelineEvents.ExceptionEvent>(FacePipelineExceptionHandler);
        _eyePipelineEventBus.Subscribe<EyePipelineEvents.ExceptionEvent>(EyePipelineExceptionHandler);

        IsInitialized = true;

        _ = TryStartCamerasAsync();
    }

    public void SetPreviewActive(bool active)
    {
        if (_disposed) return;
        FaceCamera.SetPreviewActive(active);
        LeftCamera.SetPreviewActive(active);
        RightCamera.SetPreviewActive(active);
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
        LeftCamera.StartButtonEnabled = true;
        LeftCamera.StopButtonEnabled = false;
        LeftCamera.IsCameraRunning = false;

        RightCamera.StartButtonEnabled = true;
        RightCamera.StopButtonEnabled = false;
        RightCamera.IsCameraRunning = false;
    }

    private void FacePipelineExceptionHandler(FacePipelineEvents.ExceptionEvent e)
    {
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

    [RelayCommand]
    private async Task RequestVRCalibration()
    {
        var res = await Task.Run(async () =>
            {
                try
                {
                    return await _vrOverlay.EyeTrackingCalibrationRequested(RequestedVRCalibration);
                }
                catch (Exception ex)
                {
                    return (false, ex.Message);
                }
            }
        );
        if (res.Item1)
        {
            SelectedCalibrationTextBlock.Foreground = new SolidColorBrush(Colors.Green);
        }
        else
        {
            SelectedCalibrationTextBlock.Foreground = new SolidColorBrush(Colors.Red);
            _logger.LogError(res.Item2);
        }

        var previousText = SelectedCalibrationTextBlock.Text;
        SelectedCalibrationTextBlock.Text = res.Item2;
        await Task.Delay(5000);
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

    [RelayCommand]
    public async Task ReloadEyeInference()
    {
        await _eyePipelineManager.LoadInferenceAsync();
    }

    private bool _disposed = false;

    private void CleanupResources()
    {
        if (_disposed) return;
        SetPreviewActive(false);
        _disposed = true;
        FaceCamera.CamViewMode = CamViewMode.Tracking;
        LeftCamera.CamViewMode = CamViewMode.Tracking;
        RightCamera.CamViewMode = CamViewMode.Tracking;

        _facePipelineEventBus.Unsubscribe<FacePipelineEvents.NewFrameEvent>(FaceCamera.FaceNewImageUpdateEventHandler);
        _facePipelineEventBus.Unsubscribe<FacePipelineEvents.NewTransformedFrameEvent>(FaceCamera
            .FaceNewTransformedUpdateEventHandler);

        _eyePipelineEventBus.Unsubscribe<EyePipelineEvents.NewFrameEvent>(LeftCamera.EyeNewImageUpdateEventHandler);
        _eyePipelineEventBus.Unsubscribe<EyePipelineEvents.NewTransformedFrameEvent>(LeftCamera
            .EyeNewTransformedUpdateEventHandler);

        _eyePipelineEventBus.Unsubscribe<EyePipelineEvents.NewFrameEvent>(RightCamera.EyeNewImageUpdateEventHandler);
        _eyePipelineEventBus.Unsubscribe<EyePipelineEvents.NewTransformedFrameEvent>(RightCamera
            .EyeNewTransformedUpdateEventHandler);

        _facePipelineEventBus.Unsubscribe<FacePipelineEvents.ExceptionEvent>(FacePipelineExceptionHandler);
        _eyePipelineEventBus.Unsubscribe<EyePipelineEvents.ExceptionEvent>(EyePipelineExceptionHandler);

        FaceCamera.ClearPreview();
        LeftCamera.ClearPreview();
        RightCamera.ClearPreview();
    }
}
