using OscCore;
using System;
using System.Collections.Generic;

namespace Baballonia.Services;

/// <summary>
/// Builds the payload for VRChat's native face tracking: one byte (0-255) per tracking key, in VRChat's key order.
/// See https://vrc-beta-docs.netlify.app/avatars/face-tracking/osc/
/// </summary>
public class VrcFaceTrackingPayload
{
    public const string Address = "/tracking/face/v1";
    public const int Length = 102;
    private const int PaddedLength = (Length + 3) & ~3;
    private const int PayloadOffset = 28;

    private static readonly byte[] PacketTemplate = CreatePacketTemplate();

    private readonly float[] _keys = new float[Length];
    private readonly byte[] _packet = (byte[])PacketTemplate.Clone();

    // Baballonia expression name -> VRChat tracking key indices. Mirrors the VRCFaceTracking.Baballonia module mapping.
    private static readonly Dictionary<string, int[]> FaceKeys = new()
    {
        { "CheekPuffLeft", [33] },
        { "CheekPuffRight", [32] },
        { "CheekSuckLeft", [35] },
        { "CheekSuckRight", [34] },
        { "JawOpen", [36] },
        { "JawForward", [39] },
        { "JawLeft", [38] },
        { "JawRight", [37] },
        { "NoseSneerLeft", [63, 61] }, // NoseSneerLeft, MouthUpperDeepenLeft
        { "NoseSneerRight", [62, 60] }, // NoseSneerRight, MouthUpperDeepenRight
        { "MouthFunnel", [50, 51, 52, 53] }, // LipFunnel Upper/Lower Right/Left
        { "MouthPucker", [54, 55, 56, 57] }, // LipPucker Upper/Lower Right/Left
        { "MouthLeft", [67, 69] }, // MouthUpperLeft, MouthLowerLeft
        { "MouthRight", [66, 68] }, // MouthUpperRight, MouthLowerRight
        { "MouthRollUpper", [44, 45] }, // LipSuckUpper Right/Left
        { "MouthRollLower", [46, 47] }, // LipSuckLower Right/Left
        { "MouthShrugUpper", [80] }, // MouthRaiserUpper
        { "MouthShrugLower", [81, 42] }, // MouthRaiserLower, JawMandibleRaise
        { "MouthClose", [43] }, // MouthClosed
        { "MouthSmileLeft", [71, 73] }, // MouthCornerPullLeft, MouthCornerSlantLeft
        { "MouthSmileRight", [70, 72] }, // MouthCornerPullRight, MouthCornerSlantRight
        { "MouthFrownLeft", [75] },
        { "MouthFrownRight", [74] },
        { "MouthDimpleLeft", [79] },
        { "MouthDimpleRight", [78] },
        { "MouthUpperUpLeft", [59] },
        { "MouthUpperUpRight", [58] },
        { "MouthLowerDownLeft", [65] },
        { "MouthLowerDownRight", [64] },
        { "MouthPressLeft", [83] },
        { "MouthPressRight", [82] },
        { "MouthStretchLeft", [77] },
        { "MouthStretchRight", [76] },
        { "TongueOut", [86] },
        { "TongueUp", [87] },
        { "TongueDown", [88] },
        { "TongueLeft", [90] },
        { "TongueRight", [89] },
        { "TongueRoll", [91] },
        { "TongueBendDown", [92] },
        { "TongueCurlUp", [93] },
        { "TongueSquish", [94] },
        { "TongueFlat", [95] },
        { "TongueTwistLeft", [97] },
        { "TongueTwistRight", [96] },
    };

