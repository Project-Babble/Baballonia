using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using System;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Baballonia.Services.Inference;

public sealed class ImageCollector : IImageTransformer, IDisposable
{
    private const int HistoryLength = 4;
    private const int PlaneCount = HistoryLength * 2;
    private const float ByteScale = 1f / 255f;

    private readonly byte[]?[] _bytePlanes = new byte[PlaneCount][];
    private Mat[]? _planes;
    private Mat? _extractLeft;
    private Mat? _extractRight;
    private Size _frameSize;
    private int _frames;

    public Mat? Apply(Mat image)
    {
        var planes = CollectPlanes(image);
        return planes == null ? null : Merge(planes);
    }

    // Fast eye inference path: maintains 8 managed byte[] history planes with O(1) rotation,
    // 4-bank histogram equalization, fused byte+float LUT writes for planes 0..1, and direct SIMD
    // byte-to-float conversion for historical planes 2..7 — eliminating native Mat overhead.
    internal unsafe bool CollectAndWriteTensor(
        Mat leftEye,
        Mat rightEye,
        DenseTensor<float> tensor,
        bool freshLeft = true,
        bool freshRight = true)
    {
        leftEye.ThrowIfDisposed();
        rightEye.ThrowIfDisposed();

        int rows = leftEye.Rows;
        int cols = leftEye.Cols;
        var size = new Size(cols, rows);
        if (_frames != 0 && size != _frameSize)
            Reset();
        _frameSize = size;

        int pixelCount = rows * cols;
        EnsureBytePlanes(pixelCount);

        var rightPlane = _bytePlanes[PlaneCount - 2]!;
        var leftPlane = _bytePlanes[PlaneCount - 1]!;

        // Preserve the original warm-up: first inference uses frames 5, 4, 3 and 2.
        if (_frames < HistoryLength)
        {
            if (!freshRight && _frames > 0)
                Buffer.BlockCopy(_bytePlanes[0]!, 0, rightPlane, 0, pixelCount);
            else
                EqualizeHistToBytes(rightEye, rightPlane, null);

            if (!freshLeft && _frames > 0)
                Buffer.BlockCopy(_bytePlanes[1]!, 0, leftPlane, 0, pixelCount);
            else
                EqualizeHistToBytes(leftEye, leftPlane, null);

            RotateBytePlanes(rightPlane, leftPlane);
            _frames++;
            return false;
        }

        var destination = tensor.Buffer.Span;
        fixed (float* tensorBase = destination)
        {
            if (!freshRight)
            {
                Buffer.BlockCopy(_bytePlanes[0]!, 0, rightPlane, 0, pixelCount);
                MatToFloatTensorConverter.WriteBytesToFloats(rightPlane, tensorBase, pixelCount);
            }
            else
            {
                EqualizeHistToBytes(rightEye, rightPlane, tensorBase);
            }

            float* leftTensor = tensorBase + pixelCount;
            if (!freshLeft)
            {
                Buffer.BlockCopy(_bytePlanes[1]!, 0, leftPlane, 0, pixelCount);
                MatToFloatTensorConverter.WriteBytesToFloats(leftPlane, leftTensor, pixelCount);
            }
            else
            {
                EqualizeHistToBytes(leftEye, leftPlane, leftTensor);
            }

            RotateBytePlanes(rightPlane, leftPlane);

            for (int p = 2; p < PlaneCount; p++)
            {
                MatToFloatTensorConverter.WriteBytesToFloats(
                    _bytePlanes[p]!,
                    tensorBase + p * pixelCount,
                    pixelCount);
            }
        }

        return true;
    }

    // The stable model consumes four pairs, newest first, right before left.
    // These planes stay owned by the collector and are reused on the next call.
    internal Mat[]? CollectPlanes(Mat image)
    {
        _extractRight ??= new Mat();
        _extractLeft ??= new Mat();
        using var input = InputArray.Create(image);
        Cv2.ExtractChannel(input, _extractRight, 1);
        Cv2.ExtractChannel(input, _extractLeft, 0);
        return CollectPlanesInternal(_extractLeft, _extractRight, image.Size(), freshLeft: true, freshRight: true);
    }

