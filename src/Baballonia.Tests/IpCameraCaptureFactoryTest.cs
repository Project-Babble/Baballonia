using Baballonia.IPCameraCapture;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests;

[TestClass]
[TestSubject(typeof(IpCameraCaptureFactory))]
public class IpCameraCaptureFactoryTest
{

    [TestMethod]
    public void CanConnectShouldFail()
    {
        LoggerFactory loggerFactory = new LoggerFactory();
        IpCameraCaptureFactory factory = new(loggerFactory);
        var val = factory.CanConnect("OBS Virtual Camera");

        Assert.IsFalse(val);
    }

    [TestMethod]
    [DataRow("http://192.168.1.50")]
    [DataRow("http://192.168.1.50:81/stream")]
    [DataRow("HTTP://openiristracker.local/")]
    [DataRow("  http://127.0.0.1:8080/mjpeg  ")]
    [DataRow("https://192.168.1.50/stream")]
    public void CanConnectAcceptsValidHttpAndHttpsAddresses(string address)
    {
        using var loggerFactory = new LoggerFactory();
        IpCameraCaptureFactory factory = new(loggerFactory);

        Assert.IsTrue(factory.CanConnect(address));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("http://")]
    [DataRow("COM3")]
    [DataRow("/dev/video0")]
    [DataRow("rtsp://192.168.1.50/stream")]
    [DataRow("file:///C:/camera.mp4")]
    public void CanConnectRejectsNonHttpOrMalformedAddresses(string address)
    {
        using var loggerFactory = new LoggerFactory();
        IpCameraCaptureFactory factory = new(loggerFactory);

        Assert.IsFalse(factory.CanConnect(address));
    }

    [TestMethod]
    public void CreateTrimsAddressAndReturnsIpCameraCapture()
    {
        using var loggerFactory = new LoggerFactory();
        IpCameraCaptureFactory factory = new(loggerFactory);

        using var capture = factory.Create("  http://127.0.0.1:8080/stream  ");
        Assert.IsInstanceOfType<IpCameraCapture>(capture);
        Assert.AreEqual("http://127.0.0.1:8080/stream", capture.Source);
    }

}