    // Eye expression names (widen/squint/brow) -> VRChat tracking key indices.
    // Mirrors VRCFaceTracking.Baballonia and NativeVrcftService derived brow/eye mappings.
    private static readonly Dictionary<string, int[]> EyeExpressionKeys = new()
    {
        { "LeftEyeSquint", [15] }, // EyeSquintLeft
        { "RightEyeSquint", [14] }, // EyeSquintRight
        { "CombinedEyeSquint", [14, 15] }, // EyeSquintRight, EyeSquintLeft
        { "LeftEyeWiden", [17, 23, 25] }, // EyeWideLeft, BrowInnerUpLeft, BrowOuterUpLeft
        { "RightEyeWiden", [16, 22, 24] }, // EyeWideRight, BrowInnerUpRight, BrowOuterUpRight
        { "CombinedEyeWiden", [16, 17, 22, 23, 24, 25] }, // EyeWide*, BrowInnerUp*, BrowOuterUp*
        { "LeftEyeBrow", [19, 21] }, // BrowPinchLeft, BrowLowererLeft
        { "RightEyeBrow", [18, 20] }, // BrowPinchRight, BrowLowererRight
        { "CombinedEyeBrow", [18, 19, 20, 21] }, // BrowPinch*, BrowLowerer*
    };

    private static readonly int[][] FaceKeysByIndex = BuildFaceKeysByIndex();

    private static byte[] CreatePacketTemplate()
    {
        var packet = new OscMessage(Address, new byte[Length]).ToByteArray();
        if (packet.Length - PaddedLength != PayloadOffset)
            throw new InvalidOperationException($"Unexpected OSC blob payload offset: {packet.Length - PaddedLength}");
        return packet;
    }

    private static int[][] BuildFaceKeysByIndex()
    {
        var result = new int[ParameterSenderService.FaceExpressionMap.Count][];
        var i = 0;
        foreach (var name in ParameterSenderService.FaceExpressionMap.Keys)
            result[i++] = FaceKeys.TryGetValue(name, out var keys) ? keys : [];
        return result;
    }

    /// <summary>
    /// Sets the eye keys. Gaze is -1 to 1 (positive is right/up), openness is 0 (closed) to 1 (open).
    /// </summary>
    public void SetEyes(float leftX, float leftY, float leftOpenness, float rightX, float rightY, float rightOpenness)
    {
        _keys[0] = rightX; // EyeLookOutRight
        _keys[1] = -rightX; // EyeLookInRight
        _keys[2] = rightY; // EyeLookUpRight
        _keys[3] = -rightY; // EyeLookDownRight
        _keys[4] = -leftX; // EyeLookOutLeft
        _keys[5] = leftX; // EyeLookInLeft
        _keys[6] = leftY; // EyeLookUpLeft
        _keys[7] = -leftY; // EyeLookDownLeft
        _keys[8] = 1f - rightOpenness; // EyeClosedRight
        _keys[9] = 1f - leftOpenness; // EyeClosedLeft
    }

    public void SetEyeExpression(string name, float value)
    {
        if (!EyeExpressionKeys.TryGetValue(name, out var keys))
            return;

        foreach (var key in keys)
            _keys[key] = value;
    }

    public void ClearEyes() => Array.Clear(_keys, 0, 26);

    public void SetFace(string name, float value)
    {
        if (FaceKeys.TryGetValue(name, out var keys) || EyeExpressionKeys.TryGetValue(name, out keys))
        {
            foreach (var key in keys)
                _keys[key] = value;
        }
    }

    internal void SetFace(int index, float value)
    {
        if ((uint)index >= (uint)FaceKeysByIndex.Length)
            return;

        foreach (var key in FaceKeysByIndex[index])
            _keys[key] = value;
    }

    public ReadOnlySpan<byte> BuildPacket()
    {
        var dest = _packet.AsSpan(PayloadOffset, Length);
        for (var i = 0; i < Length; i++)
            dest[i] = (byte)(Math.Clamp(_keys[i], 0f, 1f) * 255);
        return _packet;
    }

    public OscMessage ToMessage()
    {
        var bytes = new byte[Length];
        for (var i = 0; i < Length; i++)
            bytes[i] = (byte)(Math.Clamp(_keys[i], 0f, 1f) * 255);

        return new OscMessage(Address, bytes);
    }
}
