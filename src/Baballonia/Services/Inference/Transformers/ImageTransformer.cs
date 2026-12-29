using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.Models;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using System;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Baballonia.Services.Inference;

public class ImageTransformer : IImageTransformer, IDisposable
{
    public volatile CameraSettings Transformation = new(Camera.Face, new RegionOfInterest());
    public Size TargetSize = new(224, 224);

    // Each transformer belongs to one pipeline. Keep scratch buffers private to that worker.
    private Mat? _adjusted;
    private Mat<double>? _matrix;
    private CameraSettings? _matrixSettings;
    private Size _matrixSource;
    private Size _matrixTarget;
    private byte[]? _gammaLut;
    private float _gammaLutValue = float.NaN;
    private float _gammaLutContrast = float.NaN;
    private float[]? _floatLut;
    private float _floatLutValue = float.NaN;
    private float _floatLutContrast = float.NaN;

    // Precomputed separable bilinear resize tables and L1-resident scratch rows for TryApplyToTensor.
    private int[] _x0 = [];
    private int[] _x1 = [];
    private float[] _wx = [];
    private int[] _y0 = [];
    private int[] _y1 = [];
    private float[] _wy = [];
    private float[] _rowBuf0 = [];
    private float[] _rowBuf1 = [];
    private byte[] _grayRow = [];
    private int _lutSrcW, _lutSrcH, _lutDstW, _lutDstH;
    private bool _lutFlipH, _lutFlipV;
    private bool _isIdentityX;

