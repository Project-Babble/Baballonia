using Baballonia.Services.events;
using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.VideoSources;

namespace Baballonia.Services.Inference;

public class FaceProcessingPipeline(IFacePipelineEventBus facePipelineEventBus) : DefaultProcessingPipeline
{
    public override float[]? RunUpdate()
    {
        // Without a raw-frame consumer, let the transformer crop before converting
        // BGR to gray. Preserve the existing grayscale input for custom transformers
        // and red-channel settings, which interpret a color input differently.
        var cropFirst = VideoSource is SingleCameraSource &&
            ImageTransformer is ImageTransformer { Transformation.UseRedChannel: false } &&
            facePipelineEventBus is FacePipelineEventBus bus &&
            !bus.HasSubscribers<FacePipelineEvents.NewFrameEvent>();
        using var frame = VideoSource?.GetFrame(cropFirst ? null : ColorType.Gray8);
        if (frame == null)
            return null;

        // Event handlers borrow Mats synchronously and must copy anything they retain.
        if (!cropFirst)
            facePipelineEventBus.Publish(new FacePipelineEvents.NewFrameEvent(frame));

        // Crop and scale once, directly to the active face model's input resolution.
        if (ImageTransformer is ImageTransformer transformer && InferenceService is DefaultInferenceRunner runner)
            transformer.TargetSize = runner.InputSize;
        using var transformed = ImageTransformer?.Apply(frame);
        if (transformed == null)
            return null;

        facePipelineEventBus.Publish(new FacePipelineEvents.NewTransformedFrameEvent(transformed));
        if (InferenceService == null)
            return null;

        ImageConverter?.Convert(transformed, InferenceService.GetInputTensor());
        var inferenceResult = RunInference();
        if (inferenceResult != null)
            facePipelineEventBus.Publish(new FacePipelineEvents.NewFilteredResultEvent(inferenceResult));

        return inferenceResult;
    }
}
