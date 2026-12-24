using Baballonia.Contracts;
using Baballonia.Helpers;
using Baballonia.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OscCore;
using OscCore.Address;
using System;
using System.Buffers.Binary;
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
    private (string Name, byte[] Packet)[] _eyes = [];
    private (string Name, byte[] Packet)[] _face = [];
    private byte[][] _messages = [];
    private readonly byte[][] _nativeEyes = TrackingOscPackets.CreateNativeEyes();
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

    private long? _appliedRevision;

    private async Task RefreshOutputsAsync()
    {
        // Read the revision before reading settings so a concurrent edit always
        // triggers another refresh. Other settings implementations may not track it.
        var revision = (_localSettingsService as LocalSettingsService)?.Revision;
        if (revision.HasValue && _appliedRevision == revision) return;
        var prefix = TrackingOscPackets.ResolvePrefix(
            _localSettingsService.ReadSetting<string>("AppSettings_OSCPrefix") ?? "", _prefix);
        if (_prefix != prefix)
        {
            _eyes = TrackingOscPackets.CreateChannels(EyeExpressionMap, prefix);
            _face = TrackingOscPackets.CreateChannels(FaceExpressionMap, prefix);
            _messages = new byte[_eyes.Length + _face.Length][];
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
        _appliedRevision = revision;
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

        // This single consumer awaits every send before updating any packet for the next sample.
        // Only the populated prefix of _messages is sent, including for partial or single-camera samples.
        float leftLid = 0, rightLid = 0;
        for (var i = 0; i < eyeCount; i++)
        {
            var (name, packet) = _eyes[i];
            var settings = _calibrationService.GetExpressionSettings(name);
            var value = eyes![i].Remap(settings.Lower, settings.Upper, settings.Min, settings.Max);
            // Saturate each lid before averaging. A blink beyond one slider's
            // range must not cancel the other eye's openness. Gaze stays signed.
            if (i is 2 or 5) value = Math.Clamp(value, settings.Min, settings.Max);
            TrackingOscPackets.SetValue(packet, value);
            _messages[i] = packet;
            if (_bundledActive)
                _nativeVrcftService.SetExpression(name, value);
            if (i == 2) leftLid = value;
            if (i == 5) rightLid = value;
        }

        if (eyes is { Length: >= 6 } && (_useDfr || _sendVrchatEyes))
        {
            // Dispatch latency-sensitive eye packets before the larger batch of face messages.
            TrackingOscPackets.SetNativeEyes(_nativeEyes, eyes, leftLid, rightLid);
            if (_useDfr)
                await _dfrSendService.SendPackets(_nativeEyes, ct);
            if (_sendVrchatEyes)
            {
                _facePayload?.SetEyes(eyes[0], eyes[1], leftLid, eyes[3], eyes[4], rightLid);
                await _vrchatSendService.SendPackets(_nativeEyes, ct);
            }
        }

        for (var i = 0; i < faceCount; i++)
        {
            var (name, packet) = _face[i];
            var settings = _calibrationService.GetExpressionSettings(name);
            var value = Math.Clamp(face![i].Remap(settings.Lower, settings.Upper, settings.Min, settings.Max),
                settings.Min, settings.Max);
            TrackingOscPackets.SetValue(packet, value);
            _messages[eyeCount + i] = packet;
            if (_bundledActive)
                _nativeVrcftService.SetExpression(name, value);
            _facePayload?.SetFace(name, value);
        }

        if (_facePayload != null && (faceCount > 0 || (_sendVrchatEyes && eyeCount >= 6)))
            await _vrchatSendService.Send(_facePayload.ToMessage(), ct);

        // External OSC remains available in all output modes.
        await _vrcftModuleSendService.SendPackets(new(_messages, 0, eyeCount + faceCount), ct);
        if (_bundledActive)
            await _nativeVrcftService.FlushAsync(ct);
    }
}

// OscCore builds the address, padding and type tags once. Only the trailing big-endian float
// arguments change, avoiding per-frame boxing, address encoding and byte array allocations.
internal static class TrackingOscPackets
{
    // Validate a complete channel. A trailing slash can turn a prefix into an
    // invalid address when the next segment is appended.
    public static bool IsValidPrefix(string prefix) => OscAddress.IsValidAddressPattern(prefix + "/LeftEyeX");

    // Older settings pages could persist invalid edits. Don't let one block all outputs.
    public static string ResolvePrefix(string prefix, string? previous) =>
        prefix == previous || IsValidPrefix(prefix) ? prefix : previous ?? "";

    public static (string Name, byte[] Packet)[] CreateChannels(Dictionary<string, string> map, string prefix) =>
        map.Select(p => (p.Key, new OscMessage(prefix + p.Value, 0f).ToByteArray())).ToArray();

    public static void SetValue(byte[] packet, float value) =>
        BinaryPrimitives.WriteSingleBigEndian(packet.AsSpan(^4), value);

    public static byte[][] CreateNativeEyes() =>
    [
        new OscMessage("/tracking/eye/EyesClosedAmount", 0f).ToByteArray(),
        new OscMessage("/tracking/eye/LeftRightPitchYaw", 0f, 0f, 0f, 0f).ToByteArray()
    ];

    public static void SetNativeEyes(byte[][] packets, float[] eyes, float leftLid, float rightLid)
    {
        SetValue(packets[0], 1f - Math.Clamp((leftLid + rightLid) / 2f, 0f, 1f));
        const float angle = 45f;
        var axes = packets[1].AsSpan(^16);
        BinaryPrimitives.WriteSingleBigEndian(axes, -eyes[1] * angle);
        BinaryPrimitives.WriteSingleBigEndian(axes[4..], eyes[3] * angle);
        BinaryPrimitives.WriteSingleBigEndian(axes[8..], -eyes[4] * angle);
        BinaryPrimitives.WriteSingleBigEndian(axes[12..], eyes[0] * angle);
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
