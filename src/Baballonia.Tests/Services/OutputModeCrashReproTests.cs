using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.Contracts;
using Baballonia.Desktop.Calibration;
using Baballonia.Models;
using Baballonia.NativeVrcft;
using Baballonia.Services;
using Baballonia.Services.Calibration;
using Baballonia.Services.Inference;
using Baballonia.ViewModels.SplitViewPane;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using OscCore;
using VRCFaceTracking;
using VRCFaceTracking.Core.Contracts;
using VRCFaceTracking.Core.Models.ParameterDefinition;
using VRCFaceTracking.Core.Params.Data;

namespace Baballonia.Tests.Services;

[TestClass]
public class OutputModeCrashReproTests
{
    private sealed class ImmediateDispatcher : IDispatcherService
    {
        public void Run(Action action) => action();
    }

    private sealed class FakeAvatarInfo : IAvatarInfo
    {
        public string Id => "avtr_test";
        public string Name => "TestAvatar";
        public bool FullFaceTracking => false;
        public IParameterDefinition[] Parameters => [];
    }

    private sealed class FakeParamDef(string address, Type type) : IParameterDefinition
    {
        public string Name => address;
        public string Address => address;
        public Type Type => type;
    }

    [TestMethod]
    public async Task SwitchBetweenAllOutputModesWithLiveFramesAndNativeVrcftDoesNotCrash()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bab_mode_repro_" + Guid.NewGuid().ToString("N"));
        var modulesDir = Path.Combine(dir, "CustomLibs");
        Directory.CreateDirectory(modulesDir);
        File.WriteAllText(Path.Combine(modulesDir, "BabbleConfig.json"),
            """{"Host":"127.0.0.1","Port":8888,"IsEyeSupported":true,"IsFaceSupported":true}""");