    internal Mat[]? CollectPlanes(Mat leftSource, Mat rightSource, bool freshLeft = true, bool freshRight = true)
    {
        leftSource.ThrowIfDisposed();
        rightSource.ThrowIfDisposed();
        return CollectPlanesInternal(leftSource, rightSource, leftSource.Size(), freshLeft, freshRight);
    }

    private unsafe Mat[]? CollectPlanesInternal(Mat leftSource, Mat rightSource, Size size, bool freshLeft, bool freshRight)
    {
        if (_frames != 0 && size != _frameSize)
            Reset();
        _frameSize = size;

        int pixelCount = size.Width * size.Height;
        if (leftSource.Type() == MatType.CV_8UC1 && rightSource.Type() == MatType.CV_8UC1 && pixelCount > 0)
        {
            EnsureBytePlanes(pixelCount);

            var rightPlane = _bytePlanes[PlaneCount - 2]!;
            var leftPlane = _bytePlanes[PlaneCount - 1]!;

            if (!freshRight && _frames > 0)
                Buffer.BlockCopy(_bytePlanes[0]!, 0, rightPlane, 0, pixelCount);
            else
                EqualizeHistToBytes(rightSource, rightPlane, null);

            if (!freshLeft && _frames > 0)
                Buffer.BlockCopy(_bytePlanes[1]!, 0, leftPlane, 0, pixelCount);
            else
                EqualizeHistToBytes(leftSource, leftPlane, null);

            RotateBytePlanes(rightPlane, leftPlane);

            // Preserve the original warm-up: first inference uses frames 5, 4, 3 and 2.
            if (_frames < HistoryLength)
            {
                _frames++;
                return null;
            }

            return SyncMatPlanesFromBytes(size);
        }

        // Fallback for non-CV_8UC1 or empty inputs.
        var planes = EnsureMatPlanes();
        var rightMat = planes[^2];
        var leftMat = planes[^1];

        if (!freshRight && _frames > 0)
            planes[0].CopyTo(rightMat);
        else
            Cv2.EqualizeHist(rightSource, rightMat);

        if (!freshLeft && _frames > 0)
            planes[1].CopyTo(leftMat);
        else
            Cv2.EqualizeHist(leftSource, leftMat);

        Array.Copy(planes, 0, planes, 2, planes.Length - 2);
        planes[0] = rightMat;
        planes[1] = leftMat;

        if (_frames < HistoryLength)
        {
            _frames++;
            return null;
        }

        return planes;
    }

    private void EnsureBytePlanes(int pixelCount)
    {
        if (_bytePlanes[0] != null && _bytePlanes[0]!.Length >= pixelCount)
            return;

        for (int i = 0; i < PlaneCount; i++)
        {
            if (_bytePlanes[i] == null || _bytePlanes[i]!.Length < pixelCount)
                _bytePlanes[i] = new byte[pixelCount];
        }
    }

    private void RotateBytePlanes(byte[] rightPlane, byte[] leftPlane)
    {
        _bytePlanes[7] = _bytePlanes[5];
        _bytePlanes[6] = _bytePlanes[4];
        _bytePlanes[5] = _bytePlanes[3];
        _bytePlanes[4] = _bytePlanes[2];
        _bytePlanes[3] = _bytePlanes[1];
        _bytePlanes[2] = _bytePlanes[0];
        _bytePlanes[1] = leftPlane;
        _bytePlanes[0] = rightPlane;
    }

    private Mat[] EnsureMatPlanes()
    {
        if (_planes != null)
            return _planes;

        var planes = new Mat[PlaneCount];
        for (int i = 0; i < PlaneCount; i++)
            planes[i] = new Mat();
        _planes = planes;
        return planes;
    }

