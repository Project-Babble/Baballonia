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
/// Guided face capture routines from Project-Babble/Babble-Guided-Dataset-Capture.
/// Mouth IDs and weights follow assets/routines.json at 7fdbc10. The step order must
/// match BabbleCalibration's MouthPoses for progress, image prompts and saved labels.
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
            Hold("mouth_close", "Drop your jaw, keep your lips together",
                new() { ["JawOpen"] = 1f, ["MouthClosed"] = 1f }),
            Hold("jaw_forward", "Push your jaw forward, lips together", new() { ["JawForward"] = 1f }),
            Hold("jaw_left", "Slide your jaw to the left, lips together", new() { ["JawLeft"] = 1f }),
            Hold("jaw_right", "Slide your jaw to the right, lips together", new() { ["JawRight"] = 1f }),
            Hold("mouth_left", "Shift your lips to the left (jaw still)", new() { ["MouthLeft"] = 1f }),
            Hold("mouth_right", "Shift your lips to the right (jaw still)", new() { ["MouthRight"] = 1f }),
            Hold("funnel", "Funnel your lips into an open 'O'", new() { ["JawOpen"] = 0.4f, ["LipFunnel"] = 1f }),
            Hold("pucker", "Pucker your lips (kiss), lips together", new() { ["LipPucker"] = 1f }),
            Hold("lip_roll", "Roll both lips inward over your teeth",
                new() { ["LipSuckUpper"] = 1f, ["LipSuckLower"] = 1f }),
            Hold("mouth_press", "Press your lips firmly together",
                new() { ["MouthPressLeft"] = 1f, ["MouthPressRight"] = 1f }),
            Hold("smile", "Smile with your lips closed", new() { ["MouthSmileLeft"] = 1f, ["MouthSmileRight"] = 1f }),
            Hold("smile_teeth", "Smile and show your teeth", new()
            {
                ["MouthSmileLeft"] = 1f, ["MouthSmileRight"] = 1f,
                ["MouthUpperUpLeft"] = 1f, ["MouthUpperUpRight"] = 1f,
                ["MouthLowerDownLeft"] = 1f, ["MouthLowerDownRight"] = 1f,
            }),
            Hold("smile_left", "Smile, left side only", new() { ["MouthSmileLeft"] = 1f }),
            Hold("smile_right", "Smile, right side only", new() { ["MouthSmileRight"] = 1f }),
            Hold("frown", "Pull both mouth corners down (frown)",
                new() { ["MouthFrownLeft"] = 1f, ["MouthFrownRight"] = 1f }),
            Hold("dimple", "Pull your mouth corners back tight, tightening the lip corners",
                new() { ["MouthDimpleLeft"] = 1f, ["MouthDimpleRight"] = 1f }),
            Hold("mouth_stretch", "Stretch your lips wide (grimace)",
                new() { ["MouthStretchLeft"] = 1f, ["MouthStretchRight"] = 1f }),
            Hold("upper_lip_raise", "Raise your upper lip, show upper teeth",
                new() { ["MouthUpperUpLeft"] = 1f, ["MouthUpperUpRight"] = 1f }),
            Hold("upper_lip_raise_left", "Raise your left upper lip only (Elvis sneer)",
                new() { ["MouthUpperUpLeft"] = 1f }),
            Hold("upper_lip_raise_right", "Raise your right upper lip only (Elvis sneer)",
                new() { ["MouthUpperUpRight"] = 1f }),
            Hold("lower_lip_down", "Pull your lower lip down, show lower teeth",
                new() { ["MouthLowerDownLeft"] = 1f, ["MouthLowerDownRight"] = 1f }),
            Hold("shrug", "Push your chin up, pout your lips",
                new() { ["MouthRaiserUpper"] = 1f, ["MouthShrugLower"] = 1f }),
            Hold("nose_sneer", "Wrinkle your nose / sneer", new() { ["NoseSneerLeft"] = 1f, ["NoseSneerRight"] = 1f }),
            Hold("cheek_puff", "Puff out both cheeks", new() { ["CheekPuffLeft"] = 1f, ["CheekPuffRight"] = 1f }),
            Hold("cheek_puff_left", "Puff out your left cheek only", new() { ["CheekPuffLeft"] = 1f }),
            Hold("cheek_puff_right", "Puff out your right cheek only", new() { ["CheekPuffRight"] = 1f }),
            Hold("cheek_suck", "Suck both cheeks in (fish face)",
                new() { ["CheekSuckLeft"] = 1f, ["CheekSuckRight"] = 1f }),
            Hold("tongue_out", "Stick out your tongue", new() { ["JawOpen"] = 0.45f, ["TongueOut"] = 1f }),
            Hold("tongue_up", "Tongue out, point it up",
                new() { ["JawOpen"] = 0.45f, ["TongueOut"] = 1f, ["TongueUp"] = 1f }),
            Hold("tongue_down", "Tongue out, point it down",
                new() { ["JawOpen"] = 0.45f, ["TongueOut"] = 1f, ["TongueDown"] = 1f }),
            Hold("tongue_left", "Tongue out, point it left",
                new() { ["JawOpen"] = 0.45f, ["TongueOut"] = 1f, ["TongueLeft"] = 1f }),
            Hold("tongue_right", "Tongue out, point it right",
                new() { ["JawOpen"] = 0.45f, ["TongueOut"] = 1f, ["TongueRight"] = 1f }),
            // The five tongue variants share the basic tongue-out pose. Their log IDs distinguish them.
            Hold("tongue_roll", "Tongue out, roll the sides up (do your best)",
                new() { ["JawOpen"] = 0.45f, ["TongueOut"] = 1f }),
            Hold("tongue_flat", "Tongue out, wide and flat (do your best)",
                new() { ["JawOpen"] = 0.45f, ["TongueOut"] = 1f }),
            Hold("tongue_squish", "Tongue out, narrow/squished (do your best)",
                new() { ["JawOpen"] = 0.45f, ["TongueOut"] = 1f }),
            Hold("tongue_twist_left", "Tongue out, twist it left (do your best)",
                new() { ["JawOpen"] = 0.45f, ["TongueOut"] = 1f }),
            Hold("tongue_twist_right", "Tongue out, twist it right (do your best)",
                new() { ["JawOpen"] = 0.45f, ["TongueOut"] = 1f }),
            Hold("smile_jaw_open", "Smile wide and hold your jaw open together",
                new() { ["MouthSmileLeft"] = 1f, ["MouthSmileRight"] = 1f, ["JawOpen"] = 1f }),
            Hold("pucker_jaw_open", "Pucker (kiss) with your jaw dropped open",
                new() { ["LipPucker"] = 1f, ["JawOpen"] = 1f }),
            Hold("frown_jaw_open", "Frown corners down with your jaw open",
                new() { ["MouthFrownLeft"] = 1f, ["MouthFrownRight"] = 1f, ["JawOpen"] = 1f }),
            Hold("smile_tongue_out", "Smile and stick your tongue out",
                new() { ["MouthSmileLeft"] = 1f, ["MouthSmileRight"] = 1f, ["TongueOut"] = 1f, ["JawOpen"] = 0.45f }),
        ],
        // Allow reading time because the overlay advances without a Ready button.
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
