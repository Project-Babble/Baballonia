using System.Collections.Generic;

namespace Baballonia.Desktop.Calibration.FaceCapture;

public enum FaceCaptureSource
{
    /// <summary>Face camera pipeline: left = raw frame, right = transformed (cropped) frame.</summary>
    FaceCamera,

    /// <summary>Eye camera pipeline: left = left eye, right = right eye (transformed).</summary>
    EyeCameras
}

public enum FaceCaptureStepMode
{
    /// <summary>Hold the pose for the step's hold time, then relax to neutral.</summary>
    Hold,

    /// <summary>Alternate pose and neutral in time with the overlay's picture.</summary>
    Alternate
}

/// <summary>
/// Eye-pipeline style labels written into the frame header floats, so eye/brow capture data
/// can be consumed like existing eye calibration bins. Lid follows the eye routines' convention:
/// 1 = open, 0 = closed.
/// </summary>
public readonly record struct EyeHeaderLabels(
    float Lid = 1,
    float BrowRaise = 0,
    float BrowAngry = 0,
    float Widen = 0,
    float Squint = 0)
{
    public static readonly EyeHeaderLabels Neutral = new(Lid: 1);
}

/// <param name="Log">Stable id; matches the Python tool's _expressions.bin names, and is the overlay routine name suffix.</param>
/// <param name="Display">Instruction text, shipped in the manifest for reference.</param>
/// <param name="Pose">Target coefficients (VRCFT unified-expression naming) the overlay's picture demonstrates.</param>
public sealed record FaceCaptureStep(
    string Log,
    string Display,
    IReadOnlyDictionary<string, float> Pose,
    FaceCaptureStepMode Mode = FaceCaptureStepMode.Hold,
    bool InMovement = false,
    EyeHeaderLabels? EyeLabels = null);

public sealed record FaceCaptureRoutineDefinition(
    string Name,
    FaceCaptureSource Source,
    IReadOnlyList<FaceCaptureStep> Steps,
    double PrepSeconds,
    double HoldSeconds,
    double AlternateSeconds,
    int FreeformPrompts);

/// <summary>
/// Guided face capture routines, ported from Project-Babble/Babble-Guided-Dataset-Capture
/// (test_model_renderer.py: MOUTH_ROUTINE, EYE_ROUTINE and ROUTINES). Pose weights come from
/// labelled capture data there; keep them in sync when that repo changes.
/// </summary>
public static class FaceCaptureRoutines
{
    public const double RelaxSeconds = 3;           // EXPRESSION_RELAX_SECONDS
    public const double AlternatePeriodSeconds = 2; // ALTERNATE_PERIOD_SECONDS: one pose + neutral cycle
    public const double FreeformPromptSeconds = 5;  // FREEFORM_PROMPT_SECONDS

    private static FaceCaptureStep Hold(string log, string display, Dictionary<string, float> pose) =>
        new(log, display, pose);

