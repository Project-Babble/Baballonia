using Baballonia.Contracts;
using Baballonia.Helpers;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OscCore;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Services;

public class ParameterSenderService : BackgroundService
{
    private readonly VrcftModuleSendService _vrcftModuleSendService;
    private readonly DfrSendService _dfrSendService;
    private readonly ILocalSettingsService _localSettingsService;
    private readonly ICalibrationService _calibrationService;
    private readonly ILogger<ParameterSenderService> _logger;

    private string _prefix = "";
    private bool _sendNativeVrcEyeTracking;
    private bool _useDfr;
    private readonly ConcurrentQueue<OscMessage> _vrcftQueue = new();
    private readonly ConcurrentQueue<OscMessage> _dfrQueue = new();

    // Native VRChat face tracking (/tracking/face/v1)
    private const int FaceBlobSize = 102;
    private readonly byte[] _faceBlob = new byte[FaceBlobSize];
    private readonly object _faceBlobLock = new();
    private bool _faceBlobDirty;
    private bool _sendNativeVrcFaceTracking;
    private int _blobLogCounter;

    // VRChat Unified Expressions indices (note: Right comes before Left)
    private const int EyeLookOutRight = 0, EyeLookInRight = 1, EyeLookUpRight = 2, EyeLookDownRight = 3;
    private const int EyeLookOutLeft = 4, EyeLookInLeft = 5, EyeLookUpLeft = 6, EyeLookDownLeft = 7;
    private const int EyeClosedRight = 8, EyeClosedLeft = 9;

    private static readonly Dictionary<string, int[]> BabbleToUnified = new()
    {
        // 1:1
        ["CheekPuffRight"] = [32], ["CheekPuffLeft"] = [33],
        ["CheekSuckRight"] = [34], ["CheekSuckLeft"] = [35],
        ["JawOpen"] = [36], ["JawRight"] = [37], ["JawLeft"] = [38], ["JawForward"] = [39],
        ["MouthClose"] = [43],
        ["MouthUpperUpRight"] = [58], ["MouthUpperUpLeft"] = [59],
        ["NoseSneerRight"] = [62], ["NoseSneerLeft"] = [63],
        ["MouthLowerDownRight"] = [64], ["MouthLowerDownLeft"] = [65],
        ["MouthFrownRight"] = [74], ["MouthFrownLeft"] = [75],
        ["MouthStretchRight"] = [76], ["MouthStretchLeft"] = [77],
        ["MouthDimpleRight"] = [78], ["MouthDimpleLeft"] = [79],
        ["MouthPressRight"] = [82], ["MouthPressLeft"] = [83],
        ["TongueOut"] = [86], ["TongueUp"] = [87], ["TongueDown"] = [88],
        ["TongueRight"] = [89], ["TongueLeft"] = [90], ["TongueRoll"] = [91],
        ["TongueBendDown"] = [92], ["TongueCurlUp"] = [93], ["TongueSquish"] = [94],
        ["TongueFlat"] = [95], ["TongueTwistRight"] = [96], ["TongueTwistLeft"] = [97],

        // Not 1:1, best guess at the split. Check against the VRCFT-Babble module.
        ["MouthFunnel"] = [50, 51, 52, 53],
        ["MouthPucker"] = [54, 55, 56, 57],
        ["MouthRight"] = [66, 68], ["MouthLeft"] = [67, 69],
        ["MouthRollUpper"] = [44, 45], ["MouthRollLower"] = [46, 47],
        ["MouthShrugUpper"] = [80], ["MouthShrugLower"] = [81],
        ["MouthSmileRight"] = [70, 72], ["MouthSmileLeft"] = [71, 73],
    };

