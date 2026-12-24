using Baballonia.Contracts;
using Baballonia.SDK;
using Baballonia.Services.Inference.Platforms;
using Baballonia.Services.Inference.VideoSources;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace Baballonia.Services.Inference;

public class SingleCameraSourceFactory
{
    private readonly ILogger<SingleCameraSourceFactory> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IDeviceEnumerator _deviceEnumerator;
    private readonly IPlatformConnector _platformConnector;

    public SingleCameraSourceFactory(ILogger<SingleCameraSourceFactory> logger, ILoggerFactory loggerFactory, IDeviceEnumerator deviceEnumerator, IPlatformConnector platformConnector)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        _deviceEnumerator = deviceEnumerator;
        _platformConnector = platformConnector;
    }

    public SingleCameraSource? Create(string address, string providerName) => Create(address, providerName, address);

    private SingleCameraSource? Create(string address, string providerName, string displayName)
    {
        var candidates = _platformConnector.GetCaptureFactories()
            .Where(f => (string.IsNullOrEmpty(providerName) || f.GetProviderName() == providerName) && f.CanConnect(address));
        if (string.IsNullOrEmpty(providerName))
        {
            // Module enumeration order is unspecified. The Vive backend accepts ordinary
            // webcams too, but interprets their pixels as a packed tracker image.
            var preferred = DefaultProvider(address, displayName);
            candidates = candidates.OrderByDescending(f => f.GetProviderName() == preferred)
                .ThenBy(f => f.GetProviderName() == "Vive Facial Tracker");
        }

        var provider = candidates.FirstOrDefault();
        if (provider == null)
        {
            _logger.LogError("No compatible camera provider found for {Provider}", providerName);
            return null;
        }

        var capture = provider.Create(address);

        return new SingleCameraSource(_loggerFactory.CreateLogger<SingleCameraSource>(), capture, address);
    }

    public Task<SingleCameraSource?> CreateStart(string address) => CreateStart(address, string.Empty);

    private static string? DefaultProvider(string address, string displayName)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            return "Wireless/IP Camera";

        // Linux udev replaces spaces with underscores and appends the video node.
        var label = displayName.Replace('_', ' ');
        if (label.Contains("HTC Multimedia Camera", StringComparison.OrdinalIgnoreCase) ||
            label.Contains("Vive Facial Tracker", StringComparison.OrdinalIgnoreCase))
            return "Vive Facial Tracker";
        if (address.StartsWith("/dev/video", StringComparison.Ordinal))
            return "V4L2 Camera";
        return int.TryParse(address, out _) ? "Normal Camera" : null;
    }

    // The picker displays device names but the capture modules probe the resolved
    // DirectShow index, /dev node or serial port. Use the same snapshot for both.
    internal static string ResolveAddress(IDeviceEnumerator devices, string address)
    {
        var cameras = devices.Cameras;
        if (cameras == null) return address;
        if (cameras.TryGetValue(address, out var mapped)) return mapped;
        string? match = null;
        foreach (var pair in cameras)
        {
            if (!string.Equals(pair.Key, address, StringComparison.OrdinalIgnoreCase)) continue;
            if (match != null) return address;
            match = pair.Value;
        }
        return match ?? address;
    }

    public Task<SingleCameraSource?> CreateStart(string address, string providerName)
    {
        _deviceEnumerator.Cameras ??= _deviceEnumerator.UpdateCameras();
        var camera = ResolveAddress(_deviceEnumerator, address);
        return Task.Run<SingleCameraSource?>(async () =>
        {
            var cameraSource = Create(camera, providerName, address);
            if (cameraSource == null)
                return null;

            var opened = false;
            try
            {
                var sw = Stopwatch.StartNew();
                var timeout = TimeSpan.FromSeconds(13);
                if (!await cameraSource.StartAsync().WaitAsync(timeout).ConfigureAwait(false))
                {
                    _logger.LogError("Could not initialize camera with {Provider}", providerName);
                    return null;
                }

                var handles = cameraSource.GetFrameWaitHandles();
                while (handles.Length != 0)
                {
                    var remaining = timeout - sw.Elapsed;
                    if (remaining <= TimeSpan.Zero || !handles[0].WaitOne(remaining))
                        break;
                    using var testFrame = cameraSource.GetFrame();
                    if (testFrame == null) continue;
                    opened = true;
                    return cameraSource;
                }

                var diagnostics = cameraSource.GetDiagnostics();
                _logger.LogError("No camera data with {Provider}. Last failure: {Failure}", providerName, diagnostics.LastFailureReason);
                return null;
            }
            catch (TimeoutException)
            {
                _logger.LogError("Timed out opening camera with {Provider}", providerName);
                return null;
            }
            finally
            {
                if (!opened) cameraSource.Dispose();
            }
        });
    }
}
