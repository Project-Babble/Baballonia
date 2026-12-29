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
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Baballonia.Services;

public class ParameterSenderService : BackgroundService
{
    private readonly VrcftModuleSendService _vrcftModuleSendService;
    private readonly DfrSendService _dfrSendService;
    private readonly VrchatSendService _vrchatSendService;
    private readonly INativeVrcftService _nativeVrcftService;
    private readonly IIndexedNativeVrcftService? _indexedNativeVrcft;
    private readonly ILocalSettingsService _localSettingsService;
    private readonly ICalibrationService _calibrationService;
    private readonly CalibrationService? _concreteCalibration;
    private readonly ILogger<ParameterSenderService> _logger;

    private readonly ProcessingLoopService _processingLoop;
    private readonly LatestExpressions _settingsWake = new();
    private readonly object _sendGate = new();
    private readonly Lock _pendingLock = new();
    private ProcessingLoopService.Expressions _inlinePending;
    private bool _hasInlinePending;
    private bool _running;
    private CancellationToken _stoppingToken;
    private OutputSnapshot? _snapshot;

    private string? _prefix;
    private (string Name, byte[] Packet)[] _eyes = [];
    private (string Name, byte[] Packet)[] _face = [];
    private int[] _eyeCalIndices = [];
    private int[] _faceCalIndices = [];
    private byte[][] _messages = [];
    private readonly byte[][] _nativeEyes = TrackingOscPackets.CreateNativeEyes();
    private bool _sendVrchatEyes;
    private VrcFaceTrackingPayload? _facePayload;
    private bool _bundledRequested;
    private bool _bundledActive;

    private sealed class OutputSnapshot(
        string prefix,
        (string Name, byte[] Packet)[] eyes,
        (string Name, byte[] Packet)[] face,
        int[] eyeCalIndices,
        int[] faceCalIndices,
        byte[][] messages,
        OutputMode outputMode,
        bool useDfr,
        bool sendVrchatEyes,
        bool sendVrchatFace,
        VrcFaceTrackingPayload? facePayload,
        bool bundledActive)
    {
        public readonly string Prefix = prefix;
        public readonly (string Name, byte[] Packet)[] Eyes = eyes;
        public readonly (string Name, byte[] Packet)[] Face = face;
        public readonly int[] EyeCalIndices = eyeCalIndices;
        public readonly int[] FaceCalIndices = faceCalIndices;
        public readonly byte[][] Messages = messages;
        public readonly OutputMode OutputMode = outputMode;
        public readonly bool UseDfr = useDfr;
        public readonly bool SendVrchatEyes = sendVrchatEyes;
        public readonly bool SendVrchatFace = sendVrchatFace;
        public readonly VrcFaceTrackingPayload? FacePayload = facePayload;
        public readonly bool BundledActive = bundledActive;
    }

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
        this._indexedNativeVrcft = nativeVrcftService as IIndexedNativeVrcftService;
        this._localSettingsService = localSettingsService;
        this._calibrationService = calibrationService;
        this._concreteCalibration = calibrationService as CalibrationService;
        this._logger = logger;

