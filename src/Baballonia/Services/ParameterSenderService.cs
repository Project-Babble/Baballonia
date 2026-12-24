using Baballonia.Contracts;
using Baballonia.Helpers;
using Baballonia.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OscCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Services;

public class ParameterSenderService : BackgroundService
{
    private readonly VrcftModuleSendService _vrcftModuleSendService;
    private readonly DfrSendService _dfrSendService;
    private readonly VrchatSendService _vrchatSendService;
    private readonly INativeVrcftService _nativeVrcftService;
    private readonly ILocalSettingsService _localSettingsService;
    private readonly ICalibrationService _calibrationService;
    private readonly ILogger<ParameterSenderService> _logger;

    private readonly ProcessingLoopService _processingLoop;
    private readonly LatestExpressions _pending = new();
    private string? _prefix;
    private KeyValuePair<string, string>[] _eyes = [];
    private KeyValuePair<string, string>[] _face = [];
    private bool _sendVrchatEyes;
    private VrcFaceTrackingPayload? _facePayload;
    private bool _useDfr;
    private bool _bundledRequested;
    private bool _bundledActive;

    // Expression parameter names
    public static readonly Dictionary<string, string> EyeExpressionMap = new()
    {
        { "LeftEyeX", "/LeftEyeX" },
        { "LeftEyeY", "/LeftEyeY" },
        { "LeftEyeLid", "/LeftEyeLid" },
        //{ "LeftEyeWiden", "/LeftEyeWiden" },
        //{ "LeftEyeLower", "/LeftEyeLower" },
        //{ "LeftEyeBrow", "/LeftEyeBrow" },
        { "RightEyeX", "/RightEyeX" },
        { "RightEyeY", "/RightEyeY" },
        { "RightEyeLid", "/RightEyeLid" },
        //{ "RightEyeWiden", "/RightEyeWiden" },
        //{ "RightEyeLower", "/RightEyeLower" },
        //{ "RightEyeBrow", "/RightEyeBrow" },
    };

    public static readonly Dictionary<string, string> FaceExpressionMap = new()
    {
        { "CheekPuffLeft", "/cheekPuffLeft" },
        { "CheekPuffRight", "/cheekPuffRight" },
        { "CheekSuckLeft", "/cheekSuckLeft" },
        { "CheekSuckRight", "/cheekSuckRight" },
        { "JawOpen", "/jawOpen" },
        { "JawForward", "/jawForward" },
        { "JawLeft", "/jawLeft" },
        { "JawRight", "/jawRight" },
        { "NoseSneerLeft", "/noseSneerLeft" },
        { "NoseSneerRight", "/noseSneerRight" },
        { "MouthFunnel", "/mouthFunnel" },
        { "MouthPucker", "/mouthPucker" },
        { "MouthLeft", "/mouthLeft" },
        { "MouthRight", "/mouthRight" },
        { "MouthRollUpper", "/mouthRollUpper" },
        { "MouthRollLower", "/mouthRollLower" },
        { "MouthShrugUpper", "/mouthShrugUpper" },
        { "MouthShrugLower", "/mouthShrugLower" },
        { "MouthClose", "/mouthClose" },
        { "MouthSmileLeft", "/mouthSmileLeft" },
        { "MouthSmileRight", "/mouthSmileRight" },
        { "MouthFrownLeft", "/mouthFrownLeft" },
        { "MouthFrownRight", "/mouthFrownRight" },
        { "MouthDimpleLeft", "/mouthDimpleLeft" },
        { "MouthDimpleRight", "/mouthDimpleRight" },
        { "MouthUpperUpLeft", "/mouthUpperUpLeft" },
        { "MouthUpperUpRight", "/mouthUpperUpRight" },
        { "MouthLowerDownLeft", "/mouthLowerDownLeft" },
        { "MouthLowerDownRight", "/mouthLowerDownRight" },
        { "MouthPressLeft", "/mouthPressLeft" },
        { "MouthPressRight", "/mouthPressRight" },
        { "MouthStretchLeft", "/mouthStretchLeft" },
        { "MouthStretchRight", "/mouthStretchRight" },
        { "TongueOut", "/tongueOut" },
        { "TongueUp", "/tongueUp" },
        { "TongueDown", "/tongueDown" },
        { "TongueLeft", "/tongueLeft" },
        { "TongueRight", "/tongueRight" },
        { "TongueRoll", "/tongueRoll" },
        { "TongueBendDown", "/tongueBendDown" },
        { "TongueCurlUp", "/tongueCurlUp" },
        { "TongueSquish", "/tongueSquish" },
        { "TongueFlat", "/tongueFlat" },
        { "TongueTwistLeft", "/tongueTwistLeft" },
        { "TongueTwistRight", "/tongueTwistRight" }
    };

