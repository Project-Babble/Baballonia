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

    public SingleCameraSource? Create(string address, string providerName)
    {
        var factories = _platformConnector.GetCaptureFactories();
        // Prefer the latest-frame HTTP reader to OpenCV's generic URL backend unless explicitly overridden.
        if (string.IsNullOrEmpty(providerName) && Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https")
        {
            factories = factories.OrderByDescending(f => f.GetProviderName() == "Wireless/IP Camera").ToArray();
        }

        var provider = factories.FirstOrDefault(f =>
            (string.IsNullOrEmpty(providerName) || f.GetProviderName() == providerName) && f.CanConnect(address));
        if (provider == null)
        {
            _logger.LogError("No compatible camera provider found for {Provider}", providerName);
            return null;
        }

        var capture = provider.Create(address);

        return new SingleCameraSource(_loggerFactory.CreateLogger<SingleCameraSource>(), capture, address);
    }

    public Task<SingleCameraSource?> CreateStart(string address) => CreateStart(address, string.Empty);

    public Task<SingleCameraSource?> CreateStart(string address, string providerName)
    {
        var camera = address;

        _deviceEnumerator.Cameras ??= _deviceEnumerator.UpdateCameras();
        if (_deviceEnumerator.Cameras.TryGetValue(camera, out var mappedAddress))
        {
            camera = mappedAddress;
        }

        return Task.Run<SingleCameraSource?>(async () =>
        {
            var cameraSource = Create(camera, providerName);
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