        _processingLoop = processingLoopService;
        _processingLoop.ExpressionChangeEvent += OnExpressionsChanged;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Populate the initial OutputSnapshot and arm inline dispatch before returning so
        // the very first frame immediately observes the configured prefix, mode, and VRCFT state
        // even if BackgroundService schedules ExecuteAsync asynchronously.
        await RefreshOutputsAsync();
        Volatile.Write(ref _running, true);
        await base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _running, false);
        await base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        _stoppingToken = cancellationToken;
        var localSettings = _localSettingsService as LocalSettingsService;
        if (localSettings != null)
            localSettings.SettingsChanged += _settingsWake.Wake;
        var readTimeoutMs = localSettings != null ? Timeout.Infinite : 250;

        Volatile.Write(ref _running, true);

        try
        {
            // Refresh outputs when settings change (via LocalSettingsService.SettingsChanged) or
            // every 250ms for non-LocalSettingsService implementations, keeping the per-frame
            // inference hot path completely free of settings reads and ThreadPool hops.
            if (localSettings != null && localSettings.Revision != _appliedRevision)
                await RefreshOutputsAsync();

            while (!cancellationToken.IsCancellationRequested)
            {
                await _settingsWake.ReadAsync(readTimeoutMs, cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                    break;

                try
                {
                    await RefreshOutputsAsync();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to refresh tracking outputs");
                    await Task.Delay(100, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // BackgroundService requested shutdown.
        }
        finally
        {
            Volatile.Write(ref _running, false);
            if (localSettings != null)
                localSettings.SettingsChanged -= _settingsWake.Wake;
            _processingLoop.ExpressionChangeEvent -= OnExpressionsChanged;
            _settingsWake.Dispose();

            // Wait for any in-flight inline send to finish before tearing down native VRCFT.
            Monitor.Enter(_sendGate);
            try
            {
                lock (_pendingLock)
                {
                    _inlinePending = default;
                    Volatile.Write(ref _hasInlinePending, false);
                }
            }
            finally
            {
                Monitor.Exit(_sendGate);
            }

            if (_bundledRequested)
            {
                _bundledRequested = false;
                _bundledActive = false;
                await _nativeVrcftService.StopAsync();
            }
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
            if (_concreteCalibration != null)
            {
                if (_eyeCalIndices.Length != _eyes.Length)
                {
                    _eyeCalIndices = new int[_eyes.Length];
                    for (var i = 0; i < _eyes.Length; i++)
                        _eyeCalIndices[i] = _concreteCalibration.GetParameterIndex(_eyes[i].Name);
                }

                if (_faceCalIndices.Length != _face.Length)
                {
                    _faceCalIndices = new int[_face.Length];
                    for (var i = 0; i < _face.Length; i++)
                        _faceCalIndices[i] = _concreteCalibration.GetParameterIndex(_face[i].Name);
                }
            }
            _prefix = prefix;
        }

        var mode = OutputModeSettings.Read(_localSettingsService);
        var useDfr = _localSettingsService.ReadSetting<bool>("AppSettings_UseDFR");
        var sendVrchatEyes = mode == OutputMode.VrchatNative &&
                             _localSettingsService.ReadSetting<bool>(OutputModeSettings.NativeEyeTrackingKey);
        var sendVrchatFace = mode == OutputMode.VrchatNative &&
                             _localSettingsService.ReadSetting<bool>(OutputModeSettings.NativeFaceTrackingKey);
        if (sendVrchatFace)
        {
            if (_facePayload == null)
            {
                _facePayload = new VrcFaceTrackingPayload();
            }
            else if (!sendVrchatEyes && _sendVrchatEyes)
            {
                Monitor.Enter(_sendGate);
                try { _facePayload.ClearEyes(); }
                finally { Monitor.Exit(_sendGate); }
            }
        }
        else
        {
            _facePayload = null;
        }
        _sendVrchatEyes = sendVrchatEyes;

        var bundled = mode == OutputMode.BundledVrcft && _nativeVrcftService.IsSupported;
        _appliedRevision = revision;
        if (_bundledRequested == bundled)
        {
            PublishSnapshot(mode, useDfr, sendVrchatEyes, sendVrchatFace, _bundledActive);
            return;
        }

        // A failed start should not prevent external OSC delivery or retry every frame.
        _bundledRequested = bundled;
        _bundledActive = false;
        PublishSnapshot(mode, useDfr, sendVrchatEyes, sendVrchatFace, bundledActive: false);
        try
        {
            if (bundled)
            {
                await _nativeVrcftService.StartAsync();
                _bundledActive = true;
                PublishSnapshot(mode, useDfr, sendVrchatEyes, sendVrchatFace, bundledActive: true);
            }
            else
            {
                // Drain any in-flight inline send that observed BundledActive=true before stopping VRCFT.
                Monitor.Enter(_sendGate);
                Monitor.Exit(_sendGate);
                await _nativeVrcftService.StopAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to toggle native VRCFaceTracking");
        }
    }

    private void PublishSnapshot(OutputMode mode, bool useDfr, bool sendVrchatEyes, bool sendVrchatFace, bool bundledActive)
    {
        var current = _snapshot;
        if (current != null &&
            ReferenceEquals(current.Eyes, _eyes) &&
            ReferenceEquals(current.Face, _face) &&
            ReferenceEquals(current.Messages, _messages) &&
            ReferenceEquals(current.FacePayload, _facePayload) &&
            current.OutputMode == mode &&
            current.UseDfr == useDfr &&
            current.SendVrchatEyes == sendVrchatEyes &&
            current.SendVrchatFace == sendVrchatFace &&
            current.BundledActive == bundledActive)
        {
            return;
        }

        Volatile.Write(ref _snapshot, new OutputSnapshot(
            _prefix ?? "",
            _eyes,
            _face,
            _eyeCalIndices,
            _faceCalIndices,
            _messages,
            mode,
            useDfr,
            sendVrchatEyes,
            sendVrchatFace,
            _facePayload,
            bundledActive));
    }

    private void OnExpressionsChanged(ProcessingLoopService.Expressions sample)
    {
        if (sample.EyeExpression == null && sample.FaceExpression == null)
            return;

        TryDispatchInline(sample);
    }

    private void TryDispatchInline(ProcessingLoopService.Expressions sample)
    {
        if (!Volatile.Read(ref _running) || Volatile.Read(ref _snapshot) == null)
            return;

        if (!Monitor.TryEnter(_sendGate))
        {
            // The other camera worker is currently sending. Coalesce latest eye/face independently
            // without blocking this inference thread.
            lock (_pendingLock)
            {
                _inlinePending.EyeExpression = sample.EyeExpression ?? _inlinePending.EyeExpression;
                _inlinePending.FaceExpression = sample.FaceExpression ?? _inlinePending.FaceExpression;
                Volatile.Write(ref _hasInlinePending, true);
            }

            // Re-check _sendGate in case the previous sender finished just before we published.
            if (!Volatile.Read(ref _running) || !Monitor.TryEnter(_sendGate))
                return;

            if (!TryTakePending(out sample))
            {
                Monitor.Exit(_sendGate);
                return;
            }
        }

        DrainAndSendUnderGate(sample);
    }

    private bool TryTakePending(out ProcessingLoopService.Expressions sample)
    {
        if (!Volatile.Read(ref _hasInlinePending))
        {
            sample = default;
            return false;
        }

        lock (_pendingLock)
        {
            if (!_hasInlinePending)
            {
                sample = default;
                return false;
            }

            sample = _inlinePending;
            _inlinePending = default;
            Volatile.Write(ref _hasInlinePending, false);
            return true;
        }
    }

    private void DrainAndSendUnderGate(ProcessingLoopService.Expressions sample)
    {
        var current = sample;
        while (true)
        {
            try
            {
                while (true)
                {
                    if (!Volatile.Read(ref _running))
                        return;

                    var snapshot = Volatile.Read(ref _snapshot);
                    if (snapshot != null)
                    {
                        try
                        {
                            SendInline(current, snapshot, _stoppingToken);
                        }
                        catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Failed to send tracking parameters");
                        }
                    }

                    if (!TryTakePending(out current))
                        break;
                }
            }
            finally
            {
                Monitor.Exit(_sendGate);
            }

            // Full barrier pairs with the peer's pending-write + TryEnter so no coalesced sample is stranded.
            Interlocked.MemoryBarrier();
            if (!Volatile.Read(ref _running) || !Volatile.Read(ref _hasInlinePending))
                return;

            if (!Monitor.TryEnter(_sendGate))
                return;

            if (!TryTakePending(out current))
            {
                Monitor.Exit(_sendGate);
                return;
            }
        }
    }

    private void SendInline(ProcessingLoopService.Expressions sample, OutputSnapshot snapshot, CancellationToken ct)
    {
        var eyes = sample.EyeExpression;
        var face = sample.FaceExpression;
        var eyeChannels = snapshot.Eyes;
        var faceChannels = snapshot.Face;
        var eyeCalIndices = snapshot.EyeCalIndices;
        var faceCalIndices = snapshot.FaceCalIndices;
        var messages = snapshot.Messages;
        var eyeCount = Math.Min(eyes?.Length ?? 0, eyeChannels.Length);
        var faceCount = Math.Min(face?.Length ?? 0, faceChannels.Length);
        var concreteCalibration = _concreteCalibration;
        var bundledActive = snapshot.BundledActive;
        var indexedNativeVrcft = _indexedNativeVrcft;
        var facePayload = snapshot.FacePayload;
        var useDfr = snapshot.UseDfr;
        var sendVrchatEyes = snapshot.SendVrchatEyes;

        // Only one thread holds _sendGate at a time, so packet storage is exclusively owned during this send.
        // Only the populated prefix of messages is sent, including for partial or single-camera samples.
        float leftLid = 0, rightLid = 0;
        for (var i = 0; i < eyeCount; i++)
        {
            var (name, packet) = eyeChannels[i];
            var settings = concreteCalibration != null
                ? concreteCalibration.GetExpressionSettingsByIndex(eyeCalIndices[i])
                : _calibrationService.GetExpressionSettings(name);
            var value = eyes![i].Remap(settings.Lower, settings.Upper, settings.Min, settings.Max);
            // Saturate each lid before averaging. A blink beyond one slider's
            // range must not cancel the other eye's openness. Gaze stays signed.
            if (i is 2 or 5) value = Math.Clamp(value, settings.Min, settings.Max);
            TrackingOscPackets.SetValue(packet, value);
            messages[i] = packet;
            if (bundledActive)
            {
                if (indexedNativeVrcft != null)
                    indexedNativeVrcft.SetEyeExpression(i, value);
                else
                    _nativeVrcftService.SetExpression(name, value);
            }
            if (i == 2) leftLid = value;
            if (i == 5) rightLid = value;
        }

        if (eyes is { Length: >= 6 } && (useDfr || sendVrchatEyes))
        {
            // Dispatch latency-sensitive eye packets before the larger batch of face messages.
            TrackingOscPackets.SetNativeEyes(_nativeEyes, eyes, leftLid, rightLid);
            if (useDfr)
                _dfrSendService.SendPackets(_nativeEyes, ct);
            if (sendVrchatEyes)
            {
                facePayload?.SetEyes(eyes[0], eyes[1], leftLid, eyes[3], eyes[4], rightLid);
                _vrchatSendService.SendPackets(_nativeEyes, ct);
            }
        }

        var autoCalEnabled = _calibrationService.AutoCalibrationEnabled;
        var tongueOutIndex = CalibrationService.TongueOutFaceIndex;
        var tongueDirStartIndex = CalibrationService.TongueDirectionalStartFaceIndex;
        float tongueDirGate = 1f;

        for (var i = 0; i < faceCount; i++)
        {
            var (name, packet) = faceChannels[i];
            var settings = concreteCalibration != null
                ? concreteCalibration.GetExpressionSettingsByIndex(faceCalIndices[i])
                : _calibrationService.GetExpressionSettings(name);
            var value = Math.Clamp(face![i].Remap(settings.Lower, settings.Upper, settings.Min, settings.Max),
                settings.Min, settings.Max);
            if (autoCalEnabled)
            {
                if (i == tongueOutIndex)
                    tongueDirGate = Math.Clamp((value - 0.02f) / 0.13f, 0f, 1f);
                else if (i >= tongueDirStartIndex)
                    value *= tongueDirGate;
            }
            TrackingOscPackets.SetValue(packet, value);
            messages[eyeCount + i] = packet;
            if (bundledActive)
            {
                if (indexedNativeVrcft != null)
                    indexedNativeVrcft.SetFaceExpression(i, value);
                else
                    _nativeVrcftService.SetExpression(name, value);
            }
            facePayload?.SetFace(i, value);
        }

        if (facePayload != null && (faceCount > 0 || (sendVrchatEyes && eyeCount >= 6)))
            _vrchatSendService.SendPacket(facePayload.BuildPacket(), ct);

        // Flush bundled VRCFT before sending external OSC so in-process VRChat delivery
        // is not delayed behind 45-51 external UDP packets.
        if (bundledActive)
        {
            var flushTask = _nativeVrcftService.FlushAsync(ct);
            if (flushTask is { IsCompletedSuccessfully: false })
                flushTask.GetAwaiter().GetResult();
        }

        // External OSC remains available in all output modes.
        _vrcftModuleSendService.SendPackets(new(messages, 0, eyeCount + faceCount), ct);
    }
}

[EditorBrowsable(EditorBrowsableState.Never)]
public interface IIndexedNativeVrcftService
{
    void SetEyeExpression(int index, float value);
    void SetFaceExpression(int index, float value);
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
internal sealed class LatestExpressions : IValueTaskSource<ProcessingLoopService.Expressions?>, IDisposable
{
    private readonly Lock _gate = new();
    private ManualResetValueTaskSourceCore<ProcessingLoopService.Expressions?> _core = new()
    {
        RunContinuationsAsynchronously = true
    };
    private ProcessingLoopService.Expressions _pending;
    private bool _waiting;
    private bool _wakePending;
    private bool _hasTimeout;
    private long _timeoutDeadlineTicks;
    private CancellationToken _activeToken;
    private CancellationToken _registeredToken;
    private CancellationTokenRegistration _ctRegistration;
    private Timer? _timeoutTimer;

    public void Publish(ProcessingLoopService.Expressions sample)
    {
        if (sample.EyeExpression == null && sample.FaceExpression == null)
            return;

        lock (_gate)
        {
            if (_waiting)
            {
                _waiting = false;
                _hasTimeout = false;
                _wakePending = false;
                _timeoutTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                _core.SetResult(sample);
                return;
            }

            _pending.EyeExpression = sample.EyeExpression ?? _pending.EyeExpression;
            _pending.FaceExpression = sample.FaceExpression ?? _pending.FaceExpression;
        }
    }

    public void Wake()
    {
        lock (_gate)
        {
            if (_waiting)
            {
                _waiting = false;
                _hasTimeout = false;
                _wakePending = false;
                _timeoutTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                _core.SetResult(null);
                return;
            }

            _wakePending = true;
        }
    }

    public ValueTask<ProcessingLoopService.Expressions?> ReadAsync(int timeoutMs, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return ValueTask.FromCanceled<ProcessingLoopService.Expressions?>(ct);

        if (timeoutMs < -1)
            throw new ArgumentOutOfRangeException(nameof(timeoutMs));

        lock (_gate)
        {
            if (TryTakeImmediateLocked(timeoutMs, out var immediate))
                return new ValueTask<ProcessingLoopService.Expressions?>(immediate);

            if (ct == _registeredToken)
            {
                if (ct.IsCancellationRequested)
                    return ValueTask.FromCanceled<ProcessingLoopService.Expressions?>(ct);
                return ArmWaitLocked(timeoutMs, ct);
            }
        }

        // Token changed (typically once on startup): update registration outside _gate
        // because UnsafeRegister can invoke OnCanceled synchronously if ct already canceled.
        _ctRegistration.Dispose();
        _registeredToken = ct;
        _ctRegistration = ct.CanBeCanceled
            ? ct.UnsafeRegister(static (state, token) => ((LatestExpressions)state!).OnCanceled(token), this)
            : default;

        lock (_gate)
        {
            if (ct.IsCancellationRequested)
                return ValueTask.FromCanceled<ProcessingLoopService.Expressions?>(ct);

            if (TryTakeImmediateLocked(timeoutMs, out var immediate))
                return new ValueTask<ProcessingLoopService.Expressions?>(immediate);

            return ArmWaitLocked(timeoutMs, ct);
        }
    }

    private bool TryTakeImmediateLocked(int timeoutMs, out ProcessingLoopService.Expressions? result)
    {
        if (_pending.EyeExpression != null || _pending.FaceExpression != null)
        {
            result = _pending;
            _pending = default;
            _wakePending = false;
            return true;
        }

        if (_wakePending)
        {
            _wakePending = false;
            result = null;
            return true;
        }

        if (timeoutMs == 0)
        {
            result = null;
            return true;
        }

        result = null;
        return false;
    }

    private ValueTask<ProcessingLoopService.Expressions?> ArmWaitLocked(int timeoutMs, CancellationToken ct)
    {
        _core.Reset();
        _waiting = true;
        _activeToken = ct;

        if (timeoutMs > 0)
        {
            _hasTimeout = true;
            _timeoutDeadlineTicks = Stopwatch.GetTimestamp() + (long)(timeoutMs * (Stopwatch.Frequency / 1000.0));
            _timeoutTimer ??= new Timer(static state => ((LatestExpressions)state!).OnTimeout(), this, Timeout.Infinite, Timeout.Infinite);
            _timeoutTimer.Change(timeoutMs, Timeout.Infinite);
        }
        else
        {
            _hasTimeout = false;
        }

        return new ValueTask<ProcessingLoopService.Expressions?>(this, _core.Version);
    }

    private void OnCanceled(CancellationToken token)
    {
        lock (_gate)
        {
            if (!_waiting || _activeToken != token)
                return;

            _waiting = false;
            _hasTimeout = false;
            _timeoutTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _core.SetException(new OperationCanceledException(token));
        }
    }

    private void OnTimeout()
    {
        lock (_gate)
        {
            if (!_waiting || !_hasTimeout)
                return;

            var remainingTicks = _timeoutDeadlineTicks - Stopwatch.GetTimestamp();
            if (remainingTicks > 0)
            {
                var remainingMs = (int)Math.Ceiling(remainingTicks * (1000.0 / Stopwatch.Frequency));
                _timeoutTimer?.Change(Math.Max(1, remainingMs), Timeout.Infinite);
                return;
            }

            _waiting = false;
            _hasTimeout = false;
            _core.SetResult(null);
        }
    }

    ProcessingLoopService.Expressions? IValueTaskSource<ProcessingLoopService.Expressions?>.GetResult(short token) =>
        _core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<ProcessingLoopService.Expressions?>.GetStatus(short token) =>
        _core.GetStatus(token);

    void IValueTaskSource<ProcessingLoopService.Expressions?>.OnCompleted(
        Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);

    public void Dispose()
    {
        CancellationTokenRegistration registration;
        Timer? timer;
        lock (_gate)
        {
            registration = _ctRegistration;
            _ctRegistration = default;
            _registeredToken = default;
            timer = _timeoutTimer;
            _timeoutTimer = null;
        }
        registration.Dispose();
        timer?.Dispose();
    }
}