    public ParameterSenderService(
        VrcftModuleSendService vrcftModuleSendService,
        DfrSendService dfrSendService,
        VrchatSendService vrchatSendService,
        INativeVrcftService nativeVrcftService,
        ILocalSettingsService localSettingsService,
        ICalibrationService calibrationService,
        ProcessingLoopService processingLoopService,
        ILogger<ParameterSenderService> logger)
    {
        this._vrcftModuleSendService = vrcftModuleSendService;
        this._dfrSendService = dfrSendService;
        this._vrchatSendService = vrchatSendService;
        this._nativeVrcftService = nativeVrcftService;
        this._localSettingsService = localSettingsService;
        this._calibrationService = calibrationService;
        this._logger = logger;

        _processingLoop = processingLoopService;
        _processingLoop.ExpressionChangeEvent += _pending.Publish;
    }

    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Apply startup settings even before a camera starts. The timeout only handles
            // settings changes while idle. New frames wake the sender immediately.
            ProcessingLoopService.Expressions? update = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await RefreshOutputsAsync();
                    if (update is { } sample)
                        await SendAsync(sample, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to send tracking parameters");
                    await Task.Delay(100, cancellationToken);
                }

                update = await _pending.ReadAsync(250, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // BackgroundService requested shutdown.
        }
        finally
        {
            _processingLoop.ExpressionChangeEvent -= _pending.Publish;
            if (_bundledRequested)
                await _nativeVrcftService.StopAsync();
        }
    }

    private async Task RefreshOutputsAsync()
    {
        var prefix = _localSettingsService.ReadSetting<string>("AppSettings_OSCPrefix") ?? "";
        if (_prefix != prefix)
        {
            // Preserve model order and avoid walking a dictionary or concatenating a prefix per channel per frame.
            _eyes = EyeExpressionMap.Select(p => KeyValuePair.Create(p.Key, prefix + p.Value)).ToArray();
            _face = FaceExpressionMap.Select(p => KeyValuePair.Create(p.Key, prefix + p.Value)).ToArray();
            _prefix = prefix;
        }

        var mode = OutputModeSettings.Read(_localSettingsService);
        _useDfr = _localSettingsService.ReadSetting<bool>("AppSettings_UseDFR");
        _sendVrchatEyes = mode == OutputMode.VrchatNative &&
                          _localSettingsService.ReadSetting<bool>(OutputModeSettings.NativeEyeTrackingKey);
        if (mode == OutputMode.VrchatNative &&
            _localSettingsService.ReadSetting<bool>(OutputModeSettings.NativeFaceTrackingKey))
        {
            _facePayload ??= new VrcFaceTrackingPayload();
            if (!_sendVrchatEyes)
                _facePayload.ClearEyes();
        }
        else
        {
            _facePayload = null;
        }

        var bundled = mode == OutputMode.BundledVrcft && _nativeVrcftService.IsSupported;
        if (_bundledRequested == bundled)
            return;

        // A failed start should not prevent external OSC delivery or retry every frame.
        _bundledRequested = bundled;
        _bundledActive = false;
        try
        {
            if (bundled)
            {
                await _nativeVrcftService.StartAsync();
                _bundledActive = true;
            }
            else
            {
                await _nativeVrcftService.StopAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to toggle native VRCFaceTracking");
        }
    }

    private async Task SendAsync(ProcessingLoopService.Expressions sample, CancellationToken ct)
    {
        var eyes = sample.EyeExpression;
        var face = sample.FaceExpression;
        var eyeCount = Math.Min(eyes?.Length ?? 0, _eyes.Length);
        var faceCount = Math.Min(face?.Length ?? 0, _face.Length);
        var messages = new OscMessage[eyeCount + faceCount];

        // Only this consumer touches the output payloads. The inference workers never wait on a socket.
        float leftLid = 0, rightLid = 0;
        for (var i = 0; i < eyeCount; i++)
        {
            var (name, address) = _eyes[i];
            var settings = _calibrationService.GetExpressionSettings(name);
            var value = eyes![i].Remap(settings.Lower, settings.Upper, settings.Min, settings.Max);
            messages[i] = new OscMessage(address, value);
            if (_bundledActive)
                _nativeVrcftService.SetExpression(name, value);
            if (i == 2) leftLid = value;
            if (i == 5) rightLid = value;
        }

        if (eyes is { Length: >= 6 } && (_useDfr || _sendVrchatEyes))
        {
            // Keep the existing native eye axis convention. Dispatch latency-sensitive eye
            // packets before the larger batch of individual face messages.
            const float angle = 45f;
            OscMessage[] eyeMessages =
            [
                new("/tracking/eye/EyesClosedAmount", 1f - Math.Clamp((leftLid + rightLid) / 2f, 0f, 1f)),
                new("/tracking/eye/LeftRightPitchYaw", -eyes[1] * angle, eyes[3] * angle, -eyes[4] * angle, eyes[0] * angle)
            ];
            if (_useDfr)
                await _dfrSendService.Send(eyeMessages, ct);
            if (_sendVrchatEyes)
            {
                _facePayload?.SetEyes(eyes[0], eyes[1], leftLid, eyes[3], eyes[4], rightLid);
                await _vrchatSendService.Send(eyeMessages, ct);
            }
        }

        for (var i = 0; i < faceCount; i++)
        {
            var (name, address) = _face[i];
            var settings = _calibrationService.GetExpressionSettings(name);
            var value = Math.Clamp(face![i].Remap(settings.Lower, settings.Upper, settings.Min, settings.Max),
                settings.Min, settings.Max);
            messages[eyeCount + i] = new OscMessage(address, value);
            if (_bundledActive)
                _nativeVrcftService.SetExpression(name, value);
            _facePayload?.SetFace(name, value);
        }

        if (_facePayload != null && (faceCount > 0 || (_sendVrchatEyes && eyeCount >= 6)))
            await _vrchatSendService.Send(_facePayload.ToMessage(), ct);

        // External OSC remains available in all output modes.
        await _vrcftModuleSendService.Send(messages, ct);
        if (_bundledActive)
            await _nativeVrcftService.FlushAsync(ct);
    }
}

/// <summary>
/// Single-reader, latest-value handoff. Each pipeline publishes a fresh array that it never
/// mutates. A slow consumer coalesces older frames from the same camera only, so a fast
/// eye stream cannot displace a pending face update (or vice versa).
/// </summary>
internal sealed class LatestExpressions
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _ready = new(0, 1);
    private ProcessingLoopService.Expressions _pending;

    public void Publish(ProcessingLoopService.Expressions sample)
    {
        if (sample.EyeExpression == null && sample.FaceExpression == null)
            return;

        lock (_gate)
        {
            var wake = _pending.EyeExpression == null && _pending.FaceExpression == null;
            _pending.EyeExpression = sample.EyeExpression ?? _pending.EyeExpression;
            _pending.FaceExpression = sample.FaceExpression ?? _pending.FaceExpression;
            if (wake)
                _ready.Release();
        }
    }

    public async ValueTask<ProcessingLoopService.Expressions?> ReadAsync(int timeoutMs, CancellationToken ct)
    {
        if (!await _ready.WaitAsync(timeoutMs, ct))
            return null;

        lock (_gate)
        {
            var result = _pending;
            _pending = default;
            return result;
        }
    }
}