    public static readonly FaceCaptureRoutineDefinition Mouth = new(
        "mouth",
        FaceCaptureSource.FaceCamera,
        [
            Hold("jaw_open", "Open your mouth wide", new() { ["JawOpen"] = 1f }),
            Hold("jaw_open_lips_closed", "Drop your jaw, lips together",
                new() { ["MouthClosed"] = 1f, ["JawOpen"] = 1f }),
            Hold("open_upper_lip_raise", "Open mouth, raise your upper lip",
                new() { ["MouthUpperUpLeft"] = 1f, ["MouthUpperUpRight"] = 1f, ["JawOpen"] = 1f }),
            Hold("ajar_upper_lip_raise", "Raise your upper lip, mouth ajar",
                new() { ["MouthUpperUpLeft"] = 1f, ["MouthUpperUpRight"] = 1f, ["JawOpen"] = 0.4629859661233837f }),
            Hold("ajar_both_lips_apart", "Bare your teeth, mouth ajar",
                new()
                {
                    ["MouthLowerDown"] = 1f, ["MouthUpperUpLeft"] = 1f, ["MouthUpperUpRight"] = 1f,
                    ["JawOpen"] = 0.4629859661233837f
                }),
            Hold("both_lips_apart", "Bare your teeth",
                new() { ["MouthLowerDown"] = 1f, ["MouthUpperUpLeft"] = 1f, ["MouthUpperUpRight"] = 1f }),
            Hold("smile_lips_apart", "Smile and bare your teeth",
                new()
                {
                    ["SmileFrownLeft"] = 1f, ["SmileFrownRight"] = 1f, ["MouthLowerDown"] = 1f,
                    ["MouthUpperUpLeft"] = 1f, ["MouthUpperUpRight"] = 1f
                }),
            Hold("smile_upper_lip_raise", "Smile, raise your upper lip",
                new()
                {
                    ["SmileFrownLeft"] = 1f, ["SmileFrownRight"] = 1f,
                    ["MouthUpperUpLeft"] = 1f, ["MouthUpperUpRight"] = 1f
                }),
            Hold("smile_open_upper_lip_raise", "Open smile, upper lip raised",
                new()
                {
                    ["SmileFrownLeft"] = 1f, ["SmileFrownRight"] = 1f, ["MouthUpperUpLeft"] = 1f,
                    ["MouthUpperUpRight"] = 1f, ["JawOpen"] = 0.6596732304014008f
                }),
            Hold("smile_open", "Big open smile",
                new() { ["SmileFrownLeft"] = 1f, ["SmileFrownRight"] = 1f, ["JawOpen"] = 0.6596732304014008f }),
            Hold("smile", "Smile", new() { ["SmileFrownLeft"] = 1f, ["SmileFrownRight"] = 1f }),
            Hold("smile_right", "Smile, right side only", new() { ["SmileFrownRight"] = 1f }),
            Hold("smile_left", "Smile, left side only", new() { ["SmileFrownLeft"] = 1f }),
            Hold("mouth_press", "Press your lips together", new() { ["MouthPress"] = 1f }),
            Hold("lip_pucker", "Pucker your lips", new() { ["LipPucker"] = 1f }),
            Hold("lip_funnel", "Funnel your lips", new() { ["LipFunnel"] = 1f }),
            Hold("lip_funnel_open", "Funnel your lips, mouth open",
                new() { ["LipFunnel"] = 1f, ["JawOpen"] = 0.6389069655845905f }),
            Hold("lip_suck_open", "Suck your lips in, mouth open",
                new() { ["LipSuckLower"] = 1f, ["LipSuckUpper"] = 1f, ["JawOpen"] = 0.6389069655845905f }),
            Hold("lip_suck", "Suck your lips inward", new() { ["LipSuckLower"] = 1f, ["LipSuckUpper"] = 1f }),
            Hold("smile_pucker", "Smile while puckering",
                new() { ["SmileFrownLeft"] = 1f, ["SmileFrownRight"] = 1f, ["LipPucker"] = 1f }),
            Hold("frown_stretch_lips_apart", "Frown, stretch lips, bare teeth",
                new()
                {
                    ["MouthStretchRight"] = 0.5884875067349138f, ["MouthStretchLeft"] = 0.605639437971444f,
                    ["SmileFrownLeft"] = -0.4215550915948276f, ["SmileFrownRight"] = -0.4822596056707974f,
                    ["MouthLowerDown"] = 1f, ["MouthUpperUpLeft"] = 1f, ["MouthUpperUpRight"] = 1f
                }),
            Hold("frown_stretch_open", "Frown, stretch lips, mouth open",
                new()
                {
                    ["MouthStretchRight"] = 0.5884875067349138f, ["MouthStretchLeft"] = 0.605639437971444f,
                    ["SmileFrownLeft"] = -0.4215550915948276f, ["SmileFrownRight"] = -0.4822596056707974f,
                    ["MouthLowerDown"] = 1f, ["MouthUpperUpLeft"] = 1f, ["MouthUpperUpRight"] = 1f,
                    ["JawOpen"] = 0.6281382593615301f
                }),
            Hold("jaw_open_half", "Open your mouth halfway", new() { ["JawOpen"] = 0.5146505421605603f }),
            Hold("pucker_funnel", "Pucker and funnel together",
                new() { ["LipPucker"] = 0.7720553694100216f, ["LipFunnel"] = 0.45659600619612073f }),
            Hold("cheek_puff", "Puff out both cheeks", new() { ["CheekPuffLeft"] = 1f, ["CheekPuffRight"] = 1f }),
            Hold("cheek_puff_right", "Puff out your right cheek", new() { ["CheekPuffRight"] = 1f }),
            Hold("cheek_puff_left", "Puff out your left cheek", new() { ["CheekPuffLeft"] = 1f }),
            Hold("nostril_flare", "Flare your nostrils",
                new() { ["NostrilDilatorLeft"] = 1f, ["NostrilDilatorRight"] = 1f }),
            Hold("mouth_right", "Shift your mouth to the right", new() { ["MouthRight"] = 1f }),
            Hold("mouth_left", "Shift your mouth to the left", new() { ["MouthLeft"] = 1f }),
            Hold("tongue_out", "Stick out your tongue", new() { ["TongueOut"] = 1f, ["JawOpen"] = 0.45f }),
            Hold("tongue_up", "Tongue out, point it up",
                new() { ["TongueOut"] = 1f, ["TongueUp"] = 1f, ["JawOpen"] = 0.45f }),
            Hold("tongue_down", "Tongue out, point it down",
                new() { ["TongueOut"] = 1f, ["TongueDown"] = 1f, ["JawOpen"] = 0.45f }),
            Hold("tongue_right", "Tongue out, point it right",
                new() { ["TongueOut"] = 1f, ["TongueRight"] = 1f, ["JawOpen"] = 0.45f }),
            Hold("tongue_left", "Tongue out, point it left",
                new() { ["TongueOut"] = 1f, ["TongueLeft"] = 1f, ["JawOpen"] = 0.45f }),
            Hold("chin_raise", "Push your chin up, pout your lower lip", new() { ["MouthShrugLower"] = 1f }),
        ],
        // The Python tool waits for a Ready press and then 2 s. There is no input here, so prep includes reading time
        PrepSeconds: 4,
        HoldSeconds: 3,
        AlternateSeconds: 10,
        FreeformPrompts: 12);

