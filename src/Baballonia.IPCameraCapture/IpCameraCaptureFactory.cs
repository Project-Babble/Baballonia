using Baballonia.SDK;
using Microsoft.Extensions.Logging;

namespace Baballonia.IPCameraCapture;

public class IpCameraCaptureFactory(ILoggerFactory loggerFactory) : ICaptureFactory
{
    public Capture Create(string address)
    {
        return new IpCameraCapture(address.Trim(), loggerFactory.CreateLogger<IpCameraCapture>());
    }

    public bool CanConnect(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return false;

        var trimmed = address.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
               !string.IsNullOrWhiteSpace(uri.Host);
    }

    public string GetProviderName() => "Wireless/IP Camera";
}
