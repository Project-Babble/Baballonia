using Baballonia.Services.events;
using Baballonia.Services.Inference.Enums;

namespace Baballonia.Services.Inference;

public class FaceProcessingPipeline(IFacePipelineEventBus facePipelineEventBus) : DefaultProcessingPipeline
{
    public override float[]? RunUpdate()
    {
        using var frame = VideoSource?.GetFrame(ColorType.Gray8);
        if (frame == null)
            return null;

        // Event handlers borrow Mats synchronously and must copy anything they retain.
        facePipelineEventBus.Publish(new FacePipelineEvents.NewFrameEvent(frame));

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
