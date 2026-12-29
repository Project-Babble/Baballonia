using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using Baballonia.Assets;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VRCFaceTracking;
using VRCFaceTracking.Core;
using VRCFaceTracking.Core.Contracts;
using VRCFaceTracking.Core.Contracts.Services;
using VRCFaceTracking.Core.mDNS;
using VRCFaceTracking.Core.Models;
using VRCFaceTracking.Core.Models.ParameterDefinition;
using VRCFaceTracking.Core.OSC;
using VRCFaceTracking.Core.OSC.Query.mDNS;
using VRCFaceTracking.Core.Params.Data;
using VRCFaceTracking.Core.Params.Expressions;
using VRCFaceTracking.Core.Services;
using IBabbleDispatcherService = Baballonia.Contracts.IDispatcherService;
using IBabbleSettingsService = Baballonia.Contracts.ILocalSettingsService;
using IIndexedNativeVrcftService = Baballonia.Services.IIndexedNativeVrcftService;
using INativeVrcftService = Baballonia.Contracts.INativeVrcftService;

namespace Baballonia.NativeVrcft;

/// <summary>
/// Hosts VRCFaceTracking.Core's parameter pipeline (avatar parsing, OSCQuery, parameter sending) in-process.
/// The Core services live in their own container, built on start and disposed on stop, so they don't
/// clash with Baballonia's own OSC services of the same names.
/// </summary>
public sealed partial class NativeVrcftService(
    ILogger<NativeVrcftService> logger,
    ILoggerFactory loggerFactory,
    IBabbleSettingsService settingsService,
    IBabbleDispatcherService dispatcherService)
    : ObservableObject, INativeVrcftService, IIndexedNativeVrcftService
{
    // VRCFT keeps its mDNS sockets in static fields, so a second instance would throw. Share one across restarts.
    private static MulticastDnsService? _multicastDnsService;

    // Baballonia expression name -> Unified Expressions shapes. Mirrors the VRCFaceTracking.Baballonia module.
    private static readonly FrozenDictionary<string, UnifiedExpressions[]> FaceShapes = new Dictionary<string, UnifiedExpressions[]>
    {
        { "CheekPuffLeft", [UnifiedExpressions.CheekPuffLeft] },
        { "CheekPuffRight", [UnifiedExpressions.CheekPuffRight] },
        { "CheekSuckLeft", [UnifiedExpressions.CheekSuckLeft] },
        { "CheekSuckRight", [UnifiedExpressions.CheekSuckRight] },
        { "JawOpen", [UnifiedExpressions.JawOpen] },
        { "JawForward", [UnifiedExpressions.JawForward] },
        { "JawLeft", [UnifiedExpressions.JawLeft] },
        { "JawRight", [UnifiedExpressions.JawRight] },
        { "NoseSneerLeft", [UnifiedExpressions.NoseSneerLeft, UnifiedExpressions.MouthUpperDeepenLeft] },
        { "NoseSneerRight", [UnifiedExpressions.NoseSneerRight, UnifiedExpressions.MouthUpperDeepenRight] },
        { "MouthFunnel", [UnifiedExpressions.LipFunnelLowerLeft, UnifiedExpressions.LipFunnelLowerRight, UnifiedExpressions.LipFunnelUpperLeft, UnifiedExpressions.LipFunnelUpperRight] },
        { "MouthPucker", [UnifiedExpressions.LipPuckerLowerLeft, UnifiedExpressions.LipPuckerLowerRight, UnifiedExpressions.LipPuckerUpperLeft, UnifiedExpressions.LipPuckerUpperRight] },
        { "MouthLeft", [UnifiedExpressions.MouthUpperLeft, UnifiedExpressions.MouthLowerLeft] },
        { "MouthRight", [UnifiedExpressions.MouthUpperRight, UnifiedExpressions.MouthLowerRight] },
        { "MouthRollUpper", [UnifiedExpressions.LipSuckUpperLeft, UnifiedExpressions.LipSuckUpperRight] },
        { "MouthRollLower", [UnifiedExpressions.LipSuckLowerLeft, UnifiedExpressions.LipSuckLowerRight] },
        { "MouthShrugUpper", [UnifiedExpressions.MouthRaiserUpper] },
        { "MouthShrugLower", [UnifiedExpressions.MouthRaiserLower, UnifiedExpressions.JawMandibleRaise] },
        { "MouthClose", [UnifiedExpressions.MouthClosed] },
        { "MouthSmileLeft", [UnifiedExpressions.MouthCornerPullLeft, UnifiedExpressions.MouthCornerSlantLeft] },
        { "MouthSmileRight", [UnifiedExpressions.MouthCornerPullRight, UnifiedExpressions.MouthCornerSlantRight] },
        { "MouthFrownLeft", [UnifiedExpressions.MouthFrownLeft] },
        { "MouthFrownRight", [UnifiedExpressions.MouthFrownRight] },
        { "MouthDimpleLeft", [UnifiedExpressions.MouthDimpleLeft] },
        { "MouthDimpleRight", [UnifiedExpressions.MouthDimpleRight] },
        { "MouthUpperUpLeft", [UnifiedExpressions.MouthUpperUpLeft] },
        { "MouthUpperUpRight", [UnifiedExpressions.MouthUpperUpRight] },
        { "MouthLowerDownLeft", [UnifiedExpressions.MouthLowerDownLeft] },
        { "MouthLowerDownRight", [UnifiedExpressions.MouthLowerDownRight] },
        { "MouthPressLeft", [UnifiedExpressions.MouthPressLeft] },
        { "MouthPressRight", [UnifiedExpressions.MouthPressRight] },
        { "MouthStretchLeft", [UnifiedExpressions.MouthStretchLeft] },
        { "MouthStretchRight", [UnifiedExpressions.MouthStretchRight] },
        { "TongueOut", [UnifiedExpressions.TongueOut] },
        { "TongueUp", [UnifiedExpressions.TongueUp] },
        { "TongueDown", [UnifiedExpressions.TongueDown] },
        { "TongueLeft", [UnifiedExpressions.TongueLeft] },
        { "TongueRight", [UnifiedExpressions.TongueRight] },
        { "TongueRoll", [UnifiedExpressions.TongueRoll] },
        { "TongueBendDown", [UnifiedExpressions.TongueBendDown] },
        { "TongueCurlUp", [UnifiedExpressions.TongueCurlUp] },
        { "TongueSquish", [UnifiedExpressions.TongueSquish] },
        { "TongueFlat", [UnifiedExpressions.TongueFlat] },
        { "TongueTwistLeft", [UnifiedExpressions.TongueTwistLeft] },
        { "TongueTwistRight", [UnifiedExpressions.TongueTwistRight] },
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly UnifiedExpressions[][] FaceShapesByIndex = BuildFaceShapesByIndex();

    private static UnifiedExpressions[][] BuildFaceShapesByIndex()
    {
        var map = Baballonia.Services.ParameterSenderService.FaceExpressionMap;
        var result = new UnifiedExpressions[map.Count][];
        var i = 0;
        foreach (var name in map.Keys)
            result[i++] = FaceShapes.TryGetValue(name, out var shapes) ? shapes : [];
        return result;
    }

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private ServiceProvider? _provider;
    private OscSendService? _oscSendService;
    private OscRecvService? _recvService;
    private BinaryFaceDataSender? _binaryFaceDataSender;
    private OscQueryService? _oscQueryService;
    private ParameterSenderService? _parameterSender;
    private Timer? _externalVrcftTimer;
    private int _dirtyDomains;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private bool _externalVrcftDetected;
    [ObservableProperty] private IReadOnlyList<string> _avatarParameters = [];

    public bool IsSupported => true;

    public async Task StartAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            if (_provider != null)
            {
                return;
            }

            logger.LogInformation("Starting native VRCFaceTracking");
            // On Linux, Core looks for libraryfolders.vdf in the first Steam directory
            // it finds. A leftover directory can exist without a Steam library.
            try
            {
                VRChat.EnsureVRCOSCDirectory();
            }
            catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                logger.LogWarning(ex, "Steam library index missing. Using OSCQuery without local avatar files");
            }

            _multicastDnsService ??= new MulticastDnsService(loggerFactory.CreateLogger<MulticastDnsService>());
            _provider = BuildServices(_multicastDnsService);

            // Constructing the mutator registers it as UnifiedTracking.Mutator. We never Load() it, so it stays
            // disabled and passes data through untouched; calibration is done by Baballonia before it gets here.
            _provider.GetRequiredService<UnifiedTrackingMutator>();

            // The sender must exist before the OSC target is loaded, as it binds its socket on the target's change event
            _oscSendService = _provider.GetRequiredService<OscSendService>();
            _parameterSender = _provider.GetRequiredService<ParameterSenderService>();
            ParameterSenderService.Clear();

            _recvService = _provider.GetRequiredService<OscRecvService>();
            await _recvService.StartAsync(CancellationToken.None);

            _binaryFaceDataSender = _provider.GetRequiredService<BinaryFaceDataSender>();
            await _binaryFaceDataSender.StartAsync(CancellationToken.None);

            _oscQueryService = _provider.GetRequiredService<OscQueryService>();
            _oscQueryService.PropertyChanged += OnOscQueryPropertyChanged;
            await _oscQueryService.InitializeAsync();

            // InitializeAsync installs Core's synchronous handler. It reads the message
            // immediately, handing only the avatar ID string to async avatar loading.
            _recvService.OnMessageReceived = DisposeAfterDispatch(_recvService.OnMessageReceived);

            _externalVrcftTimer = new Timer(_ => CheckForExternalVrcft(), null, TimeSpan.Zero, TimeSpan.FromSeconds(20));

            OnUiThread(() =>
            {
                IsRunning = true;
                Status ??= Resources.Apps_BundledVrcft_Status_Waiting;
            });
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to start native VRCFaceTracking");
            await TeardownAsync();
            throw;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            if (_provider == null)
            {
                return;
            }

            logger.LogInformation("Stopping native VRCFaceTracking");
            await TeardownAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    void IIndexedNativeVrcftService.SetEyeExpression(int index, float value)
    {
        var data = UnifiedTracking.Data;
        switch (index)
        {
            case 0: data.Eye.Left.Gaze.x = value; break;
            case 1: data.Eye.Left.Gaze.y = value; break;
            case 2: data.Eye.Left.Openness = value; break;
            case 3: data.Eye.Right.Gaze.x = value; break;
            case 4: data.Eye.Right.Gaze.y = value; break;
            case 5: data.Eye.Right.Openness = value; break;
            default: return;
        }

        Interlocked.Or(ref _dirtyDomains, (int)TrackingDomain.Eye);
    }

    void IIndexedNativeVrcftService.SetFaceExpression(int index, float value)
    {
        if ((uint)index >= (uint)FaceShapesByIndex.Length)
            return;

        var targets = FaceShapesByIndex[index];
        if (targets.Length == 0)
            return;

        var shapes = UnifiedTracking.Data.Shapes;
        foreach (var shape in targets)
            shapes[(int)shape].Weight = value;

        Interlocked.Or(ref _dirtyDomains, (int)TrackingDomain.Face);
    }

    public void SetExpression(string name, float value)
    {
        var data = UnifiedTracking.Data;
        switch (name)
        {
            case "LeftEyeX": data.Eye.Left.Gaze.x = value; Interlocked.Or(ref _dirtyDomains, (int)TrackingDomain.Eye); return;
            case "LeftEyeY": data.Eye.Left.Gaze.y = value; Interlocked.Or(ref _dirtyDomains, (int)TrackingDomain.Eye); return;
            case "LeftEyeLid": data.Eye.Left.Openness = value; Interlocked.Or(ref _dirtyDomains, (int)TrackingDomain.Eye); return;
            case "LeftEyeWiden":
                data.Shapes[(int)UnifiedExpressions.EyeWideLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowOuterUpLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowInnerUpLeft].Weight = value;
                Interlocked.Or(ref _dirtyDomains, (int)(TrackingDomain.Eye | TrackingDomain.Face));
                return;
            case "LeftEyeSquint":
                data.Shapes[(int)UnifiedExpressions.EyeSquintLeft].Weight = value;
                Interlocked.Or(ref _dirtyDomains, (int)(TrackingDomain.Eye | TrackingDomain.Face));
                return;
            case "LeftEyeBrow":
                data.Shapes[(int)UnifiedExpressions.BrowLowererLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowPinchLeft].Weight = value;
                Interlocked.Or(ref _dirtyDomains, (int)TrackingDomain.Face);
                return;
            case "RightEyeX": data.Eye.Right.Gaze.x = value; Interlocked.Or(ref _dirtyDomains, (int)TrackingDomain.Eye); return;
            case "RightEyeY": data.Eye.Right.Gaze.y = value; Interlocked.Or(ref _dirtyDomains, (int)TrackingDomain.Eye); return;
            case "RightEyeLid": data.Eye.Right.Openness = value; Interlocked.Or(ref _dirtyDomains, (int)TrackingDomain.Eye); return;
            case "RightEyeWiden":
                data.Shapes[(int)UnifiedExpressions.EyeWideRight].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowOuterUpRight].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowInnerUpRight].Weight = value;
                Interlocked.Or(ref _dirtyDomains, (int)(TrackingDomain.Eye | TrackingDomain.Face));
                return;
            case "RightEyeSquint":
                data.Shapes[(int)UnifiedExpressions.EyeSquintRight].Weight = value;
                Interlocked.Or(ref _dirtyDomains, (int)(TrackingDomain.Eye | TrackingDomain.Face));
                return;
            case "RightEyeBrow":
                data.Shapes[(int)UnifiedExpressions.BrowLowererRight].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowPinchRight].Weight = value;
                Interlocked.Or(ref _dirtyDomains, (int)TrackingDomain.Face);
                return;
            case "CombinedEyeWiden":
                data.Shapes[(int)UnifiedExpressions.EyeWideLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowOuterUpLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowInnerUpLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.EyeWideRight].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowOuterUpRight].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowInnerUpRight].Weight = value;
                Interlocked.Or(ref _dirtyDomains, (int)(TrackingDomain.Eye | TrackingDomain.Face));
                return;
            case "CombinedEyeSquint":
                data.Shapes[(int)UnifiedExpressions.EyeSquintLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.EyeSquintRight].Weight = value;
                Interlocked.Or(ref _dirtyDomains, (int)(TrackingDomain.Eye | TrackingDomain.Face));
                return;
            case "CombinedEyeBrow":
                data.Shapes[(int)UnifiedExpressions.BrowLowererLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowPinchLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowLowererRight].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowPinchRight].Weight = value;
                Interlocked.Or(ref _dirtyDomains, (int)TrackingDomain.Face);
                return;
        }

        if (!FaceShapes.TryGetValue(name, out var shapes) || shapes.Length == 0)
        {
            return;
        }

        foreach (var shape in shapes)
        {
            data.Shapes[(int)shape].Weight = value;
        }

        Interlocked.Or(ref _dirtyDomains, (int)TrackingDomain.Face);
    }

    public Task FlushAsync(CancellationToken ct)
    {
        var sender = _parameterSender;
        if (sender == null)
        {
            return Task.CompletedTask;
        }

        var domains = (TrackingDomain)Interlocked.Exchange(ref _dirtyDomains, (int)TrackingDomain.None);
        if (domains == TrackingDomain.None)
        {
            return Task.CompletedTask;
        }

        // Runs only the relevant avatar parameters for dirty domains, which enqueues the changed ones
        UnifiedTracking.UpdateDataSync(domains);
        return sender.FlushAsync(ct);
    }

    // The pinned receiver leaves parsed OSC messages for finalization. Release their
    // native buffers on the receive thread even for ignored addresses or handler errors.
    internal static Action<OscMessage> DisposeAfterDispatch(Action<OscMessage> handler) => message =>
    {
        using (message)
            handler(message);
    };

    private ServiceProvider BuildServices(MulticastDnsService multicastDnsService)
    {
        var services = new ServiceCollection();
        services.AddSingleton(loggerFactory);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton<ILocalSettingsService>(new VrcftSettingsAdapter(settingsService));
        services.AddSingleton<IDispatcherService>(new VrcftDispatcherAdapter(dispatcherService));
        services.AddSingleton(multicastDnsService);

        services.AddSingleton<IOscTarget, OscTarget>();
        services.AddSingleton<AvatarConfigParser>();
        services.AddSingleton<OscQueryConfigParser>();
        services.AddSingleton<HttpHandler>();
        services.AddSingleton<OscSendService>();
        services.AddSingleton<OscRecvService>();
        services.AddSingleton<UnifiedTrackingMutator>();
        services.AddSingleton<ParameterSenderService>();
        services.AddSingleton<OscQueryService>();
        services.AddSingleton<BinaryFaceDataSender>();
        return services.BuildServiceProvider();
    }

    private async Task TeardownAsync()
    {
        _externalVrcftTimer?.Dispose();
        _externalVrcftTimer = null;
        _parameterSender = null;
        Interlocked.Exchange(ref _dirtyDomains, (int)TrackingDomain.None);

        if (_oscQueryService != null)
        {
            _oscQueryService.PropertyChanged -= OnOscQueryPropertyChanged;
            _oscQueryService = null;
        }

        // The shared mDNS service would otherwise call back into the disposed OscQueryService
        if (_multicastDnsService != null)
        {
            _multicastDnsService.OnVrcClientDiscovered = () => { };
        }

        if (_binaryFaceDataSender != null)
        {
            await _binaryFaceDataSender.StopAsync(CancellationToken.None);
            _binaryFaceDataSender = null;
        }

        if (_recvService != null)
        {
            await _recvService.StopAsync(CancellationToken.None);
            // OscRecvService never closes its socket. Rebinding to an ephemeral port releases the
            // OSC receive port (9001) so a standalone VRCFaceTracking can take it over.
            _recvService.UpdateTarget(new IPEndPoint(IPAddress.Loopback, 0));
            _recvService = null;
        }

        (_oscSendService as IDisposable)?.Dispose();
        _oscSendService = null;

        try
        {
            // VRCFT keeps both avatar relevance and the last frame in statics. After a mode switch,
            // one camera may be off, so its last gaze or expression must not survive the restart.
            UnifiedTracking.Data = new UnifiedTrackingData();
            ParameterSenderService.AllParametersRelevantStatic = false;
            var noAvatar = new NullAvatarDef("None", "none");
            foreach (var parameter in UnifiedTracking.AllParameters)
            {
                parameter.ResetParam([], noAvatar);
            }

            ParameterSenderService.Clear();
        }
        finally
        {
            if (_provider != null)
            {
                var provider = _provider;
                _provider = null;
                await provider.DisposeAsync();
            }

            OnUiThread(() =>
            {
                IsRunning = false;
                Status = null;
                AvatarParameters = [];
                ExternalVrcftDetected = false;
            });
        }
    }

    private void OnOscQueryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not OscQueryService { AvatarParameters: not null } oscQuery)
        {
            return;
        }

        // Core publishes the new AvatarInfo first, then its parameter list. Waiting
        // for the list avoids sorting and displaying the previous avatar's names.
        if (e.PropertyName != nameof(OscQueryService.AvatarParameters))
        {
            return;
        }

        var status = string.Format(Resources.Apps_BundledVrcft_Status, oscQuery.AvatarInfo.Name, oscQuery.AvatarInfo.Id);
        var parameters = oscQuery.AvatarParameters
            .SelectMany(p => p.GetParamNames())
            .Select(p => p.paramName)
            .Distinct()
            .Order()
            .ToList();
        OnUiThread(() =>
        {
            Status = status;
            AvatarParameters = parameters;
        });
    }

    private void CheckForExternalVrcft()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName("VRCFaceTracking");
        }
        catch (Exception ex)
        {
            // Process enumeration is advisory. A timer callback exception would terminate the app.
            logger.LogDebug(ex, "Could not check for a standalone VRCFaceTracking process");
            return;
        }
        var detected = processes.Length > 0;
        foreach (var process in processes)
        {
            process.Dispose();
        }

        if (detected == ExternalVrcftDetected)
        {
            return;
        }

        if (detected)
        {
            logger.LogWarning("VRCFaceTracking is running while native VRCFaceTracking is enabled. VRChat will receive parameters twice.");
        }

        OnUiThread(() =>
        {
            if (_externalVrcftTimer != null)
                ExternalVrcftDetected = detected;
        });
    }

    // Bound to the settings page, so property changes must be raised on the UI thread
    private void OnUiThread(Action action) => dispatcherService.Run(action);
}
