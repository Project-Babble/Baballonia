using Baballonia.Services.events;
using Baballonia.Services.Inference.Enums;
using System;

namespace Baballonia.Services.Inference;

public class EyeProcessingPipeline(IEyePipelineEventBus eyePipelineEventBus) : DefaultProcessingPipeline
{
    private readonly FastCorruptionDetector.FastCorruptionDetector _fastCorruptionDetector = new();
    private readonly ImageCollector _imageCollector = new();

    public bool StabilizeEyes { get; set; } = true;

    internal void ResetHistory() => _imageCollector.Reset();

    public override float[]? RunUpdate()
    {
        using var frame = VideoSource?.GetFrame(ColorType.Gray8);
        if (frame == null)
            return null;

        if (_fastCorruptionDetector.IsCorrupted(frame).isCorrupted)
            return null;

        eyePipelineEventBus.Publish(new EyePipelineEvents.NewFrameEvent(frame));

        OpenCvSharp.Mat[]? planes;
        if (ImageTransformer is DualImageTransformer dual)
        {
            if (!dual.ApplyPlanes(frame)) return null;
            // Inference consumes planar data. Only pack the pair for a visible
            // preview or a recording/calibration subscriber.
            if (eyePipelineEventBus is not EyePipelineEventBus bus ||
                bus.HasSubscribers<EyePipelineEvents.NewTransformedFrameEvent>())
            {
                using var preview = dual.MergePlanes();
                eyePipelineEventBus.Publish(new EyePipelineEvents.NewTransformedFrameEvent(preview)
                    { HasStaleEye = VideoSource is DualCameraSource { HasStaleEye: true } });
            }
            planes = _imageCollector.CollectPlanes(dual.LeftPlane, dual.RightPlane);
        }
        else
        {
            using var transformed = ImageTransformer?.Apply(frame);
            if (transformed == null) return null;
            eyePipelineEventBus.Publish(new EyePipelineEvents.NewTransformedFrameEvent(transformed)
                { HasStaleEye = VideoSource is DualCameraSource { HasStaleEye: true } });
            planes = _imageCollector.CollectPlanes(transformed);
        }
        if (planes == null || InferenceService == null)
            return null;

        var tensor = InferenceService.GetInputTensor();
        if (ImageConverter is MatToFloatTensorConverter converter &&
            tensor.Dimensions.Length == 4 && tensor.Dimensions[1] == planes.Length &&
            tensor.Dimensions[2] == planes[0].Rows && tensor.Dimensions[3] == planes[0].Cols)
        {
            // Write NCHW directly, without packing the history into an interleaved image.
            converter.ConvertPlanes(planes, tensor);
        }
        else if (ImageConverter != null)
        {
            using var collected = ImageCollector.Merge(planes);
            ImageConverter.Convert(collected, tensor);
        }

        var inferenceResult = RunInference();
        if (inferenceResult == null)
            return null;

        inferenceResult = ProcessRawEyeExpressions(inferenceResult, StabilizeEyes) ?? inferenceResult;

        eyePipelineEventBus.Publish(new EyePipelineEvents.NewFilteredResultEvent(inferenceResult));

        return inferenceResult;
    }

    internal static float[]? ProcessRawEyeExpressions(float[] arKitExpressions, bool stabilizeEyes)
    {
        if (arKitExpressions.Length < Utils.EyeRawExpressions)
            return null;

        const float mulV = 2.0f;
        const float mulY = 2.0f;

        var leftPitch = arKitExpressions[0] * mulY - mulY / 2;
        var leftYaw = arKitExpressions[1] * mulV - mulV / 2;
        var leftLid = 1 - arKitExpressions[2];

        var rightPitch = arKitExpressions[3] * mulY - mulY / 2;
        var rightYaw = arKitExpressions[4] * mulV - mulV / 2;
        var rightLid = 1 - arKitExpressions[5];

        // During a full blink neither lid can supply a weight. Keep OSC gaze finite.
        var lidSum = leftLid + rightLid;
        var eyeY = lidSum > 1e-6f
            ? (leftPitch * leftLid + rightPitch * rightLid) / lidSum
            : (leftPitch + rightPitch) / 2.0f;

        var leftEyeYawCorrected = rightYaw * (1 - leftLid) + leftYaw * leftLid;
        var rightEyeYawCorrected = leftYaw * (1 - rightLid) + rightYaw * rightLid;

        if (stabilizeEyes)
        {
            var rawConvergence = (rightEyeYawCorrected - leftEyeYawCorrected) / 2.0f;
            var convergence = Math.Max(rawConvergence, 0.0f); // We clamp the value here to avoid accidental divergence, as the model sometimes decides that's a thing

            var averagedYaw = (rightEyeYawCorrected + leftEyeYawCorrected) / 2.0f;

            leftEyeYawCorrected = averagedYaw - convergence;
            rightEyeYawCorrected = averagedYaw + convergence;
        }

        // The stable eye model predicts the right eye first. OSC expects left X, Y, lid first.
        return [rightEyeYawCorrected, eyeY, rightLid, leftEyeYawCorrected, eyeY, leftLid];
    }


    public override void Dispose()
    {
        lock (SyncRoot)
        {
            if (IsDisposed) return;
            _fastCorruptionDetector.Dispose();
            _imageCollector.Dispose();
            base.Dispose();
        }
    }
}
