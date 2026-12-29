using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using VRCFaceTracking.Core.Params.Expressions;

namespace VRCFaceTracking.Baballonia;

public class BabbleOsc
{
    private const int UnknownChannelId = -1;
    private const int FaceChannelCount = 45;
    private const int LeftEyeLidId = 47;
    private const int RightEyeLidId = 53;
    // Channels 0..59 (45 face + 15 non-pupil eye) are resettable on link disconnect and fit in a 64-bit mask.
    // Channels 60..65 are pupil/dilation controls, which ResetLinkValues intentionally preserves.
    private const int ResettableChannelCount = 60;

    private static readonly Func<string, int> ResolveChannelIdDelegate = ResolveChannelId;
    private static readonly Action<ApplyState, int, float> ApplyResolvedDelegate =
        static (state, id, value) => state.Osc.ApplyByIdUnlocked(id, value, state.Eye, state.Expression, state.FromLink);

    private readonly struct ApplyState(BabbleOsc osc, bool eye, bool expression, bool fromLink)
    {
        public readonly BabbleOsc Osc = osc;
        public readonly bool Eye = eye;
        public readonly bool Expression = expression;
        public readonly bool FromLink = fromLink;
    }

    private readonly Socket _receiver;
    private volatile bool _loop = true;
    private readonly Thread _thread;
    private readonly bool _openToNetwork;

    private const float MinPupilMm = 2f;
    private const float MaxPupilMm = 8f;

    private readonly object _applyLock = new();
    private readonly OscPacket _localReader = new();
    private readonly OscPacket _linkReader = new();

    private ulong _linkMask;

    private volatile bool _eye;

    private volatile bool _expression;

    /// <summary>OSC address of the (re)initialization request: two booleans, eye tracking then face tracking.</summary>
    public const string InitAddress = "/vrcft/initialize";

    /// <summary>Raised on the listener thread when a local sender (the Baballonia app) asks for eye and face tracking.</summary>
    public event Action<bool, bool>? InitRequested;

    // Standalone receivers do not negotiate module claims.
    public BabbleOsc(ILogger logger, string host, int? port) : this(logger, host, port, null)
    {
        SetClaims(true, true);
    }