    // Per expression: a hold while the wearer shifts the headset around on their face (the eye
    // cameras see the expression from many offsets), then an alternate step toggling
    // expression <-> neutral in time with the picture.
    private static IEnumerable<FaceCaptureStep> EyeSteps(string log, string display, string cue,
        Dictionary<string, float> pose, EyeHeaderLabels labels)
    {
        yield return new FaceCaptureStep($"{log}_shift", display, pose,
            FaceCaptureStepMode.Hold, InMovement: true, EyeLabels: labels);
        yield return new FaceCaptureStep($"{log}_alt", $"Alternate: {cue.ToLowerInvariant()}, then relax, in time with the picture",
            pose, FaceCaptureStepMode.Alternate, EyeLabels: labels);
    }

    public static readonly FaceCaptureRoutineDefinition EyeBrow = new(
        "eye",
        FaceCaptureSource.EyeCameras,
        [
            ..EyeSteps("eye_closed",
                "Keep your eyes closed and nudge the headset around until you hear the completion tone.",
                "Eyes closed", new() { ["EyeClosed"] = 1f }, new EyeHeaderLabels(Lid: 0)),
            ..EyeSteps("eye_squint", "Squint your eyes", "Squint",
                new() { ["EyeSquint"] = 1f }, new EyeHeaderLabels(Squint: 1)),
            ..EyeSteps("eye_wide", "Open your eyes wide", "Eyes wide",
                new() { ["EyeWide"] = 1f }, new EyeHeaderLabels(Widen: 1)),
            ..EyeSteps("brow_down", "Angry face: pull your brows down", "Brows down",
                new() { ["BrowDown"] = 1f }, new EyeHeaderLabels(BrowAngry: 1)),
        ],
        PrepSeconds: 6, // longer instructions than the mouth routine
        HoldSeconds: 5,
        AlternateSeconds: 10,
        FreeformPrompts: 4);
}
