using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using System;

namespace Baballonia.Services.Inference;

public class MatToFloatTensorConverter : IImageConverter
{
    private const float ByteScale = 1f / 255f;

    // The temporal eye collector has already separated the channels. Write them directly into
    // the model's planar NCHW buffer without merging them into an interleaved image first.
    public void ConvertPlanes(Mat[] channels, DenseTensor<float> tensor)
    {
        ValidateTensor(tensor, channels.Length);
        var height = tensor.Dimensions[2];
        var width = tensor.Dimensions[3];
        var destination = tensor.Buffer.Span;
        for (var i = 0; i < channels.Length; i++)
        {
            var plane = channels[i];
            if (plane.Rows != height || plane.Cols != width || plane.Channels() != 1)
                throw new ArgumentException("Each plane must match the model's spatial dimensions.", nameof(channels));
            WritePlane(plane, destination.Slice(i * height * width, height * width));
        }
    }

    public void Convert(Mat input, DenseTensor<float> outTensor)
    {
        var channels = input.Channels();
        ValidateTensor(outTensor, channels);
        var height = outTensor.Dimensions[2];
        var width = outTensor.Dimensions[3];
        var destination = outTensor.Buffer.Span;

        if (channels == 1 && input.Rows == height && input.Cols == width)
        {
            WritePlane(input, destination);
            return;
        }

        // Preserve float normalization before interpolation when a model needs resizing.
        using var normalized = input.Type() == MatType.CV_32FC(channels) ? null : new Mat();
        if (normalized != null)
            input.ConvertTo(normalized, MatType.CV_32FC(channels), ByteScale);
        using var resized = input.Rows == height && input.Cols == width ? null : new Mat();
        if (resized != null)
            Cv2.Resize(normalized ?? input, resized, new Size(width, height));

        var image = resized ?? normalized ?? input;
        for (var c = 0; c < channels; c++)
        {
            unsafe
            {
                fixed (float* ptr = destination.Slice(c * height * width, height * width))
                {
                    using var target = Mat.FromPixelData(height, width, MatType.CV_32FC1, (IntPtr)ptr);
                    Cv2.ExtractChannel(image, target, c);
                }
            }
        }
    }

    private static unsafe void WritePlane(Mat input, Span<float> destination)
    {
        // OpenCV writes into the tensor itself. Keep the non-owning Mat inside the pin.
        fixed (float* ptr = destination)
        {
            using var target = Mat.FromPixelData(input.Rows, input.Cols, MatType.CV_32FC1, (IntPtr)ptr);
            input.ConvertTo(target, MatType.CV_32FC1, input.Type() == MatType.CV_32FC1 ? 1f : ByteScale);
        }
    }

    private static void ValidateTensor(DenseTensor<float> tensor, int channels)
    {
        var dimensions = tensor.Dimensions;
        if (tensor.IsReversedStride || dimensions.Length != 4 || dimensions[0] != 1 || dimensions[1] != channels)
            throw new ArgumentException("Expected a single NCHW tensor matching the image channel count.", nameof(tensor));
    }
}
