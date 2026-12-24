using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using VRCFaceTracking.Core.Contracts;
using VRCFaceTracking.Core.OSC.Query.mDNS;

namespace Baballonia.Tests.Services;

[TestClass]
public class OscQueryLifetimeTests
{
    [TestMethod]
    public async Task BundledListenerCanBeReboundAndStoppedWithAcceptPending()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        var target = Mock.Of<IOscTarget>(t => t.DestinationAddress == "127.0.0.1");
        using var listener = new HttpHandler(target, NullLogger<HttpHandler>.Instance);
        listener.SetAppName("Baballonia");
        foreach (var port in new[] { 9001, 9011 })
        {
            listener.BindTo(url, port);
            using var info = JsonDocument.Parse(await http.GetStringAsync(url + "?HOST_INFO"));
            Assert.AreEqual(port, info.RootElement.GetProperty("OSC_PORT").GetInt32());
            Assert.AreEqual("Baballonia", info.RootElement.GetProperty("NAME").GetString());
            StringAssert.Contains(await http.GetStringAsync(url), "/avatar/change");
        }
        listener.Dispose();
        using var next = new HttpListener();
        next.Prefixes.Add(url);
        next.Start();
    }
}