    private static byte ToByte(float v) => (byte)Math.Round(Math.Clamp(v, 0f, 1f) * 255f);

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
        ILocalSettingsService localSettingsService,
        ICalibrationService calibrationService,
        ProcessingLoopService processingLoopService,
        ILogger<ParameterSenderService> logger)
    {
        this._vrcftModuleSendService = vrcftModuleSendService;
        this._dfrSendService = dfrSendService;
        this._localSettingsService = localSettingsService;
        this._calibrationService = calibrationService;
        this._logger = logger;

        processingLoopService.ExpressionChangeEvent += ExpressionUpdateHandler;
    }

    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("ParameterSenderService: native face blob build active");
        _logger.LogDebug("Starting Parameter Sender Service...");
        _logger.LogDebug("OSC parameter mapping initialized with {EyeCount} eye expressions and {FaceCount} face expressions",
            EyeExpressionMap.Count, FaceExpressionMap.Count);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                _prefix = _localSettingsService.ReadSetting<string>("AppSettings_OSCPrefix");
                _sendNativeVrcEyeTracking = _localSettingsService.ReadSetting<bool>("VRC_UseNativeTracking");
                _useDfr = _localSettingsService.ReadSetting<bool>("AppSettings_UseDFR");
                _sendNativeVrcEyeTracking = _localSettingsService.ReadSetting<bool>("VRC_UseNativeTracking");
                _sendNativeVrcFaceTracking = _localSettingsService.ReadSetting<bool>("VRC_UseNativeFaceTracking");
                await SendAndClearQueue(cancellationToken);
                await Task.Delay(10, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ParameterSenderService loop error");
                try { await Task.Delay(1000, cancellationToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void ExpressionUpdateHandler(ProcessingLoopService.Expressions expressions)
    {
        if (expressions.EyeExpression != null)
            ProcessEyeExpressionData(expressions.EyeExpression);
        if (expressions.FaceExpression != null)
            ProcessFaceExpressionData(expressions.FaceExpression);
    }

    private void ProcessEyeExpressionData(float[] expressions)
    {
        if (expressions is null) return;
        if (expressions.Length == 0) return;

        for (var i = 0; i < Math.Min(expressions.Length, EyeExpressionMap.Count); i++)
        {
            var weight = expressions[i];
            var eyeElement = EyeExpressionMap.ElementAt(i);
            var settings = _calibrationService.GetExpressionSettings(eyeElement.Key);

            var msg = new OscMessage(_prefix + eyeElement.Value,
                weight.Remap(settings.Lower, settings.Upper, settings.Min, settings.Max));
            _vrcftQueue.Enqueue(msg);
        }

        if (_useDfr)
            ProcessNativeVrcEyeTracking(expressions, _dfrQueue);

        if (_sendNativeVrcFaceTracking)
            UpdateEyeBlob(expressions);

        if (_sendNativeVrcEyeTracking)
            ProcessNativeVrcEyeTracking(expressions, _vrcftQueue);
    }

    private void UpdateEyeBlob(float[] e)
    {
        if (e.Length < 6) return;

        var ls = _calibrationService.GetExpressionSettings("LeftEyeLid");
        var rs = _calibrationService.GetExpressionSettings("RightEyeLid");
        var leftOpen  = e[2].Remap(ls.Lower, ls.Upper, ls.Min, ls.Max);
        var rightOpen = e[5].Remap(rs.Lower, rs.Upper, rs.Min, rs.Max);

        lock (_faceBlobLock)
        {
            _faceBlob[EyeClosedLeft]  = ToByte(1f - leftOpen);
            _faceBlob[EyeClosedRight] = ToByte(1f - rightOpen);

            // Left eye: +X (looking right) is toward the nose = "In"
            SetGaze(e[0], e[1], EyeLookInLeft, EyeLookOutLeft, EyeLookUpLeft, EyeLookDownLeft);
            // Right eye: +X is away from the nose = "Out"
            SetGaze(e[3], e[4], EyeLookOutRight, EyeLookInRight, EyeLookUpRight, EyeLookDownRight);

            _faceBlobDirty = true;
        }
    }

    private void SetGaze(float x, float y, int posX, int negX, int posY, int negY)
    {
        _faceBlob[posX] = ToByte(x);  _faceBlob[negX] = ToByte(-x);
        _faceBlob[posY] = ToByte(y);  _faceBlob[negY] = ToByte(-y);
    }

    private void ProcessNativeVrcEyeTracking(float[] expressions, ConcurrentQueue<OscMessage> queue)
    {
        if (expressions.Length < 6) return;

        var leftEyeX = expressions[0];
        var leftEyeY = expressions[1];
        var leftEyeLid = expressions[2];
        var rightEyeX = expressions[3];
        var rightEyeY = expressions[4];
        var rightEyeLid = expressions[5];

        var leftEyeLidSettings = _calibrationService.GetExpressionSettings("LeftEyeLid");
        var rightEyeLidSettings = _calibrationService.GetExpressionSettings("RightEyeLid");
        var weightedLeftEyeLid = leftEyeLid.Remap(leftEyeLidSettings.Lower, leftEyeLidSettings.Upper, leftEyeLidSettings.Min, leftEyeLidSettings.Max);
        var weightedRightEyeLid = rightEyeLid.Remap(rightEyeLidSettings.Lower, rightEyeLidSettings.Upper, rightEyeLidSettings.Min, rightEyeLidSettings.Max);
        var averageLid = (weightedLeftEyeLid + weightedRightEyeLid) / 2f;
        queue.Enqueue(new OscMessage("/tracking/eye/EyesClosedAmount", 1f - Math.Clamp(averageLid, 0f, 1f)));

        // Convert normalized eye positions to angles
        const float maxEyeAngle = 45f;
        leftEyeX *= maxEyeAngle;
        leftEyeY *= -maxEyeAngle; // Negative because Y is inverted (up is negative pitch)
        rightEyeX *= maxEyeAngle;
        rightEyeY *= -maxEyeAngle; // Negative because Y is inverted (up is negative pitch)
        queue.Enqueue(new OscMessage("/tracking/eye/LeftRightPitchYaw", leftEyeY, rightEyeX, rightEyeY, leftEyeX));
    }

    private void ProcessFaceExpressionData(float[] expressions)
    {
        if (expressions == null) return;
        if (expressions.Length == 0) return;

        for (var i = 0; i < Math.Min(expressions.Length, FaceExpressionMap.Count); i++)
        {
            var weight = expressions[i];
            var faceElement = FaceExpressionMap.ElementAt(i);
            var settings = _calibrationService.GetExpressionSettings(faceElement.Key);

            var value = Math.Clamp(
                weight.Remap(settings.Lower, settings.Upper, settings.Min, settings.Max),
                settings.Min,
                settings.Max);

            _vrcftQueue.Enqueue(new OscMessage(_prefix + faceElement.Value, value));

            if (_sendNativeVrcFaceTracking && BabbleToUnified.TryGetValue(faceElement.Key, out var targets))
            {
                lock (_faceBlobLock)
                {
                    foreach (var idx in targets) _faceBlob[idx] = ToByte(value);
                    _faceBlobDirty = true;
                }
            }
        }
    }

    private async Task SendAndClearQueue(CancellationToken cancellationToken)
    {
        if (_sendNativeVrcFaceTracking)
        {
            byte[]? frame = null;
            lock (_faceBlobLock)
            {
                if (_faceBlobDirty)
                {
                    frame = (byte[])_faceBlob.Clone();
                    _faceBlobDirty = false;
                }
            }

            if (frame != null)
            {
                _vrcftQueue.Enqueue(new OscMessage("/tracking/face/v1", frame));

                if (++_blobLogCounter % 100 == 0)
                    _logger.LogDebug("Sent /tracking/face/v1 frame, closedL={L} closedR={R}",
                        frame[EyeClosedLeft], frame[EyeClosedRight]);
            }
        }

        if (!_vrcftQueue.IsEmpty)
        {
            await _vrcftModuleSendService.Send(_vrcftQueue.ToArray(), cancellationToken);
            _vrcftQueue.Clear();
        }

        if (!_dfrQueue.IsEmpty)
        {
            await _dfrSendService.Send(_dfrQueue.ToArray(), cancellationToken);
            _dfrQueue.Clear();
        }
    }
}