        try
        {
            var settingsFile = Path.Combine(dir, "LocalSettings.json");
            var options = Options.Create(new LocalSettingsOptions { LocalSettingsFile = settingsFile });
            using var settings = new LocalSettingsService(options, NullLogger<LocalSettingsService>.Instance);
            var oscTarget = new OscTarget(settings);
            using var moduleSend = new VrcftModuleSendService(NullLogger<OscSendService>.Instance, oscTarget);
            using var dfrSend = new DfrSendService(NullLogger<OscSendService>.Instance, oscTarget);
            using var vrcSend = new VrchatSendService(NullLogger<OscSendService>.Instance, oscTarget);
            var nativeVrcft = new NativeVrcftService(
                NullLogger<NativeVrcftService>.Instance,
                NullLoggerFactory.Instance,
                settings,
                new ImmediateDispatcher());
            using var extInit = new ExternalModuleInitializer(settings, oscTarget, moduleSend, modulesDir);
            using var cal = new CalibrationService(settings, null, Path.Combine(dir, "Profiles"));

            // Start NativeVrcft directly, populate avatar params, send frames, stop, restart!
            await nativeVrcft.StartAsync();
            var paramDefs = new IParameterDefinition[]
            {
                new FakeParamDef("/avatar/parameters/v2/CheekPuffLeft", typeof(float)),
                new FakeParamDef("/avatar/parameters/v2/JawOpen", typeof(float)),
                new FakeParamDef("/avatar/parameters/v2/EyeLeftX", typeof(float)),
                new FakeParamDef("/avatar/parameters/v2/JawOpen1", typeof(bool)),
                new FakeParamDef("/avatar/parameters/v2/JawOpen2", typeof(bool)),
                new FakeParamDef("/avatar/parameters/v2/JawOpen4", typeof(bool)),
                new FakeParamDef("/avatar/parameters/v2/JawOpenNegative", typeof(bool)),
            };
            var avatar = new FakeAvatarInfo();
            foreach (var p in UnifiedTracking.AllParameters)
                p.ResetParam(paramDefs, avatar);

            var indexed = (IIndexedNativeVrcftService)nativeVrcft;
            for (int f = 0; f < 50; f++)
            {
                for (int i = 0; i < 6; i++) indexed.SetEyeExpression(i, (f % 10) * 0.1f);
                for (int i = 0; i < 45; i++) indexed.SetFaceExpression(i, (f % 10) * 0.1f);
                await nativeVrcft.FlushAsync(CancellationToken.None);
            }

            // Send a real OSC packet to port 9001 to test OscRecvService + fti_osc.parse_osc + DisposeAfterDispatch
            using (var udp = new UdpClient())
            {
                var pkt = new OscMessage("/avatar/change", "avtr_12345678").ToByteArray();
                await udp.SendAsync(pkt, pkt.Length, new IPEndPoint(IPAddress.Loopback, 9001));
            }
            await Task.Delay(150);

            await nativeVrcft.StopAsync();

            // Exercise VrcViewModel across all output modes, including transient null selection
            var vm = new VrcViewModel(settings, nativeVrcft, oscTarget, extInit);
            vm.SelectedOutputMode = null;
            Assert.IsFalse(vm.IsOtherAppsSelected);
            Assert.IsFalse(vm.IsBundledVrcftSelected);
            Assert.IsFalse(vm.IsVrchatNativeSelected);

            foreach (var mode in new[] { OutputMode.BundledVrcft, OutputMode.OtherApps, OutputMode.VrchatNative, OutputMode.OtherApps })
            {
                vm.SelectedOutputMode = vm.OutputModes.First(o => o.Mode == mode);
                Assert.AreEqual(mode, OutputModeSettings.Read(settings));
            }

            // Test ExternalModuleInitializer run loop under OtherApps
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            try
            {
                await extInit.StartAsync(cts.Token);
                await Task.Delay(250);
                await extInit.StopAsync(CancellationToken.None);
            }
            catch (OperationCanceledException) { }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public void AutoCalibrationPreservesManuallyRaisedMinimumsWhenSwitchingToProfile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bab_autocal_floor_" + Guid.NewGuid().ToString("N"));
        try
        {
            var settingsFile = Path.Combine(dir, "LocalSettings.json");
            var options = Options.Create(new LocalSettingsOptions { LocalSettingsFile = settingsFile });
            using var settings = new LocalSettingsService(options, NullLogger<LocalSettingsService>.Instance);
            using var cal = new CalibrationService(settings, null, Path.Combine(dir, "Profiles"));

            var avatarProfile = cal.CreateProfile("Avatar Deadzone");
            cal.SetExpression("CheekPuffLeftLower", 0.25f);
            cal.SetExpression("CheekPuffLeftUpper", 0.80f);

            // Switch back to Generic Default, enable Auto-Cal (seeds Generic Default to [0.5, 0.5]),
            // then switch to the manually calibrated profile to use it as a baseline.
            cal.SelectProfile(CalibrationProfile.GenericDefaultId);
            cal.ResetAutoCalibration();
            cal.AutoCalibrationEnabled = true;

            cal.SelectProfile(avatarProfile.Id);

            // Low rest output (0.0) must NOT drag the manually set minimum (0.25) down to 0,
            // while a higher output (0.95) still expands Upper upward.
            cal.UpdateAutoCalibration(new([0.0f], null));
            Assert.AreEqual(0.25f, cal.GetExpressionSettings("CheekPuffLeft").Lower, 1e-5f);
            Assert.AreEqual(0.80f, cal.GetExpressionSettings("CheekPuffLeft").Upper, 1e-5f);

            cal.UpdateAutoCalibration(new([0.95f], null));
            Assert.AreEqual(0.25f, cal.GetExpressionSettings("CheekPuffLeft").Lower, 1e-5f);
            Assert.AreEqual(0.95f, cal.GetExpressionSettings("CheekPuffLeft").Upper, 1e-5f);

            // Explicitly resetting auto-calibration clears the floor and expands downward from 0.5 again.
            cal.ResetAutoCalibration();
            cal.UpdateAutoCalibration(new([0.10f], null));
            Assert.AreEqual(0.10f, cal.GetExpressionSettings("CheekPuffLeft").Lower, 1e-5f);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public void TrainerServiceParsesEpochStartEpochCompleteAndScientificBatchLoss()
    {
        using var trainer = new TrainerService(NullLogger<TrainerService>.Instance);

        var started = trainer.ParseProgressLine("=== Epoch 1/1 ===");
        Assert.IsNotNull(started);
        Assert.AreEqual("Epoch", started.ProgressName);
        Assert.AreEqual(1, started.CurrentProgress);
        Assert.AreEqual(1, started.TargetProgress);

        var completed = trainer.ParseProgressLine("Epoch 2/6 completed in 42.35s. Average loss: 0.004567");
        Assert.IsNotNull(completed);
        Assert.AreEqual("Epoch", completed.ProgressName);
        Assert.AreEqual(2, completed.CurrentProgress);
        Assert.AreEqual(6, completed.TargetProgress);
        Assert.AreEqual(0.004567, completed.Loss, 1e-9);

        var batch = trainer.ParseProgressLine("\rBatch 123/7200, Loss: 1.25e-04");
        Assert.IsNotNull(batch);
        Assert.AreEqual("Batch", batch.ProgressName);
        Assert.AreEqual(123, batch.CurrentProgress);
        Assert.AreEqual(7200, batch.TargetProgress);
        Assert.AreEqual(0.000125, batch.Loss, 1e-9);
    }

    [TestMethod]
    public void CalibrationViewModelProfileSelectionUpdatesWithoutClearingProfilesCollection()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bab_calvm_sync_" + Guid.NewGuid().ToString("N"));
        try
        {
            var settingsFile = Path.Combine(dir, "LocalSettings.json");
            var options = Options.Create(new LocalSettingsOptions { LocalSettingsFile = settingsFile });
            using var settings = new LocalSettingsService(options, NullLogger<LocalSettingsService>.Instance);
            var eyeBus = new EyePipelineEventBus();
            var faceBus = new FacePipelineEventBus();
            using var eyePipe = new EyeProcessingPipeline(eyeBus);
            using var facePipe = new FaceProcessingPipeline(faceBus);
            var factory = new InferenceFactory(NullLogger<InferenceFactory>.Instance, settings, NullLoggerFactory.Instance);
            var eyeManager = new EyePipelineManager(NullLogger<EyePipelineManager>.Instance, eyePipe, settings, factory, null!);
            var faceManager = new FacePipelineManager(NullLogger<FacePipelineManager>.Instance, facePipe, settings, factory, null!);
            using var loop = new ProcessingLoopService(
                NullLogger<ProcessingLoopService>.Instance,
                eyePipe,
                facePipe,
                faceBus,
                eyeBus,
                faceManager,
                eyeManager);
            using var cal = new CalibrationService(settings, loop, Path.Combine(dir, "Profiles"));

            var second = cal.CreateProfile("Avatar B");
            cal.SelectProfile(CalibrationProfile.GenericDefaultId);

            // Test SyncCollectionInPlace behavior via a fresh ServiceProvider for CalibrationViewModel
            var services = new ServiceCollection()
                .AddSingleton<ILocalSettingsService>(settings)
                .AddSingleton<ICalibrationService>(cal)
                .AddSingleton(loop)
                .BuildServiceProvider();

            // Ioc.Default only allows ConfigureServices once per process, so skip VM construction if already configured
            try { Ioc.Default.ConfigureServices(services); } catch (InvalidOperationException) { }

            if (Ioc.Default.GetService<ICalibrationService>() == cal)
            {
                using var vm = new CalibrationViewModel(eyeManager);
                var actions = new List<NotifyCollectionChangedAction>();
                vm.Profiles.CollectionChanged += (_, e) => actions.Add(e.Action);

                var target = vm.Profiles.Single(p => p.Id == second.Id);
                vm.SelectedProfile = target;

                Assert.AreEqual(0, actions.Count, "Selecting an existing profile must not Clear/Reset the ComboBox ItemsSource.");
                Assert.IsNotNull(vm.SelectedProfile);
                Assert.AreEqual("Avatar B", vm.SelectedProfile.Name);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
