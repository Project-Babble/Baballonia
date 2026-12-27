using Baballonia.Services.events;
using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.VideoSources;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using System;

namespace Baballonia.Services.Inference;

public class EyeProcessingPipeline(IEyePipelineEventBus eyePipelineEventBus) : DefaultProcessingPipeline
{
    private struct EyePairTransformState
    {
        public FastCorruptionDetector.FastCorruptionDetector Detector;
        public DualImageTransformer Transformer;
        public bool NeedsTransform;
        public bool LeftUpdated;
        public bool RightUpdated;
    }

    private readonly FastCorruptionDetector.FastCorruptionDetector _fastCorruptionDetector = new();
    private readonly ImageCollector _imageCollector = new();
    private volatile bool _stabilizeEyes = true;

    public bool StabilizeEyes
    {
        get => _stabilizeEyes;
        set => _stabilizeEyes = value;
    }

    internal void ResetHistory()
    {
        _imageCollector.Reset();
        _fastCorruptionDetector.ResetPairCache();
        if (ImageTransformer is DualImageTransformer dual)
            dual.ResetCache();
    }

    public override float[]? RunUpdate()
    {
        var bus = eyePipelineEventBus as EyePipelineEventBus;
        var hasRawSubscribers = bus == null || bus.HasSubscribers<EyePipelineEvents.NewFrameEvent>();
        var hasTransformedFrameSubscribers = bus == null || bus.HasSubscribers<EyePipelineEvents.NewTransformedFrameEvent>();
        var hasTransformedPlanesSubscribers = bus != null && bus.HasSubscribers<EyePipelineEvents.NewTransformedPlanesEvent>();

        Mat[]? planes = null;
        bool tensorWritten = false;
        var videoSource = VideoSource;
        if (videoSource is DualCameraSource dualSource &&
            ImageTransformer is DualImageTransformer dualTransformer &&
            !hasRawSubscribers)
        {
            var state = new EyePairTransformState
            {
                Detector = _fastCorruptionDetector,
                Transformer = dualTransformer,
                NeedsTransform = InferenceService != null || hasTransformedFrameSubscribers || hasTransformedPlanesSubscribers,
                LeftUpdated = true,
                RightUpdated = true
            };

            var transformedOk = dualSource.WithEyePair(
                ColorType.Gray8,
                ref state,
                static (ref EyePairTransformState s, Mat left, Mat right, long leftKey, long rightKey) =>
                {
                    if (s.Detector.IsCorruptedPair(left, right, leftKey, rightKey).isCorrupted)
                        return false;

                    if (!s.NeedsTransform)
                        return false;

                    return s.Transformer.ApplyPair(left, right, leftKey, rightKey, out s.LeftUpdated, out s.RightUpdated);
                });

            if (!transformedOk)
                return null;

            if (hasTransformedPlanesSubscribers)
                eyePipelineEventBus.Publish(new EyePipelineEvents.NewTransformedPlanesEvent(
                    dualTransformer.LeftPlane, dualTransformer.RightPlane));

            if (hasTransformedFrameSubscribers)
            {
                var preview = dualTransformer.MergePlanesIntoPreview();
                eyePipelineEventBus.Publish(new EyePipelineEvents.NewTransformedFrameEvent(preview)
                    { HasStaleEye = dualSource.HasStaleEye });
            }

            if (InferenceService == null)
                return null;

            var inputTensor = InferenceService.GetInputTensor();
            if (ImageConverter is MatToFloatTensorConverter &&
                CanCollectToTensor(dualTransformer.LeftPlane, dualTransformer.RightPlane, inputTensor))
            {
                if (!_imageCollector.CollectAndWriteTensor(
                        dualTransformer.LeftPlane,
                        dualTransformer.RightPlane,
                        inputTensor,
                        state.LeftUpdated,
                        state.RightUpdated))
                    return null;
                tensorWritten = true;
            }
            else
            {
                planes = _imageCollector.CollectPlanes(dualTransformer.LeftPlane, dualTransformer.RightPlane,
                    state.LeftUpdated, state.RightUpdated);
            }
        }
        else
        {
            var frame = videoSource?.GetFrame(ColorType.Gray8);
            if (frame == null)
                return null;

            try
            {
                if (_fastCorruptionDetector.IsCorrupted(frame).isCorrupted)
                    return null;

                if (hasRawSubscribers)
                    eyePipelineEventBus.Publish(new EyePipelineEvents.NewFrameEvent(frame));

                if (InferenceService == null && !hasTransformedFrameSubscribers && !hasTransformedPlanesSubscribers)
                    return null;

                if (ImageTransformer is DualImageTransformer dual)
                {
                    if (!dual.ApplyPlanes(frame)) return null;

                    if (hasTransformedPlanesSubscribers)
                        eyePipelineEventBus.Publish(new EyePipelineEvents.NewTransformedPlanesEvent(
                            dual.LeftPlane, dual.RightPlane));

                    // Inference consumes planar data. Only pack the pair for a recording/calibration subscriber.
                    if (hasTransformedFrameSubscribers)
                    {
                        var preview = dual.MergePlanesIntoPreview();
                        eyePipelineEventBus.Publish(new EyePipelineEvents.NewTransformedFrameEvent(preview)
                            { HasStaleEye = videoSource is DualCameraSource { HasStaleEye: true } });
                    }

                    if (InferenceService == null)
                        return null;

                    var inputTensor = InferenceService.GetInputTensor();
                    if (ImageConverter is MatToFloatTensorConverter &&
                        CanCollectToTensor(dual.LeftPlane, dual.RightPlane, inputTensor))
                    {
                        if (!_imageCollector.CollectAndWriteTensor(
                                dual.LeftPlane,
                                dual.RightPlane,
                                inputTensor,
                                freshLeft: true,
                                freshRight: true))
                            return null;
                        tensorWritten = true;
                    }
                    else
                    {
                        planes = _imageCollector.CollectPlanes(dual.LeftPlane, dual.RightPlane);
                    }
                }
                else
                {
                    using var transformed = ImageTransformer?.Apply(frame);
                    if (transformed == null) return null;
                    if (hasTransformedFrameSubscribers)
                        eyePipelineEventBus.Publish(new EyePipelineEvents.NewTransformedFrameEvent(transformed)
                            { HasStaleEye = videoSource is DualCameraSource { HasStaleEye: true } });
                    if (InferenceService == null)
                        return null;
                    planes = _imageCollector.CollectPlanes(transformed);
                }
            }
            finally
            {
                if (videoSource is SingleCameraSource scs)
                    scs.ReleaseFrame(frame);
                else
                    frame.Dispose();
            }
        }

        if (InferenceService == null)
            return null;

        if (!tensorWritten)
        {
            if (planes == null)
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
        }

        var inferenceResult = RunInference();
        if (inferenceResult == null)
            return null;

        if (InferenceService is DefaultInferenceRunner && inferenceResult.Length == Utils.EyeRawExpressions)
            ProcessRawEyeExpressionsInPlace(inferenceResult, StabilizeEyes);
        else
            inferenceResult = ProcessRawEyeExpressions(inferenceResult, StabilizeEyes) ?? inferenceResult;

        eyePipelineEventBus.Publish(new EyePipelineEvents.NewFilteredResultEvent(inferenceResult));

        return inferenceResult;
    }

