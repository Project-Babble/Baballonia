using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.Assets;
using Baballonia.Contracts;
using Baballonia.Models;
using Baballonia.Services;
using System.Collections.Concurrent;
using Baballonia.ViewModels.SplitViewPane;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OscCore;

namespace Baballonia.Tests.Services;

[TestClass]
[DoNotParallelize]
public class ExternalModuleTests
{
    private readonly Settings _settings = new();
    private string _directory = null!;
    private string Config => Path.Combine(_directory, "BabbleConfig.json");
    private const string Module = """{"Host":"127.0.0.1","Port":12345,"IsEyeSupported":true,"IsFaceSupported":false,"Vendor":{"Extra":42}}""";

    [TestInitialize]
    public void Setup() => _directory = Directory.CreateTempSubdirectory("babble-route-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, true);

    private OscTarget Target(int output = 9000, int input = 9001) =>
        new(_settings) { DestinationAddress = "127.0.0.1", InPort = input, OutPort = output };

    [TestMethod]
    public void PortRepairIsExplicitAndPreservesCustomSettings()
    {
        File.WriteAllText(Config, Module);
        var target = Target();
        using var sender = new VrcftModuleSendService(NullLogger<OscSendService>.Instance, target);
        using var service = new ExternalModuleInitializer(_settings, target, sender, _directory);
        var vm = new VrcViewModel(_settings, new UnsupportedNativeVrcftService(), target, service);
        Assert.AreEqual(Module, File.ReadAllText(Config));
        Assert.AreEqual(Resources.Firmware_Mode_Eyes, vm.SelectedModuleMode);
        Assert.AreEqual(9000, target.OutPort);
        Assert.IsTrue(vm.CanMatchPort);
        vm.MatchPortCommand.Execute(null);
        Assert.AreEqual(12345, target.OutPort);
        Assert.AreEqual(9001, target.InPort);
        Assert.IsFalse(vm.CanMatchPort);
        vm.SelectedModuleMode = Resources.Firmware_Mode_Face;
        var json = JsonNode.Parse(File.ReadAllText(Config))!;
        Assert.IsFalse(json["IsEyeSupported"]!.GetValue<bool>());
        Assert.IsTrue(json["IsFaceSupported"]!.GetValue<bool>());
        Assert.AreEqual(42, json["Vendor"]!["Extra"]!.GetValue<int>());
    }

    [TestMethod]
    public void MissingMalformedAndDuplicateModuleFilesAreNeverOverwritten()
    {
        var target = Target();
        using var sender = new VrcftModuleSendService(NullLogger<OscSendService>.Instance, target);
        using var service = new ExternalModuleInitializer(_settings, target, sender, _directory);
        var vm = new VrcViewModel(_settings, new UnsupportedNativeVrcftService(), target, service);
        Assert.IsFalse(vm.VrcftDetected);
        foreach (var data in new[] { "", "{", "{}", Module.Replace("12345", "70000") })
        {
            File.WriteAllText(Config, data);
            vm.RefreshRouteCommand.Execute(null);
            Assert.IsFalse(vm.VrcftDetected);
            Assert.AreEqual(data, File.ReadAllText(Config));
        }
        File.WriteAllText(Config, Module);
        var extra = Directory.CreateDirectory(Path.Combine(_directory, "old"));
        File.WriteAllText(Path.Combine(extra.FullName, "BabbleConfig.json"), Module);
        vm.RefreshRouteCommand.Execute(null);
        Assert.IsFalse(vm.VrcftDetected);
        Assert.AreEqual(Resources.RouteDuplicate, vm.RouteStatus);
    }

    [TestMethod]
    public void MatchingCannotHijackRemoteOrConflictingRoutes()
    {
        File.WriteAllText(Config, Module);
        var target = Target();
        target.DestinationAddress = "192.0.2.1";
        using var sender = new VrcftModuleSendService(NullLogger<OscSendService>.Instance, target);
        using var service = new ExternalModuleInitializer(_settings, target, sender, _directory);
        var vm = new VrcViewModel(_settings, new UnsupportedNativeVrcftService(), target, service);
        vm.MatchPortCommand.Execute(null);
        Assert.AreEqual(9000, target.OutPort);
        target.DestinationAddress = "127.0.0.1";
        target.InPort = 12345;
        vm.MatchPortCommand.Execute(null);
        Assert.IsFalse(vm.CanMatchPort);
        Assert.AreEqual(9000, target.OutPort);
        target.InPort = 9001;
        vm.SelectedModuleMode = Resources.Firmware_Mode_None;
        vm.MatchPortCommand.Execute(null);
        Assert.AreEqual(9000, target.OutPort);
    }

    private static UdpClient Bind() => new(new IPEndPoint(IPAddress.Loopback, 0));
    private static int Port(UdpClient socket) => ((IPEndPoint)socket.Client.LocalEndPoint!).Port;

    [TestMethod]
    public async Task SenderUsesTheConfiguredPortAndRecoversAfterInvalidEdits()
    {
        using var first = Bind();
        using var second = Bind();
        var target = Target(Port(first));
        using var sender = new VrcftModuleSendService(NullLogger<OscSendService>.Instance, target);
        var msg = new OscMessage("/jawOpen", 0.42f);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sender.Send(msg, timeout.Token);
        CollectionAssert.AreEqual(msg.ToByteArray(), (await first.ReceiveAsync(timeout.Token)).Buffer);
        target.OutPort = 70000;
        await sender.Send(msg, timeout.Token);
        target.OutPort = Port(second);
        await sender.Send(new[] { msg }, timeout.Token);
        CollectionAssert.AreEqual(msg.ToByteArray(), (await second.ReceiveAsync(timeout.Token)).Buffer);
        Assert.AreEqual(0, first.Available);
    }

    [TestMethod]
    public async Task ReceiverStartsWithPreloadedSettingsAndRebindsAfterBusyPort()
    {
        using var initial = Bind();
        using var busy = Bind();
        var target = Target(input: Port(initial));
        initial.Dispose();
        using var listener = new OscRecvService(NullLogger<OscRecvService>.Instance, target, _settings);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var client = Bind();
        int received = 0;
        listener.OnMessageReceived += _ => Interlocked.Increment(ref received);
        async Task VerifyPort()
        {
            var before = Volatile.Read(ref received);
            var bytes = new OscMessage("/test", 0.25f).ToByteArray();
            while (Volatile.Read(ref received) == before)
            {
                await client.SendAsync(bytes, new IPEndPoint(IPAddress.Loopback, target.InPort), timeout.Token);
                await Task.Delay(30, timeout.Token);
            }
        }
        await listener.StartAsync(timeout.Token);
        try
        {
            await VerifyPort();
            target.InPort = 99999;
            target.InPort = Port(busy);
            await Task.Delay(150, timeout.Token);
            busy.Dispose();
            await VerifyPort();
        }
        finally { await listener.StopAsync(timeout.Token); }
        using var released = new UdpClient(new IPEndPoint(IPAddress.Loopback, target.InPort));
    }

    [TestMethod]
    public async Task ExternalModuleAnnouncesSelectedModeWithoutCameraFramesAndRepeatsForLateStart()
    {
        using var receiver = Bind();
        var port = Port(receiver);
        var target = Target(port);
        File.WriteAllText(Config, Module.Replace("12345", port.ToString()));
        using var sender = new VrcftModuleSendService(NullLogger<OscSendService>.Instance, target);
        using var service = new ExternalModuleInitializer(_settings, target, sender, _directory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await service.StartAsync(timeout.Token);
        try
        {
            var eyes = "/vrcft/initialize\0\0\0,TF\0"u8.ToArray();
            CollectionAssert.AreEqual(eyes, (await receiver.ReceiveAsync(timeout.Token)).Buffer);
            CollectionAssert.AreEqual(eyes, (await receiver.ReceiveAsync(timeout.Token)).Buffer);
            var vm = new VrcViewModel(_settings, new UnsupportedNativeVrcftService(), target, service);
            vm.SelectedModuleMode = Resources.Firmware_Mode_Face;
            CollectionAssert.AreEqual("/vrcft/initialize\0\0\0,FT\0"u8.ToArray(),
                (await receiver.ReceiveAsync(timeout.Token)).Buffer);
        }
        finally { await service.StopAsync(timeout.Token); }
    }

    [TestMethod]
    public void ConfiglessModulePersistsClaimsWithoutCreatingLegacyConfig()
    {
        File.WriteAllText(Path.Combine(_directory, "VRCFaceTracking.Baballonia.dll"), "");
        var target = Target();
        using var sender = new VrcftModuleSendService(NullLogger<OscSendService>.Instance, target);
        using var service = new ExternalModuleInitializer(_settings, target, sender, _directory);
        var vm = new VrcViewModel(_settings, new UnsupportedNativeVrcftService(), target, service);
        Assert.IsTrue(vm.VrcftDetected);
        vm.SelectedModuleMode = Resources.Firmware_Mode_Both;
        using var next = new ExternalModuleInitializer(_settings, target, sender, _directory);
        var saved = next.Refresh(out _);
        Assert.IsNotNull(saved);
        Assert.IsTrue(saved.IsEyeSupported && saved.IsFaceSupported);
        Assert.AreEqual(8888, saved.Port);
        Assert.IsFalse(File.Exists(Config));
    }

    private sealed class Settings : ILocalSettingsService
    {
        private readonly ConcurrentDictionary<string, object?> _store = new();
        public T ReadSetting<T>(string key, T? defaultValue = default, bool forceLocal = false)
            => _store.TryGetValue(key, out var value) && value is T result ? result : defaultValue!;
        public void SaveSetting<T>(string key, T value, bool forceLocal = false) => _store[key] = value;
        public void Save(object target) { }
        public void Load(object target) { }
        public void ForceSave() { }
    }
}
