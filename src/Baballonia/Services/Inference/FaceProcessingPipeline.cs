using Baballonia.Services.events;
using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.VideoSources;
using OpenCvSharp;

namespace Baballonia.Services.Inference;

public class FaceProcessingPipeline(IFacePipelineEventBus facePipelineEventBus) : DefaultProcessingPipeline
{
    private Mat? _transformed;

    public override float[]? RunUpdate()
    {
        var bus = facePipelineEventBus as FacePipelineEventBus;
        var hasRawSubscribers = bus == null || bus.HasSubscribers<FacePipelineEvents.NewFrameEvent>();
        var hasTransformedSubscribers = bus == null || bus.HasSubscribers<FacePipelineEvents.NewTransformedFrameEvent>();

        // Without a raw-frame consumer, let the transformer crop before converting
        // BGR to gray. Preserve the existing grayscale input for custom transformers
        // and red-channel settings, which interpret a color input differently.
        var videoSource = VideoSource;
        var cropFirst = videoSource is SingleCameraSource &&
            ImageTransformer is ImageTransformer { Transformation.UseRedChannel: false } &&
            !hasRawSubscribers;
        var frame = videoSource?.GetFrame(cropFirst ? null : ColorType.Gray8);
        if (frame == null)
            return null;

        try
        {
            // Event handlers borrow Mats synchronously and must copy anything they retain.
            if (!cropFirst && hasRawSubscribers)
                facePipelineEventBus.Publish(new FacePipelineEvents.NewFrameEvent(frame));

            if (InferenceService == null && !hasTransformedSubscribers)
                return null;

            if (ImageTransformer is ImageTransformer transformer)
            {
                // Crop and scale once, directly to the active face model's input resolution.
                if (InferenceService is DefaultInferenceRunner runner)
                    transformer.TargetSize = runner.InputSize;

                if (!hasTransformedSubscribers &&
                    InferenceService != null &&
                    ImageConverter is MatToFloatTensorConverter &&
                    transformer.TryApplyToTensor(frame, InferenceService.GetInputTensor(), null))
                {
                    // Fused 1-pass crop + grayscale + gamma + flip + bilinear resize + tensor write complete.
                }
                else
                {
                    _transformed ??= new Mat();
                    if (!transformer.ApplyInto(frame, _transformed))
                        return null;

                    if (hasTransformedSubscribers)
                    {
                        try
                        {
                            facePipelineEventBus.Publish(new FacePipelineEvents.NewTransformedFrameEvent(_transformed));
                        }
                        catch
                        {
                            _transformed.Dispose();
                            _transformed = null;
                            throw;
                        }
                    }

                    if (InferenceService == null)
                        return null;

                    ImageConverter?.Convert(_transformed, InferenceService.GetInputTensor());
                }
            }
            else
            {
                using var transformed = ImageTransformer?.Apply(frame);
                if (transformed == null)
                    return null;

                if (hasTransformedSubscribers)
                    facePipelineEventBus.Publish(new FacePipelineEvents.NewTransformedFrameEvent(transformed));
                if (InferenceService == null)
                    return null;

                ImageConverter?.Convert(transformed, InferenceService.GetInputTensor());
            }
        }
        finally
        {
            if (videoSource is SingleCameraSource scs)
                scs.ReleaseFrame(frame);
            else
                frame.Dispose();
        }

        var inferenceResult = RunInference();
        if (inferenceResult != null)
            facePipelineEventBus.Publish(new FacePipelineEvents.NewFilteredResultEvent(inferenceResult));

        return inferenceResult;
    }

    public override void Dispose()
    {
        lock (SyncRoot)
        {
            if (IsDisposed) return;
            _transformed?.Dispose();
            _transformed = null;
            base.Dispose();
        }
    }
}