    public Mat? Apply(Mat image)
    {
        var result = new Mat();
        try
        {
            if (ApplyInto(image, result))
                return result;

            result.Dispose();
            return null;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    internal unsafe bool TryApplyToTensor(Mat image, DenseTensor<float> destination, Mat? previewDestination = null)
    {
        if (image.Empty() || TargetSize.Width <= 0 || TargetSize.Height <= 0)
            return false;

        var settings = Transformation;
        if (settings.RotationRadians != 0f)
            return false;

        if (image.Depth() != MatType.CV_8U)
            return false;

        int channels = image.Channels();
        if (channels != 1 && channels != 3 && channels != 4)
            return false;

        int dstW = TargetSize.Width;
        int dstH = TargetSize.Height;
        var dims = destination.Dimensions;
        if (destination.IsReversedStride || dims.Length != 4 || dims[0] != 1 || dims[1] != 1 ||
            dims[2] != dstH || dims[3] != dstW)
            return false;

        var crop = settings.Roi;
        int imgW = image.Width;
        int imgH = image.Height;
        int roiX = 0, roiY = 0, srcW = imgW, srcH = imgH;
        if (crop.X >= 0 && crop.Y >= 0 && crop.Width > 0 && crop.Height > 0 &&
            crop.X <= imgW - crop.Width && crop.Y <= imgH - crop.Height)
        {
            roiX = crop.X;
            roiY = crop.Y;
            srcW = crop.Width;
            srcH = crop.Height;
        }

        if (srcW <= 0 || srcH <= 0)
            return false;

        bool flipH = settings.UseHorizontalFlip;
        bool flipV = settings.UseVerticalFlip;
        bool useRed = settings.UseRedChannel;
        float contrast = NormalizeContrast(settings.Contrast);
        bool identityGamma = settings.Gamma == 1f && contrast == 1f;
        var floatLut = GetFloatLut(settings.Gamma, contrast);

        long step = image.Step();
        byte* srcBase = image.DataPointer + roiY * step + (long)roiX * channels;

        byte* previewBase = null;
        long previewStep = 0;
        if (previewDestination != null)
        {
            previewDestination.Create(dstH, dstW, MatType.CV_8UC1);
            previewBase = previewDestination.DataPointer;
            previewStep = previewDestination.Step();
        }

        var dstSpan = destination.Buffer.Span;

        // Direct 1:1 no-flip fast path: write straight to the tensor without intermediate row buffers.
        if (srcW == dstW && srcH == dstH && !flipH && !flipV)
        {
            fixed (float* dstBase = dstSpan)
            fixed (float* lut = floatLut)
            {
                if (channels == 1 && identityGamma)
                {
                    if (roiX == 0 && srcW == imgW && image.IsContinuous())
                    {
                        MatToFloatTensorConverter.ConvertBytesToFloats(srcBase, dstBase, dstW * dstH);
                        if (previewBase != null)
                            WritePreviewRowsFromBytes(srcBase, step, previewBase, previewStep, dstW, dstH);
                    }
                    else
                    {
                        for (int y = 0; y < dstH; y++)
                        {
                            byte* sRow = srcBase + y * step;
                            MatToFloatTensorConverter.ConvertBytesToFloats(sRow, dstBase + y * dstW, dstW);
                            if (previewBase != null)
                                Buffer.MemoryCopy(sRow, previewBase + y * previewStep, dstW, dstW);
                        }
                    }
                }
                else
                {
                    for (int y = 0; y < dstH; y++)
                    {
                        float* dRow = dstBase + y * dstW;
                        DecodeRowIdentityX(srcBase + y * step, dstW, channels, useRed, identityGamma, lut, dRow);
                        if (previewBase != null)
                            WritePreviewRowFromFloats(dRow, previewBase + y * previewStep, dstW);
                    }
                }
            }

            GC.KeepAlive(image);
            if (previewDestination != null)
                GC.KeepAlive(previewDestination);
            return true;
        }

        EnsureBilinearTables(srcW, srcH, dstW, dstH, flipH, flipV);
        if (_rowBuf0.Length < dstW)
        {
            _rowBuf0 = new float[dstW];
            _rowBuf1 = new float[dstW];
        }
        bool preconvertColorRow = channels != 1 && !_isIdentityX && srcW <= dstW * 2;
        if (preconvertColorRow && _grayRow.Length < srcW)
            _grayRow = new byte[srcW];

        fixed (float* dstBase = dstSpan)
        fixed (float* lut = floatLut)
        fixed (int* x0Ptr = _x0)
        fixed (int* x1Ptr = _x1)
        fixed (float* wxPtr = _wx)
        fixed (int* y0Ptr = _y0)
        fixed (int* y1Ptr = _y1)
        fixed (float* wyPtr = _wy)
        fixed (float* slot0 = _rowBuf0)
        fixed (float* slot1 = _rowBuf1)
        fixed (byte* grayRowPtr = _grayRow)
        {
            int cached0 = -1;
            int cached1 = -1;
            long rowBytes = (long)dstW * sizeof(float);

            for (int dy = 0; dy < dstH; dy++)
            {
                int sy0 = y0Ptr[dy];
                int sy1 = y1Ptr[dy];
                float wy = wyPtr[dy];
                float* dRow = dstBase + dy * dstW;

                if (sy0 == sy1 || wy == 0f)
                {
                    float* p0;
                    if (cached0 == sy0)
                    {
                        p0 = slot0;
                    }
                    else if (cached1 == sy0)
                    {
                        p0 = slot1;
                    }
                    else
                    {
                        DecodeRow(srcBase + sy0 * step, srcW, dstW, channels, useRed, identityGamma,
                            _isIdentityX, preconvertColorRow, lut, x0Ptr, x1Ptr, wxPtr, grayRowPtr, slot0);
                        cached0 = sy0;
                        p0 = slot0;
                    }

                    Buffer.MemoryCopy(p0, dRow, rowBytes, rowBytes);
                }
                else
                {
                    float* p0;
                    float* p1;
                    if (cached0 == sy0 && cached1 == sy1)
                    {
                        p0 = slot0;
                        p1 = slot1;
                    }
                    else if (cached0 == sy1 && cached1 == sy0)
                    {
                        p0 = slot1;
                        p1 = slot0;
                    }
                    else if (cached0 == sy0)
                    {
                        DecodeRow(srcBase + sy1 * step, srcW, dstW, channels, useRed, identityGamma,
                            _isIdentityX, preconvertColorRow, lut, x0Ptr, x1Ptr, wxPtr, grayRowPtr, slot1);
                        cached1 = sy1;
                        p0 = slot0;
                        p1 = slot1;
                    }
                    else if (cached1 == sy0)
                    {
                        DecodeRow(srcBase + sy1 * step, srcW, dstW, channels, useRed, identityGamma,
                            _isIdentityX, preconvertColorRow, lut, x0Ptr, x1Ptr, wxPtr, grayRowPtr, slot0);
                        cached0 = sy1;
                        p0 = slot1;
                        p1 = slot0;
                    }
                    else if (cached0 == sy1)
                    {
                        DecodeRow(srcBase + sy0 * step, srcW, dstW, channels, useRed, identityGamma,
                            _isIdentityX, preconvertColorRow, lut, x0Ptr, x1Ptr, wxPtr, grayRowPtr, slot1);
                        cached1 = sy0;
                        p0 = slot1;
                        p1 = slot0;
                    }
                    else if (cached1 == sy1)
                    {
                        DecodeRow(srcBase + sy0 * step, srcW, dstW, channels, useRed, identityGamma,
                            _isIdentityX, preconvertColorRow, lut, x0Ptr, x1Ptr, wxPtr, grayRowPtr, slot0);
                        cached0 = sy0;
                        p0 = slot0;
                        p1 = slot1;
                    }
                    else
                    {
                        DecodeRow(srcBase + sy0 * step, srcW, dstW, channels, useRed, identityGamma,
                            _isIdentityX, preconvertColorRow, lut, x0Ptr, x1Ptr, wxPtr, grayRowPtr, slot0);
                        DecodeRow(srcBase + sy1 * step, srcW, dstW, channels, useRed, identityGamma,
                            _isIdentityX, preconvertColorRow, lut, x0Ptr, x1Ptr, wxPtr, grayRowPtr, slot1);
                        cached0 = sy0;
                        cached1 = sy1;
                        p0 = slot0;
                        p1 = slot1;
                    }

                    BlendRowsVertical(p0, p1, wy, dRow, dstW);
                }

                if (previewBase != null)
                    WritePreviewRowFromFloats(dRow, previewBase + dy * previewStep, dstW);
            }
        }

        GC.KeepAlive(image);
        if (previewDestination != null)
            GC.KeepAlive(previewDestination);
        return true;
    }

    private void EnsureBilinearTables(int srcW, int srcH, int dstW, int dstH, bool flipH, bool flipV)
    {
        if (_lutSrcW == srcW && _lutSrcH == srcH &&
            _lutDstW == dstW && _lutDstH == dstH &&
            _lutFlipH == flipH && _lutFlipV == flipV)
            return;

        if (_x0.Length < dstW)
        {
            _x0 = new int[dstW];
            _x1 = new int[dstW];
            _wx = new float[dstW];
        }
        if (_y0.Length < dstH)
        {
            _y0 = new int[dstH];
            _y1 = new int[dstH];
            _wy = new float[dstH];
        }

        BuildBilinearAxis(srcW, dstW, flipH, _x0, _x1, _wx);
        BuildBilinearAxis(srcH, dstH, flipV, _y0, _y1, _wy);

        _lutSrcW = srcW;
        _lutSrcH = srcH;
        _lutDstW = dstW;
        _lutDstH = dstH;
        _lutFlipH = flipH;
        _lutFlipV = flipV;
        _isIdentityX = srcW == dstW && !flipH;
    }

    private static void BuildBilinearAxis(int srcSize, int dstSize, bool flip, int[] idx0, int[] idx1, float[] weight)
    {
        float scale = (float)srcSize / dstSize;
        int maxIdx = srcSize - 1;
        for (int d = 0; d < dstSize; d++)
        {
            float dstCoord = flip ? (dstSize - 1 - d) : d;
            float srcCoord = (dstCoord + 0.5f) * scale - 0.5f;
            if (srcCoord <= 0f)
            {
                idx0[d] = 0;
                idx1[d] = 0;
                weight[d] = 0f;
            }
            else if (srcCoord >= maxIdx)
            {
                idx0[d] = maxIdx;
                idx1[d] = maxIdx;
                weight[d] = 0f;
            }
            else
            {
                int i0 = (int)MathF.Floor(srcCoord);
                idx0[d] = i0;
                idx1[d] = i0 + 1;
                weight[d] = srcCoord - i0;
            }
        }
    }

    private static unsafe void DecodeRow(
        byte* srcRow,
        int srcW,
        int dstW,
        int channels,
        bool useRed,
        bool identityGamma,
        bool isIdentityX,
        bool preconvertColorRow,
        float* lut,
        int* x0,
        int* x1,
        float* wx,
        byte* grayRow,
        float* dstRow)
    {
        if (isIdentityX)
        {
            DecodeRowIdentityX(srcRow, dstW, channels, useRed, identityGamma, lut, dstRow);
            return;
        }

        if (channels == 1)
        {
            ResampleGrayRow(srcRow, dstW, lut, x0, x1, wx, dstRow);
            return;
        }

        if (preconvertColorRow)
        {
            ConvertColorRowToGray(srcRow, srcW, channels, useRed, grayRow);
            ResampleGrayRow(grayRow, dstW, lut, x0, x1, wx, dstRow);
            return;
        }

        if (useRed)
        {
            int x = 0;
            for (; x <= dstW - 4; x += 4)
            {
                float v00 = lut[srcRow[x0[x] * channels + 2]];
                float v01 = lut[srcRow[x1[x] * channels + 2]];
                dstRow[x] = v00 + wx[x] * (v01 - v00);

                float v10 = lut[srcRow[x0[x + 1] * channels + 2]];
                float v11 = lut[srcRow[x1[x + 1] * channels + 2]];
                dstRow[x + 1] = v10 + wx[x + 1] * (v11 - v10);

                float v20 = lut[srcRow[x0[x + 2] * channels + 2]];
                float v21 = lut[srcRow[x1[x + 2] * channels + 2]];
                dstRow[x + 2] = v20 + wx[x + 2] * (v21 - v20);

                float v30 = lut[srcRow[x0[x + 3] * channels + 2]];
                float v31 = lut[srcRow[x1[x + 3] * channels + 2]];
                dstRow[x + 3] = v30 + wx[x + 3] * (v31 - v30);
            }
            for (; x < dstW; x++)
            {
                float v0 = lut[srcRow[x0[x] * channels + 2]];
                float v1 = lut[srcRow[x1[x] * channels + 2]];
                dstRow[x] = v0 + wx[x] * (v1 - v0);
            }
            return;
        }

        // Downscaling 3/4-channel BGR directly at sampled x0/x1 coordinates, skipping untouched columns.
        for (int x = 0; x < dstW; x++)
        {
            byte* p0 = srcRow + x0[x] * channels;
            byte* p1 = srcRow + x1[x] * channels;
            int g0 = (1868 * p0[0] + 9617 * p0[1] + 4899 * p0[2] + 8192) >> 14;
            int g1 = (1868 * p1[0] + 9617 * p1[1] + 4899 * p1[2] + 8192) >> 14;
            float v0 = lut[g0];
            float v1 = lut[g1];
            dstRow[x] = v0 + wx[x] * (v1 - v0);
        }
    }

    private static unsafe void DecodeRowIdentityX(
        byte* srcRow,
        int width,
        int channels,
        bool useRed,
        bool identityGamma,
        float* lut,
        float* dstRow)
    {
        if (channels == 1)
        {
            if (identityGamma)
            {
                MatToFloatTensorConverter.ConvertBytesToFloats(srcRow, dstRow, width);
                return;
            }

            int x = 0;
            for (; x <= width - 4; x += 4)
            {
                dstRow[x] = lut[srcRow[x]];
                dstRow[x + 1] = lut[srcRow[x + 1]];
                dstRow[x + 2] = lut[srcRow[x + 2]];
                dstRow[x + 3] = lut[srcRow[x + 3]];
            }
            for (; x < width; x++)
                dstRow[x] = lut[srcRow[x]];
            return;
        }

        if (useRed)
        {
            byte* p = srcRow + 2;
            for (int x = 0; x < width; x++, p += channels)
                dstRow[x] = lut[*p];
            return;
        }

        byte* s = srcRow;
        for (int x = 0; x < width; x++, s += channels)
        {
            int g = (1868 * s[0] + 9617 * s[1] + 4899 * s[2] + 8192) >> 14;
            dstRow[x] = lut[g];
        }
    }

    private static unsafe void ConvertColorRowToGray(byte* srcRow, int srcW, int channels, bool useRed, byte* grayRow)
    {
        if (useRed)
        {
            byte* p = srcRow + 2;
            for (int x = 0; x < srcW; x++, p += channels)
                grayRow[x] = *p;
            return;
        }

        byte* s = srcRow;
        for (int x = 0; x < srcW; x++, s += channels)
            grayRow[x] = (byte)((1868 * s[0] + 9617 * s[1] + 4899 * s[2] + 8192) >> 14);
    }

    private static unsafe void ResampleGrayRow(
        byte* grayRow,
        int dstW,
        float* lut,
        int* x0,
        int* x1,
        float* wx,
        float* dstRow)
    {
        int x = 0;
        for (; x <= dstW - 4; x += 4)
        {
            float v00 = lut[grayRow[x0[x]]];
            float v01 = lut[grayRow[x1[x]]];
            dstRow[x] = v00 + wx[x] * (v01 - v00);

            float v10 = lut[grayRow[x0[x + 1]]];
            float v11 = lut[grayRow[x1[x + 1]]];
            dstRow[x + 1] = v10 + wx[x + 1] * (v11 - v10);

            float v20 = lut[grayRow[x0[x + 2]]];
            float v21 = lut[grayRow[x1[x + 2]]];
            dstRow[x + 2] = v20 + wx[x + 2] * (v21 - v20);

            float v30 = lut[grayRow[x0[x + 3]]];
            float v31 = lut[grayRow[x1[x + 3]]];
            dstRow[x + 3] = v30 + wx[x + 3] * (v31 - v30);
        }
        for (; x < dstW; x++)
        {
            float v0 = lut[grayRow[x0[x]]];
            float v1 = lut[grayRow[x1[x]]];
            dstRow[x] = v0 + wx[x] * (v1 - v0);
        }
    }

    private static unsafe void BlendRowsVertical(float* row0, float* row1, float wy, float* dst, int width)
    {
        int x = 0;
        if (Avx512F.IsSupported)
        {
            var vWy = Vector512.Create(wy);
            for (; x <= width - 16; x += 16)
            {
                var r0 = Vector512.Load(row0 + x);
                var r1 = Vector512.Load(row1 + x);
                Vector512.Store(Avx512F.FusedMultiplyAdd(vWy, Avx512F.Subtract(r1, r0), r0), dst + x);
            }
        }
        else if (Avx.IsSupported)
        {
            var vWy = Vector256.Create(wy);
            if (Fma.IsSupported)
            {
                for (; x <= width - 16; x += 16)
                {
                    var r00 = Avx.LoadVector256(row0 + x);
                    var r10 = Avx.LoadVector256(row1 + x);
                    var r01 = Avx.LoadVector256(row0 + x + 8);
                    var r11 = Avx.LoadVector256(row1 + x + 8);
                    Avx.Store(dst + x, Fma.MultiplyAdd(vWy, Avx.Subtract(r10, r00), r00));
                    Avx.Store(dst + x + 8, Fma.MultiplyAdd(vWy, Avx.Subtract(r11, r01), r01));
                }
                for (; x <= width - 8; x += 8)
                {
                    var r0 = Avx.LoadVector256(row0 + x);
                    var r1 = Avx.LoadVector256(row1 + x);
                    Avx.Store(dst + x, Fma.MultiplyAdd(vWy, Avx.Subtract(r1, r0), r0));
                }
            }
            else
            {
                for (; x <= width - 8; x += 8)
                {
                    var r0 = Avx.LoadVector256(row0 + x);
                    var r1 = Avx.LoadVector256(row1 + x);
                    Avx.Store(dst + x, Avx.Add(r0, Avx.Multiply(vWy, Avx.Subtract(r1, r0))));
                }
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            var vWy = Vector128.Create(wy);
            for (; x <= width - 4; x += 4)
            {
                var r0 = Vector128.Load(row0 + x);
                var r1 = Vector128.Load(row1 + x);
                Vector128.Store(r0 + vWy * (r1 - r0), dst + x);
            }
        }

        for (; x < width; x++)
            dst[x] = row0[x] + wy * (row1[x] - row0[x]);
    }

    private static unsafe void WritePreviewRowsFromBytes(
        byte* srcBase, long srcStep, byte* dstBase, long dstStep, int width, int height)
    {
        for (int y = 0; y < height; y++)
            Buffer.MemoryCopy(srcBase + y * srcStep, dstBase + y * dstStep, width, width);
    }

    private static unsafe void WritePreviewRowFromFloats(float* src, byte* dst, int width)
    {
        for (int x = 0; x < width; x++)
            dst[x] = (byte)Math.Clamp((int)(src[x] * 255f + 0.5f), 0, 255);
    }

    private static float NormalizeContrast(float contrast) =>
        contrast > 0f && float.IsFinite(contrast) ? contrast : 1f;

    private float[] GetFloatLut(float gamma, float contrast)
    {
        if (_floatLut != null && _floatLutValue == gamma && _floatLutContrast == contrast)
            return _floatLut;

        var lut = _floatLut ??= new float[256];
        const float inv255 = 1f / 255f;
        if (gamma == 1f && contrast == 1f)
        {
            for (int i = 0; i < 256; i++)
                lut[i] = i * inv255;
        }
        else
        {
            var gammaLut = GetGammaLut(gamma, contrast);
            for (int i = 0; i < 256; i++)
                lut[i] = gammaLut[i] * inv255;
        }
        _floatLutValue = gamma;
        _floatLutContrast = contrast;
        return lut;
    }

    internal bool ApplyInto(Mat image, Mat destination, Rect? region = null)
    {
        var settings = Transformation;
        var crop = settings.Roi;
        var width = region?.Width ?? image.Width;
        var height = region?.Height ?? image.Height;
        var validCrop = crop.X >= 0 && crop.Y >= 0 && crop.Width > 0 && crop.Height > 0 &&
                        crop.X <= width - crop.Width && crop.Y <= height - crop.Height;
        // The eye crop is relative to its half of the camera. Compose the two regions
        // before creating a Mat so each eye needs only one native ROI header.
        if (validCrop && (crop.Width != width || crop.Height != height))
            region = new Rect((region?.X ?? 0) + crop.X, (region?.Y ?? 0) + crop.Y, crop.Width, crop.Height);
        using var roi = region is { } bounds ? new Mat(image, bounds) : null;

        // In the common grayscale case, resize directly from the camera buffer or ROI.
        var source = roi ?? image;
        if (source.Empty() || TargetSize.Width <= 0 || TargetSize.Height <= 0)
            return false;

        float contrast = NormalizeContrast(settings.Contrast);
        bool hasTone = settings.Gamma != 1f || contrast != 1f;
        bool hasAffine = settings.RotationRadians != 0 || settings.UseHorizontalFlip || settings.UseVerticalFlip;
        if (!hasAffine && source.Size() == TargetSize)
        {
            if (source.Channels() >= 2)
            {
                if (settings.UseRedChannel)
                    Cv2.ExtractChannel(source, destination, 0);
                else
                    Cv2.CvtColor(source, destination, ColorConversionCodes.BGR2GRAY);
                if (hasTone)
                    ApplyGamma(destination, destination, settings.Gamma, contrast);
                return true;
            }

            if (hasTone)
            {
                ApplyGamma(source, destination, settings.Gamma, contrast);
                return true;
            }

            source.CopyTo(destination);
            return true;
        }

        if (source.Channels() >= 2)
        {
            _adjusted ??= new Mat();
            if (settings.UseRedChannel)
                Cv2.ExtractChannel(source, _adjusted, 0);
            else
                Cv2.CvtColor(source, _adjusted, ColorConversionCodes.BGR2GRAY);
            source = _adjusted;
        }

        if (hasTone)
        {
            _adjusted ??= new Mat();
            ApplyGamma(source, _adjusted, settings.Gamma, contrast);
            source = _adjusted;
        }

        if (hasAffine)
        {
            Cv2.WarpAffine(source, destination, GetMatrix(settings, source.Size()), TargetSize);
            return true;
        }

        Cv2.Resize(source, destination, TargetSize);
        return true;
    }

    private void ApplyGamma(Mat source, Mat destination, float gamma, float contrast)
    {
        if (source.Type() == MatType.CV_8UC1)
        {
            ApplyGammaLut(source, destination, GetGammaLut(gamma, contrast));
            return;
        }

        double alpha = (double)gamma * contrast;
        double beta = 127.5 * (1.0 - contrast);
        source.ConvertTo(destination, source.Type(), alpha, beta);
    }

    private byte[] GetGammaLut(float gamma, float contrast)
    {
        if (_gammaLut != null && _gammaLutValue == gamma && _gammaLutContrast == contrast)
            return _gammaLut;

        var lut = _gammaLut ??= new byte[256];
        double scale = gamma;
        double contrastScale = contrast;
        for (int i = 0; i < 256; i++)
        {
            double scaled = i * scale;
            double adjusted = contrastScale == 1.0
                ? scaled
                : (scaled - 127.5) * contrastScale + 127.5;
            if (adjusted >= 255.0)
                lut[i] = 255;
            else if (!(adjusted > 0.0))
                lut[i] = 0;
            else
                lut[i] = (byte)(int)Math.Round(adjusted, MidpointRounding.ToEven);
        }
        _gammaLutValue = gamma;
        _gammaLutContrast = contrast;
        return lut;
    }

    private static unsafe void ApplyGammaLut(Mat source, Mat destination, byte[] lut)
    {
        int rows = source.Rows;
        int cols = source.Cols;
        destination.Create(rows, cols, MatType.CV_8UC1);
        byte* srcBase = source.DataPointer;
        byte* dstBase = destination.DataPointer;

        fixed (byte* table = lut)
        {
            if (source.IsContinuous() && destination.IsContinuous())
            {
                int total = rows * cols;
                int i = 0;
                for (; i <= total - 4; i += 4)
                {
                    dstBase[i] = table[srcBase[i]];
                    dstBase[i + 1] = table[srcBase[i + 1]];
                    dstBase[i + 2] = table[srcBase[i + 2]];
                    dstBase[i + 3] = table[srcBase[i + 3]];
                }
                for (; i < total; i++)
                    dstBase[i] = table[srcBase[i]];
            }
            else
            {
                long srcStep = source.Step();
                long dstStep = destination.Step();
                for (int r = 0; r < rows; r++)
                {
                    byte* s = srcBase + r * srcStep;
                    byte* d = dstBase + r * dstStep;
                    int c = 0;
                    for (; c <= cols - 4; c += 4)
                    {
                        d[c] = table[s[c]];
                        d[c + 1] = table[s[c + 1]];
                        d[c + 2] = table[s[c + 2]];
                        d[c + 3] = table[s[c + 3]];
                    }
                    for (; c < cols; c++)
                        d[c] = table[s[c]];
                }
            }
        }

        GC.KeepAlive(source);
        GC.KeepAlive(destination);
    }

    private Mat<double> GetMatrix(CameraSettings settings, Size source)
    {
        if (_matrix != null && _matrixSettings == settings && _matrixSource == source && _matrixTarget == TargetSize)
            return _matrix;

        _matrix ??= new Mat<double>(2, 3);
        Span<double> data = _matrix.AsSpan<double>();
        double cos = Math.Cos(settings.RotationRadians), sin = Math.Sin(settings.RotationRadians);
        double scale = 1.0 / (Math.Abs(cos) + Math.Abs(sin));
        double hscale = (settings.UseHorizontalFlip ? -1.0 : 1.0) * scale;
        double vscale = (settings.UseVerticalFlip ? -1.0 : 1.0) * scale;

        data[0] = (double)TargetSize.Width / source.Width * cos * hscale;
        data[1] = (double)TargetSize.Height / source.Height * sin * hscale;
        data[2] = (TargetSize.Width - (TargetSize.Width * cos + TargetSize.Height * sin) * hscale) * 0.5;
        data[3] = -(double)TargetSize.Width / source.Width * sin * vscale;
        data[4] = (double)TargetSize.Height / source.Height * cos * vscale;
        data[5] = (TargetSize.Height + (TargetSize.Width * sin - TargetSize.Height * cos) * vscale) * 0.5;

        _matrixSettings = settings;
        _matrixSource = source;
        _matrixTarget = TargetSize;
        return _matrix;
    }

    public void Dispose()
    {
        _matrix?.Dispose();
        _adjusted?.Dispose();
    }
}