    private static bool CanCollectToTensor(Mat left, Mat right, DenseTensor<float> tensor)
    {
        var dims = tensor.Dimensions;
        return !tensor.IsReversedStride &&
               dims.Length == 4 &&
               dims[0] == 1 &&
               dims[1] == 8 &&
               left.Type() == MatType.CV_8UC1 &&
               right.Type() == MatType.CV_8UC1 &&
               !left.Empty() &&
               !right.Empty() &&
               left.Rows == dims[2] &&
               left.Cols == dims[3] &&
               right.Rows == dims[2] &&
               right.Cols == dims[3];
    }

    internal static void ProcessRawEyeExpressionsInPlace(float[] arKitExpressions, bool stabilizeEyes)
    {
        if (arKitExpressions.Length < Utils.EyeRawExpressions)
            return;

        ComputeEyeExpressions(arKitExpressions, stabilizeEyes,
            out var rightEyeYawCorrected, out var eyeY, out var rightLid,
            out var leftEyeYawCorrected, out var leftLid);

        // The stable eye model predicts the right eye first. OSC expects left X, Y, lid first.
        arKitExpressions[0] = rightEyeYawCorrected;
        arKitExpressions[1] = eyeY;
        arKitExpressions[2] = rightLid;
        arKitExpressions[3] = leftEyeYawCorrected;
        arKitExpressions[4] = eyeY;
        arKitExpressions[5] = leftLid;
    }

    internal static float[]? ProcessRawEyeExpressions(float[] arKitExpressions, bool stabilizeEyes)
    {
        if (arKitExpressions.Length < Utils.EyeRawExpressions)
            return null;

        ComputeEyeExpressions(arKitExpressions, stabilizeEyes,
            out var rightEyeYawCorrected, out var eyeY, out var rightLid,
            out var leftEyeYawCorrected, out var leftLid);

        // The stable eye model predicts the right eye first. OSC expects left X, Y, lid first.
        return [rightEyeYawCorrected, eyeY, rightLid, leftEyeYawCorrected, eyeY, leftLid];
    }

    private static void ComputeEyeExpressions(
        float[] arKitExpressions,
        bool stabilizeEyes,
        out float rightEyeYawCorrected,
        out float eyeY,
        out float rightLid,
        out float leftEyeYawCorrected,
        out float leftLid)
    {
        const float mulV = 2.0f;
        const float mulY = 2.0f;

        var leftPitch = arKitExpressions[0] * mulY - mulY / 2;
        var leftYaw = arKitExpressions[1] * mulV - mulV / 2;
        leftLid = 1 - arKitExpressions[2];

        var rightPitch = arKitExpressions[3] * mulY - mulY / 2;
        var rightYaw = arKitExpressions[4] * mulV - mulV / 2;
        rightLid = 1 - arKitExpressions[5];

        // During a full blink neither lid can supply a weight. Keep OSC gaze finite.
        var lidSum = leftLid + rightLid;
        eyeY = lidSum > 1e-6f
            ? (leftPitch * leftLid + rightPitch * rightLid) / lidSum
            : (leftPitch + rightPitch) / 2.0f;

        leftEyeYawCorrected = rightYaw * (1 - leftLid) + leftYaw * leftLid;
        rightEyeYawCorrected = leftYaw * (1 - rightLid) + rightYaw * rightLid;

        if (stabilizeEyes)
        {
            var rawConvergence = (rightEyeYawCorrected - leftEyeYawCorrected) / 2.0f;
            var convergence = Math.Max(rawConvergence, 0.0f); // We clamp the value here to avoid accidental divergence, as the model sometimes decides that's a thing

            var averagedYaw = (rightEyeYawCorrected + leftEyeYawCorrected) / 2.0f;

            leftEyeYawCorrected = averagedYaw - convergence;
            rightEyeYawCorrected = averagedYaw + convergence;
        }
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