    public BabbleOsc(ILogger logger, string host, int? port, Action<bool, bool>? onInitialize)
    {
        InitRequested += onInitialize;
        var endpoint = new IPEndPoint(IPAddress.Parse(host), port ?? 8888);
        _openToNetwork = !IPAddress.IsLoopback(endpoint.Address);
        _receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _receiver.Bind(endpoint);
            BabbleLink.IgnoreConnectionResets(_receiver);
            _receiver.ReceiveTimeout = 250;
        }
        catch
        {
            _receiver.Dispose();
            throw;
        }
        logger.LogInformation("Listening for Baballonia OSC on {Endpoint}", endpoint);
        _thread = new Thread(ListenLoop) { IsBackground = true, Name = "Baballonia OSC" };
        _thread.Start();
    }

    /// <summary>Sets what this module claimed in VRCFaceTracking: eye values are dropped unless <paramref name="eye"/>,
    /// face values unless <paramref name="expression"/>.</summary>
    public void SetClaims(bool eye, bool expression)
    {
        _eye = eye;
        _expression = expression;
    }

    private void ListenLoop()
    {
        byte[] buffer = new byte[4096];
        var remote = new SocketAddress(AddressFamily.InterNetwork);
        while (_loop)
        {
            try
            {
                int len = _receiver.ReceiveFrom(buffer.AsSpan(), SocketFlags.None, remote);
                var local = remote.Size >= 8 && remote[4] == 127;
                if (!local && !_openToNetwork)
                    continue;

                var packet = buffer.AsSpan(0, len);
                // Even with a network-visible data socket, only the local app controls claims.
                if (local && OscPacket.TryReadTwoBools(packet, InitAddress, out var eye, out var face))
                {
                    InitRequested?.Invoke(eye, face);
                    continue;
                }
                ApplyPacket(packet, fromLink: false);
            }
            catch (ObjectDisposedException) when (!_loop) { break; }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { }
            catch (SocketException) { Thread.Sleep(50); }
        }
    }

    /// <summary>
    /// Parses and applies all float messages in an OSC packet or bundle under a single lock acquisition.
    /// </summary>
    public void ApplyPacket(ReadOnlySpan<byte> packet, bool fromLink)
    {
        bool eye = _eye;
        bool expression = _expression;
        if (!eye && !expression)
            return;

        lock (_applyLock)
        {
            var reader = fromLink ? _linkReader : _localReader;
            var state = new ApplyState(this, eye, expression, fromLink);
            reader.ForEachFloatId(packet, ResolveChannelIdDelegate, state, ApplyResolvedDelegate);
        }
    }

    /// <summary>
    /// Applies one OSC value. Values from the linked headset are recorded, so they can be reset when the link ends
    /// (merged per expression with a local sender such as the Baballonia app: the latest value wins).
    /// </summary>
    public void Apply(string address, float value, bool fromLink)
    {
        // Only write what this module claimed in Initialize: the rest belongs to other modules.
        if (!float.IsFinite(value))
            return;
        bool eye = _eye;
        bool expression = _expression;
        if (!eye && !expression)
            return;

        var id = ResolveChannelId(address);
        if (id < 0)
            return;

        lock (_applyLock)
        {
            ApplyByIdUnlocked(id, value, eye, expression, fromLink);
        }
    }

    private void ApplyByIdUnlocked(int id, float value, bool eye, bool expression, bool fromLink)
    {
        if (id < 0 || !float.IsFinite(value))
            return;

        if (!TryApplyById(id, value, eye, expression))
            return;

        // Remember only recognized resettable controls. Both eye address casings share the same ID.
        if ((uint)id < ResettableChannelCount)
        {
            var bit = 1UL << id;
            if (fromLink)
                _linkMask |= bit;
            else if ((_linkMask & bit) != 0)
                _linkMask &= ~bit;
        }
    }

    internal static int ResolveChannelId(string address) => address switch
    {
        /* mouth params (0..44) */
        "/cheekPuffLeft" => 0,
        "/cheekPuffRight" => 1,
        "/cheekSuckLeft" => 2,
        "/cheekSuckRight" => 3,
        "/jawOpen" => 4,
        "/jawForward" => 5,
        "/jawLeft" => 6,
        "/jawRight" => 7,
        "/noseSneerLeft" => 8,
        "/noseSneerRight" => 9,
        "/mouthFunnel" => 10,
        "/mouthPucker" => 11,
        "/mouthLeft" => 12,
        "/mouthRight" => 13,
        "/mouthRollUpper" => 14,
        "/mouthRollLower" => 15,
        "/mouthShrugUpper" => 16,
        "/mouthShrugLower" => 17,
        "/mouthClose" => 18,
        "/mouthSmileLeft" => 19,
        "/mouthSmileRight" => 20,
        "/mouthFrownLeft" => 21,
        "/mouthFrownRight" => 22,
        "/mouthDimpleLeft" => 23,
        "/mouthDimpleRight" => 24,
        "/mouthUpperUpLeft" => 25,
        "/mouthUpperUpRight" => 26,
        "/mouthLowerDownLeft" => 27,
        "/mouthLowerDownRight" => 28,
        "/mouthPressLeft" => 29,
        "/mouthPressRight" => 30,
        "/mouthStretchLeft" => 31,
        "/mouthStretchRight" => 32,
        "/tongueOut" => 33,
        "/tongueUp" => 34,
        "/tongueDown" => 35,
        "/tongueLeft" => 36,
        "/tongueRight" => 37,
        "/tongueRoll" => 38,
        "/tongueBendDown" => 39,
        "/tongueCurlUp" => 40,
        "/tongueSquish" => 41,
        "/tongueFlat" => 42,
        "/tongueTwistLeft" => 43,
        "/tongueTwistRight" => 44,

        /* resettable eye params (45..59) */
        "/LeftEyeX" or "/leftEyeX" => 45,
        "/LeftEyeY" or "/leftEyeY" => 46,
        "/LeftEyeLid" or "/leftEyeLid" => LeftEyeLidId,
        "/LeftEyeWiden" or "/leftEyeWiden" => 48,
        "/LeftEyeSquint" or "/leftEyeSquint" => 49,
        "/LeftEyeBrow" or "/leftEyeBrow" => 50,
        "/RightEyeX" or "/rightEyeX" => 51,
        "/RightEyeY" or "/rightEyeY" => 52,
        "/RightEyeLid" or "/rightEyeLid" => RightEyeLidId,
        "/RightEyeWiden" or "/rightEyeWiden" => 54,
        "/RightEyeSquint" or "/rightEyeSquint" => 55,
        "/RightEyeBrow" or "/rightEyeBrow" => 56,
        "/CombinedEyeWiden" or "/combinedEyeWiden" => 57,
        "/CombinedEyeSquint" or "/combinedEyeSquint" => 58,
        "/CombinedEyeBrow" or "/combinedEyeBrow" => 59,

        /* pupil / dilation eye params (60..65, preserved on link reset) */
        "/LeftEyePupilDiameter" or "/leftEyePupilDiameter" => 60,
        "/RightEyePupilDiameter" or "/rightEyePupilDiameter" => 61,
        "/CombinedEyePupilDiameter" or "/combinedEyePupilDiameter" => 62,
        "/LeftEyeDilation" or "/leftEyeDilation" => 63,
        "/RightEyeDilation" or "/rightEyeDilation" => 64,
        "/CombinedEyeDilation" or "/combinedEyeDilation" => 65,

        _ => UnknownChannelId,
    };

    private static bool TryApplyById(int id, float value, bool eye, bool expression)
    {
        var data = UnifiedTracking.Data;
        if (id < FaceChannelCount)
        {
            if (!expression)
                return false;

            var shapes = data.Shapes;
            switch (id)
            {
                case 0: shapes[(int)UnifiedExpressions.CheekPuffLeft].Weight = value; return true;
                case 1: shapes[(int)UnifiedExpressions.CheekPuffRight].Weight = value; return true;
                case 2: shapes[(int)UnifiedExpressions.CheekSuckLeft].Weight = value; return true;
                case 3: shapes[(int)UnifiedExpressions.CheekSuckRight].Weight = value; return true;
                case 4: shapes[(int)UnifiedExpressions.JawOpen].Weight = value; return true;
                case 5: shapes[(int)UnifiedExpressions.JawForward].Weight = value; return true;
                case 6: shapes[(int)UnifiedExpressions.JawLeft].Weight = value; return true;
                case 7: shapes[(int)UnifiedExpressions.JawRight].Weight = value; return true;
                case 8:
                    shapes[(int)UnifiedExpressions.NoseSneerLeft].Weight = value;
                    shapes[(int)UnifiedExpressions.MouthUpperDeepenLeft].Weight = value;
                    return true;
                case 9:
                    shapes[(int)UnifiedExpressions.NoseSneerRight].Weight = value;
                    shapes[(int)UnifiedExpressions.MouthUpperDeepenRight].Weight = value;
                    return true;
                case 10:
                    shapes[(int)UnifiedExpressions.LipFunnelLowerLeft].Weight = value;
                    shapes[(int)UnifiedExpressions.LipFunnelLowerRight].Weight = value;
                    shapes[(int)UnifiedExpressions.LipFunnelUpperLeft].Weight = value;
                    shapes[(int)UnifiedExpressions.LipFunnelUpperRight].Weight = value;
                    return true;
                case 11:
                    shapes[(int)UnifiedExpressions.LipPuckerLowerLeft].Weight = value;
                    shapes[(int)UnifiedExpressions.LipPuckerLowerRight].Weight = value;
                    shapes[(int)UnifiedExpressions.LipPuckerUpperLeft].Weight = value;
                    shapes[(int)UnifiedExpressions.LipPuckerUpperRight].Weight = value;
                    return true;
                case 12:
                    shapes[(int)UnifiedExpressions.MouthUpperLeft].Weight = value;
                    shapes[(int)UnifiedExpressions.MouthLowerLeft].Weight = value;
                    return true;
                case 13:
                    shapes[(int)UnifiedExpressions.MouthUpperRight].Weight = value;
                    shapes[(int)UnifiedExpressions.MouthLowerRight].Weight = value;
                    return true;
                case 14:
                    shapes[(int)UnifiedExpressions.LipSuckUpperLeft].Weight = value;
                    shapes[(int)UnifiedExpressions.LipSuckUpperRight].Weight = value;
                    return true;
                case 15:
                    shapes[(int)UnifiedExpressions.LipSuckLowerLeft].Weight = value;
                    shapes[(int)UnifiedExpressions.LipSuckLowerRight].Weight = value;
                    return true;
                case 16: shapes[(int)UnifiedExpressions.MouthRaiserUpper].Weight = value; return true;
                case 17:
                    shapes[(int)UnifiedExpressions.MouthRaiserLower].Weight = value;
                    shapes[(int)UnifiedExpressions.JawMandibleRaise].Weight = value;
                    return true;
                case 18: shapes[(int)UnifiedExpressions.MouthClosed].Weight = value; return true;
                case 19:
                    shapes[(int)UnifiedExpressions.MouthCornerPullLeft].Weight = value;
                    shapes[(int)UnifiedExpressions.MouthCornerSlantLeft].Weight = value;
                    return true;
                case 20:
                    shapes[(int)UnifiedExpressions.MouthCornerPullRight].Weight = value;
                    shapes[(int)UnifiedExpressions.MouthCornerSlantRight].Weight = value;
                    return true;
                case 21: shapes[(int)UnifiedExpressions.MouthFrownLeft].Weight = value; return true;
                case 22: shapes[(int)UnifiedExpressions.MouthFrownRight].Weight = value; return true;
                case 23: shapes[(int)UnifiedExpressions.MouthDimpleLeft].Weight = value; return true;
                case 24: shapes[(int)UnifiedExpressions.MouthDimpleRight].Weight = value; return true;
                case 25: shapes[(int)UnifiedExpressions.MouthUpperUpLeft].Weight = value; return true;
                case 26: shapes[(int)UnifiedExpressions.MouthUpperUpRight].Weight = value; return true;
                case 27: shapes[(int)UnifiedExpressions.MouthLowerDownLeft].Weight = value; return true;
                case 28: shapes[(int)UnifiedExpressions.MouthLowerDownRight].Weight = value; return true;
                case 29: shapes[(int)UnifiedExpressions.MouthPressLeft].Weight = value; return true;
                case 30: shapes[(int)UnifiedExpressions.MouthPressRight].Weight = value; return true;
                case 31: shapes[(int)UnifiedExpressions.MouthStretchLeft].Weight = value; return true;
                case 32: shapes[(int)UnifiedExpressions.MouthStretchRight].Weight = value; return true;
                case 33: shapes[(int)UnifiedExpressions.TongueOut].Weight = value; return true;
                case 34: shapes[(int)UnifiedExpressions.TongueUp].Weight = value; return true;
                case 35: shapes[(int)UnifiedExpressions.TongueDown].Weight = value; return true;
                case 36: shapes[(int)UnifiedExpressions.TongueLeft].Weight = value; return true;
                case 37: shapes[(int)UnifiedExpressions.TongueRight].Weight = value; return true;
                case 38: shapes[(int)UnifiedExpressions.TongueRoll].Weight = value; return true;
                case 39: shapes[(int)UnifiedExpressions.TongueBendDown].Weight = value; return true;
                case 40: shapes[(int)UnifiedExpressions.TongueCurlUp].Weight = value; return true;
                case 41: shapes[(int)UnifiedExpressions.TongueSquish].Weight = value; return true;
                case 42: shapes[(int)UnifiedExpressions.TongueFlat].Weight = value; return true;
                case 43: shapes[(int)UnifiedExpressions.TongueTwistLeft].Weight = value; return true;
                case 44: shapes[(int)UnifiedExpressions.TongueTwistRight].Weight = value; return true;
                default: return false;
            }
        }

        if (!eye)
            return false;

        switch (id)
        {
            /* eye params */
            case 45: data.Eye.Left.Gaze.x = value; return true;
            case 46: data.Eye.Left.Gaze.y = value; return true;
            case LeftEyeLidId: data.Eye.Left.Openness = value; return true;
            case 48:
                data.Shapes[(int)UnifiedExpressions.EyeWideLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowOuterUpLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowInnerUpLeft].Weight = value;
                return true;
            case 49: data.Shapes[(int)UnifiedExpressions.EyeSquintLeft].Weight = value; return true;
            case 50:
                data.Shapes[(int)UnifiedExpressions.BrowLowererLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowPinchLeft].Weight = value;
                return true;
            case 51: data.Eye.Right.Gaze.x = value; return true;
            case 52: data.Eye.Right.Gaze.y = value; return true;
            case RightEyeLidId: data.Eye.Right.Openness = value; return true;
            case 54:
                data.Shapes[(int)UnifiedExpressions.EyeWideRight].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowOuterUpRight].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowInnerUpRight].Weight = value;
                return true;
            case 55: data.Shapes[(int)UnifiedExpressions.EyeSquintRight].Weight = value; return true;
            case 56:
                data.Shapes[(int)UnifiedExpressions.BrowLowererRight].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowPinchRight].Weight = value;
                return true;

            /* combined eye params (single value driving both eyes) */
            case 57:
                data.Shapes[(int)UnifiedExpressions.EyeWideLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowOuterUpLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowInnerUpLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.EyeWideRight].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowOuterUpRight].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowInnerUpRight].Weight = value;
                return true;
            case 58:
                data.Shapes[(int)UnifiedExpressions.EyeSquintLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.EyeSquintRight].Weight = value;
                return true;
            case 59:
                data.Shapes[(int)UnifiedExpressions.BrowLowererLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowPinchLeft].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowLowererRight].Weight = value;
                data.Shapes[(int)UnifiedExpressions.BrowPinchRight].Weight = value;
                return true;

            /* pupil dilation. VRCFaceTracking normalizes PupilDiameter_MM across the smallest and largest
               diameters it has seen to make v2/PupilDilation, and exports the diameters themselves as
               v2/PupilDiameterLeft / v2/PupilDiameterRight (mm * 0.1). Senders that measure a real diameter
               use the *PupilDiameter addresses; senders that only have a normalized 0..1 dilation (0 =
               constricted, 1 = dilated) use the *Dilation ones and are spread over a nominal human 2..8 mm. */
            case 60: data.Eye.Left.PupilDiameter_MM = value; return true;
            case 61: data.Eye.Right.PupilDiameter_MM = value; return true;
            case 62:
                data.Eye.Left.PupilDiameter_MM = value;
                data.Eye.Right.PupilDiameter_MM = value;
                return true;
            case 63: data.Eye.Left.PupilDiameter_MM = DilationToMm(value); return true;
            case 64: data.Eye.Right.PupilDiameter_MM = DilationToMm(value); return true;
            case 65:
            {
                var mm = DilationToMm(value);
                data.Eye.Left.PupilDiameter_MM = mm;
                data.Eye.Right.PupilDiameter_MM = mm;
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>Clears recorded link overrides without resetting the current expression values.</summary>
    public void ClearLinkOverrides()
    {
        lock (_applyLock)
        {
            _linkMask = 0;
        }
    }

    /// <summary>Resets what the linked headset had set to neutral (open eyes, centred gaze, relaxed face).</summary>
    public void ResetLinkValues()
    {
        lock (_applyLock)
        {
            var mask = _linkMask;
            if (mask == 0)
                return;
            _linkMask = 0;

            bool eye = _eye;
            bool expression = _expression;
            if (!eye && !expression)
                return;

            while (mask != 0)
            {
                int id = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                TryApplyById(id, id is LeftEyeLidId or RightEyeLidId ? 1f : 0f, eye, expression);
            }
        }
    }

    /// <summary>
    /// A normalized 0..1 dilation (0 = constricted, 1 = dilated) as a pupil diameter in millimetres, over the nominal
    /// human range. Only the span matters: VRCFaceTracking rescales whatever it receives to the min and max it has seen.
    /// </summary>
    private static float DilationToMm(float dilation)
    {
        return Math.Clamp(dilation, 0f, 1f).Remap(0f, 1f, MinPupilMm, MaxPupilMm);
    }

    public void Teardown()
    {
        _loop = false;
        _receiver.Dispose();
        if (Thread.CurrentThread != _thread)
            _thread.Join();
    }
}