    private unsafe Mat[] SyncMatPlanesFromBytes(Size size)
    {
        var planes = EnsureMatPlanes();
        int rows = size.Height;
        int cols = size.Width;
        int pixelCount = rows * cols;

        for (int i = 0; i < PlaneCount; i++)
        {
            var mat = planes[i];
            mat.Create(rows, cols, MatType.CV_8UC1);
            fixed (byte* src = _bytePlanes[i]!)
            {
                if (mat.IsContinuous())
                {
                    Buffer.MemoryCopy(src, mat.DataPointer, pixelCount, pixelCount);
                }
                else
                {
                    long step = mat.Step();
                    byte* dst = mat.DataPointer;
                    for (int r = 0; r < rows; r++)
                        Buffer.MemoryCopy(src + r * cols, dst + r * step, cols, cols);
                }
            }
            GC.KeepAlive(mat);
        }

        return planes;
    }

    // Matches OpenCV's cv::equalizeHist for CV_8UC1 using a 4-bank histogram (eliminating
    // store-to-load forwarding stalls on dark IR frames) and optionally fusing the float tensor write.
    private static unsafe void EqualizeHistToBytes(Mat src, byte[] dstBytes, float* dstFloats)
    {
        int rows = src.Rows;
        int cols = src.Cols;
        int total = rows * cols;
        if (total == 0)
            return;

        int* h0 = stackalloc int[1024];
        new Span<int>(h0, 1024).Clear();
        int* h1 = h0 + 256;
        int* h2 = h0 + 512;
        int* h3 = h0 + 768;

        byte* srcBase = src.DataPointer;
        bool contiguous = src.IsContinuous();

        if (contiguous)
        {
            int i = 0;
            for (; i <= total - 4; i += 4)
            {
                h0[srcBase[i]]++;
                h1[srcBase[i + 1]]++;
                h2[srcBase[i + 2]]++;
                h3[srcBase[i + 3]]++;
            }
            for (; i < total; i++)
                h0[srcBase[i]]++;
        }
        else
        {
            long srcStep = src.Step();
            for (int r = 0; r < rows; r++)
            {
                byte* s = srcBase + r * srcStep;
                int c = 0;
                for (; c <= cols - 4; c += 4)
                {
                    h0[s[c]]++;
                    h1[s[c + 1]]++;
                    h2[s[c + 2]]++;
                    h3[s[c + 3]]++;
                }
                for (; c < cols; c++)
                    h0[s[c]]++;
            }
        }

        // Merge the 4 histogram banks into h0.
        if (Avx2.IsSupported)
        {
            for (int b = 0; b < 256; b += 8)
            {
                var v0 = Avx.LoadVector256(h0 + b);
                var v1 = Avx.LoadVector256(h1 + b);
                var v2 = Avx.LoadVector256(h2 + b);
                var v3 = Avx.LoadVector256(h3 + b);
                Avx.Store(h0 + b, Avx2.Add(Avx2.Add(v0, v1), Avx2.Add(v2, v3)));
            }
        }
        else
        {
            for (int b = 0; b < 256; b++)
                h0[b] += h1[b] + h2[b] + h3[b];
        }

        int first = 0;
        while (first < 256 && h0[first] == 0)
            first++;

        if (first == 256)
        {
            GC.KeepAlive(src);
            return;
        }

        if (h0[first] == total)
        {
            byte fill = (byte)first;
            dstBytes.AsSpan(0, total).Fill(fill);
            if (dstFloats != null)
                new Span<float>(dstFloats, total).Fill(fill * ByteScale);
            GC.KeepAlive(src);
            return;
        }

        byte* lut = stackalloc byte[256];
        lut[first] = 0;
        float scale = 255f / (total - h0[first]);
        int sum = 0;
        for (int i = first + 1; i < 256; i++)
        {
            sum += h0[i];
            lut[i] = (byte)Math.Clamp((int)MathF.Round(sum * scale, MidpointRounding.ToEven), 0, 255);
        }

        fixed (byte* dstBase = dstBytes)
        {
            if (dstFloats != null)
            {
                float* floatLut = stackalloc float[256];
                for (int i = first; i < 256; i++)
                    floatLut[i] = lut[i] * ByteScale;

                if (contiguous)
                {
                    int i = 0;
                    for (; i <= total - 4; i += 4)
                    {
                        byte s0 = srcBase[i];
                        byte s1 = srcBase[i + 1];
                        byte s2 = srcBase[i + 2];
                        byte s3 = srcBase[i + 3];
                        dstBase[i] = lut[s0];
                        dstBase[i + 1] = lut[s1];
                        dstBase[i + 2] = lut[s2];
                        dstBase[i + 3] = lut[s3];
                        dstFloats[i] = floatLut[s0];
                        dstFloats[i + 1] = floatLut[s1];
                        dstFloats[i + 2] = floatLut[s2];
                        dstFloats[i + 3] = floatLut[s3];
                    }
                    for (; i < total; i++)
                    {
                        byte s = srcBase[i];
                        dstBase[i] = lut[s];
                        dstFloats[i] = floatLut[s];
                    }
                }
                else
                {
                    long srcStep = src.Step();
                    for (int r = 0; r < rows; r++)
                    {
                        byte* s = srcBase + r * srcStep;
                        byte* d = dstBase + r * cols;
                        float* df = dstFloats + r * cols;
                        int c = 0;
                        for (; c <= cols - 4; c += 4)
                        {
                            byte s0 = s[c];
                            byte s1 = s[c + 1];
                            byte s2 = s[c + 2];
                            byte s3 = s[c + 3];
                            d[c] = lut[s0];
                            d[c + 1] = lut[s1];
                            d[c + 2] = lut[s2];
                            d[c + 3] = lut[s3];
                            df[c] = floatLut[s0];
                            df[c + 1] = floatLut[s1];
                            df[c + 2] = floatLut[s2];
                            df[c + 3] = floatLut[s3];
                        }
                        for (; c < cols; c++)
                        {
                            byte sv = s[c];
                            d[c] = lut[sv];
                            df[c] = floatLut[sv];
                        }
                    }
                }
            }
            else
            {
                if (contiguous)
                {
                    int i = 0;
                    for (; i <= total - 4; i += 4)
                    {
                        dstBase[i] = lut[srcBase[i]];
                        dstBase[i + 1] = lut[srcBase[i + 1]];
                        dstBase[i + 2] = lut[srcBase[i + 2]];
                        dstBase[i + 3] = lut[srcBase[i + 3]];
                    }
                    for (; i < total; i++)
                        dstBase[i] = lut[srcBase[i]];
                }
                else
                {
                    long srcStep = src.Step();
                    for (int r = 0; r < rows; r++)
                    {
                        byte* s = srcBase + r * srcStep;
                        byte* d = dstBase + r * cols;
                        int c = 0;
                        for (; c <= cols - 4; c += 4)
                        {
                            d[c] = lut[s[c]];
                            d[c + 1] = lut[s[c + 1]];
                            d[c + 2] = lut[s[c + 2]];
                            d[c + 3] = lut[s[c + 3]];
                        }
                        for (; c < cols; c++)
                            d[c] = lut[s[c]];
                    }
                }
            }
        }

        GC.KeepAlive(src);
    }

    internal static Mat Merge(Mat[] planes)
    {
        var merged = new Mat();
        try
        {
            Cv2.Merge(planes, merged);
            return merged;
        }
        catch
        {
            merged.Dispose();
            throw;
        }
    }

    internal void Reset() => _frames = 0;

    public void Dispose()
    {
        _extractLeft?.Dispose();
        _extractLeft = null;
        _extractRight?.Dispose();
        _extractRight = null;
        if (_planes != null)
        {
            foreach (var plane in _planes)
                plane.Dispose();
            _planes = null;
        }
    }
}
