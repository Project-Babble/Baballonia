using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using System;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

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
        var needsResize = input.Rows != height || input.Cols != width;

        if (channels == 1 && !needsResize)
        {
            WritePlane(input, destination[..(height * width)]);
            return;
        }

        // Preserve float normalization before interpolation when a model needs resizing.
        using var normalized = input.Type() == MatType.CV_32FC(channels) ? null : new Mat();
        if (normalized != null)
            input.ConvertTo(normalized, MatType.CV_32FC(channels), ByteScale);
        if (channels == 1)
        {
            // Resize directly into the only output plane, without another Mat and channel extraction.
            unsafe
            {
                fixed (float* ptr = destination)
                {
                    using var target = Mat.FromPixelData(height, width, MatType.CV_32FC1, (IntPtr)ptr);
                    Cv2.Resize(normalized ?? input, target, new Size(width, height));
                }
            }
            return;
        }
        using var resized = needsResize ? new Mat() : null;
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
        var type = input.Type();
        // Both pipelines supply Gray8 planes (contiguous or strided ROIs). Widen directly with SIMD,
        // avoiding a native Mat header and ConvertTo wrappers per plane (eight per eye update).
        if (type == MatType.CV_8UC1)
        {
            byte* source = input.DataPointer;
            fixed (float* target = destination)
            {
                if (input.IsContinuous())
                {
                    ConvertBytesToFloats(source, target, destination.Length);
                }
                else
                {
                    int rows = input.Rows;
                    int cols = input.Cols;
                    long step = input.Step();
                    for (int r = 0; r < rows; r++)
                        ConvertBytesToFloats(source + r * step, target + r * cols, cols);
                }
            }
            GC.KeepAlive(input);
            return;
        }

        if (type == MatType.CV_32FC1)
        {
            byte* source = input.DataPointer;
            fixed (float* target = destination)
            {
                if (input.IsContinuous())
                {
                    long bytes = (long)destination.Length * sizeof(float);
                    Buffer.MemoryCopy(source, target, bytes, bytes);
                }
                else
                {
                    int rows = input.Rows;
                    int cols = input.Cols;
                    long step = input.Step();
                    long rowBytes = (long)cols * sizeof(float);
                    for (int r = 0; r < rows; r++)
                        Buffer.MemoryCopy(source + r * step, target + r * cols, rowBytes, rowBytes);
                }
            }
            GC.KeepAlive(input);
            return;
        }

        // OpenCV handles other pixel formats.
        fixed (float* ptr = destination)
        {
            using var target = Mat.FromPixelData(input.Rows, input.Cols, MatType.CV_32FC1, (IntPtr)ptr);
            input.ConvertTo(target, MatType.CV_32FC1, ByteScale);
        }
    }

    internal static unsafe void WriteBytesToFloats(byte[] src, float* dst, int count)
    {
        fixed (byte* srcPtr = src)
            ConvertBytesToFloats(srcPtr, dst, count);
    }

    internal static unsafe void ConvertBytesToFloats(byte* src, float* dst, int count)
    {
        int i = 0;

        if (Avx512F.IsSupported)
        {
            var scale = Vector512.Create(ByteScale);
            for (; i <= count - 32; i += 32)
            {
                var p0 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector128.Load(src + i)));
                var p1 = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector128.Load(src + i + 16)));
                Vector512.Store(Avx512F.Multiply(p0, scale), dst + i);
                Vector512.Store(Avx512F.Multiply(p1, scale), dst + i + 16);
            }
            for (; i <= count - 16; i += 16)
            {
                var p = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(Vector128.Load(src + i)));
                Vector512.Store(Avx512F.Multiply(p, scale), dst + i);
            }
        }
        else if (Avx2.IsSupported)
        {
            var scale = Vector256.Create(ByteScale);
            for (; i <= count - 32; i += 32)
            {
                var p0 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(src + i));
                var p1 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(src + i + 8));
                var p2 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(src + i + 16));
                var p3 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(src + i + 24));
                Avx.Store(dst + i, Avx.Multiply(p0, scale));
                Avx.Store(dst + i + 8, Avx.Multiply(p1, scale));
                Avx.Store(dst + i + 16, Avx.Multiply(p2, scale));
                Avx.Store(dst + i + 24, Avx.Multiply(p3, scale));
            }
            for (; i <= count - 8; i += 8)
            {
                var p = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(src + i));
                Avx.Store(dst + i, Avx.Multiply(p, scale));
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            var scale = Vector128.Create(ByteScale);
            for (; i <= count - 16; i += 16)
            {
                var (lo16, hi16) = Vector128.Widen(Vector128.Load(src + i));
                var (q0, q1) = Vector128.Widen(lo16);
                var (q2, q3) = Vector128.Widen(hi16);
                Vector128.Store(Vector128.ConvertToSingle(q0.AsInt32()) * scale, dst + i);
                Vector128.Store(Vector128.ConvertToSingle(q1.AsInt32()) * scale, dst + i + 4);
                Vector128.Store(Vector128.ConvertToSingle(q2.AsInt32()) * scale, dst + i + 8);
                Vector128.Store(Vector128.ConvertToSingle(q3.AsInt32()) * scale, dst + i + 12);
            }
        }

        for (; i < count; i++)
            dst[i] = src[i] * ByteScale;
    }

    private static void ValidateTensor(DenseTensor<float> tensor, int channels)
    {
        var dimensions = tensor.Dimensions;
        if (tensor.IsReversedStride || dimensions.Length != 4 || dimensions[0] != 1 || dimensions[1] != channels)
            throw new ArgumentException("Expected a single NCHW tensor matching the image channel count.", nameof(tensor));
    }
}
