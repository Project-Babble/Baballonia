using System;
using Baballonia.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Valve.VR;

namespace Baballonia.Tests.Services;

[TestClass]
public class OpenVRServiceTests
{
    private sealed class TestRuntime : OpenVRService.Runtime
    {
        public EVRInitError InitError;
        public EVRApplicationError RegisterError;
        public int Sessions, Shutdowns, Registrations;
        public bool ThrowOnRead;
        private bool _enabled;

        internal override EVRInitError Init()
        {
            Assert.AreEqual(Sessions, Shutdowns);
            if (InitError == EVRInitError.None) Sessions++;
            return InitError;
        }

        internal override void Shutdown() => Shutdowns++;

        internal override EVRApplicationError Register()
        {
            Assert.AreEqual(Shutdowns + 1, Sessions);
            Registrations++;
            return RegisterError;
        }

        internal override EVRApplicationError SetAutoLaunch(bool value)
        {
            Assert.AreEqual(Shutdowns + 1, Sessions);
            _enabled = value;
            return EVRApplicationError.None;
        }

        internal override bool GetAutoLaunch()
        {
            Assert.AreEqual(Shutdowns + 1, Sessions);
            if (ThrowOnRead) throw new InvalidOperationException("Simulated client error");
            return _enabled;
        }
    }

    [TestMethod]
    public void FirstWriteRegistersInSameSessionAndLaterReadsReconnect()
    {
        var runtime = new TestRuntime();
        var service = new OpenVRService(NullLogger<OpenVRService>.Instance, runtime);
        Assert.IsFalse(service.SteamvrAutoStart);
        Assert.AreEqual(0, runtime.Sessions);
        service.SteamvrAutoStart = true;
        Assert.AreEqual(1, runtime.Shutdowns);
        service.CheckIfReadyIfIsnt();
        Assert.IsTrue(service.SteamvrAutoStart);
        Assert.AreEqual(2, runtime.Shutdowns);
        Assert.AreEqual(1, runtime.Registrations);
    }

    [TestMethod]
    public void OnlySuccessfulInitializationsNeedShutdownEvenWhenRegistrationOrReadFails()
    {
        var runtime = new TestRuntime { InitError = EVRInitError.Init_NoServerForBackgroundApp };
        var service = new OpenVRService(NullLogger<OpenVRService>.Instance, runtime);
        Assert.IsFalse(service.AutoStart());
        Assert.AreEqual(0, runtime.Shutdowns);
        runtime.InitError = EVRInitError.None;
        runtime.RegisterError = EVRApplicationError.InvalidManifest;
        Assert.IsFalse(service.AutoStart());
        Assert.AreEqual(1, runtime.Shutdowns);
        runtime.RegisterError = EVRApplicationError.None;
        Assert.IsTrue(service.AutoStart());
        Assert.AreEqual(2, runtime.Shutdowns);
        runtime.ThrowOnRead = true;
        Assert.ThrowsExactly<InvalidOperationException>(() => { _ = service.SteamvrAutoStart; });
        Assert.AreEqual(3, runtime.Shutdowns);
    }
}
