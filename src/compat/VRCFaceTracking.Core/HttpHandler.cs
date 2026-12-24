using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using VRCFaceTracking.Core.Contracts;

namespace VRCFaceTracking.Core.OSC.Query.mDNS;

// Match the pinned Core API. Each binding owns its listener, so a late completion
// from the previous binding can never accept requests on the new one.
public sealed class HttpHandler(IOscTarget oscTarget, ILogger<HttpHandler> logger) : IDisposable
{
    private readonly object _gate = new();
    private HttpListener? _listener;
    private string _appName = "VRCFT";
    private bool _disposed;
    public Action OnHostInfoQueried = () => { };

    public void SetAppName(string newAppName) => _appName = newAppName;

    public void BindTo(string uri, int oscPort)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _listener?.Close();
            var listener = new HttpListener();
            _listener = listener;
            listener.Prefixes.Add(uri);
            listener.Start();
            _ = ListenAsync(listener, oscPort);
        }
    }

    private async Task ListenAsync(HttpListener listener, int oscPort)
    {
        while (listener.IsListening)
        {
            try
            {
                var context = await listener.GetContextAsync().ConfigureAwait(false);
                using var response = context.Response;
                string body;
                if (context.Request.RawUrl?.Contains("HOST_INFO") == true)
                {
                    body = new OscQueryHostInfo
                    {
                        name = _appName, oscIP = oscTarget.DestinationAddress, oscPort = oscPort
                    }.ToString();
                    OnHostInfoQueried();
                }
                else if (context.Request.Url?.LocalPath == "/")
                {
                    var root = new OscQueryRoot();
                    root.AddNode(new OscQueryNode("/avatar/change", AccessValues.WriteOnly, "s"));
                    body = root.ToString();
                }
                else
                {
                    response.StatusCode = 404;
                    continue;
                }

                var bytes = Encoding.UTF8.GetBytes(body);
                response.Headers["Pragma"] = "no-cache";
                response.ContentType = "application/json";
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException)
            {
                if (!listener.IsListening) return;
                logger.LogDebug(ex, "OSCQuery client disconnected");
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _listener?.Close();
            _listener = null;
        }
    }
}
