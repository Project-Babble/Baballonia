using OpenCvSharp;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Baballonia.VFTCapture;

public static class VFTCommon
{
    public static readonly Mat Lut;
    private static readonly byte[] LutBytes = new byte[256];
    internal const int TrackingWidth = 200;
    public static readonly OpenCvSharp.Range ColumnRange = new(0, TrackingWidth);
    public static readonly Size ImageSize = new(400, 400);
    public static readonly Size GaussianBlurSize = new(5, 5);
    public static readonly double InvGamma = 1.0 / 2.5;

    static VFTCommon()
    {
        Lut = new Mat(new Size(1, 256), MatType.CV_8U);
        for (var i = 0; i <= 255; i++)
        {
            var mapped = (byte)(Math.Pow(i / 2048.0, InvGamma) * 255.0);
            LutBytes[i] = mapped;
            Lut.Set(i, mapped);
        }
    }

    // Keep intermediate buffers local to one stream. Only the LUT result leaves the reader.
    internal sealed class FrameProcessor : IDisposable
    {
        private readonly Mat _gray = new();
        private readonly Mat _resized = new();
        private readonly Mat _blurred = new();
        private bool _needsResize;

        public Mat Process(IntPtr data, int height, long stride)
        {
            Extract(data, height, stride);
            return Finish();
        }

        public unsafe void Extract(IntPtr data, int height, long stride)
        {
            var srcBase = (byte*)data;
            if (height == ImageSize.Height)
            {
                _resized.Create(ImageSize.Height, ImageSize.Width, MatType.CV_8UC1);
                var dstBase = (byte*)_resized.Data;
                var dstStep = _resized.Step();
                byte* yRow = stackalloc byte[TrackingWidth];

                for (var row = 0; row < height; row++)
                {
                    ExtractOddBytes(srcBase + (row * stride), yRow, TrackingWidth);
                    UpsampleHorizontal2xLinear(yRow, dstBase + (row * dstStep));
                }

                _needsResize = false;
            }
            else
            {
                _gray.Create(height, TrackingWidth, MatType.CV_8UC1);
                var grayBase = (byte*)_gray.Data;
                var grayStep = _gray.Step();

                for (var row = 0; row < height; row++)
                {
                    ExtractOddBytes(srcBase + (row * stride), grayBase + (row * grayStep), TrackingWidth);
                }

                _needsResize = true;
            }
        }

        public Mat Finish() => Finish(null);

        internal unsafe Mat Finish(Mat? destination)
        {
            try
            {
                if (_needsResize)
                {
                    Cv2.Resize(_gray, _resized, ImageSize);
                    _needsResize = false;
                }

                Cv2.GaussianBlur(_resized, _blurred, GaussianBlurSize, 0);
            }
            catch
            {
                destination?.Dispose();
                throw;
            }

            Mat result;
            if (destination is not null &&
                !destination.IsDisposed &&
                !destination.IsSubmatrix() &&
                destination.Rows == ImageSize.Height &&
                destination.Cols == ImageSize.Width &&
                destination.Type() == MatType.CV_8UC1)
            {
                result = destination;
            }
            else
            {
                destination?.Dispose();
                result = new Mat(ImageSize.Height, ImageSize.Width, MatType.CV_8UC1);
            }
            var rows = _blurred.Rows;
            var cols = _blurred.Cols;
            var srcStep = _blurred.Step();
            var dstStep = result.Step();
            var srcBase = (byte*)_blurred.Data;
            var dstBase = (byte*)result.Data;

            fixed (byte* lut = LutBytes)
            {
                if (_blurred.IsContinuous() && result.IsContinuous())
                {
                    var count = rows * cols;
                    var i = 0;
                    var end4 = count - 3;
                    for (; i < end4; i += 4)
                    {
                        dstBase[i] = lut[srcBase[i]];
                        dstBase[i + 1] = lut[srcBase[i + 1]];
                        dstBase[i + 2] = lut[srcBase[i + 2]];
                        dstBase[i + 3] = lut[srcBase[i + 3]];
                    }
                    for (; i < count; i++)
                    {
                        dstBase[i] = lut[srcBase[i]];
                    }
                }
                else
                {
                    for (var r = 0; r < rows; r++)
                    {
                        var s = srcBase + (r * srcStep);
                        var d = dstBase + (r * dstStep);
                        for (var c = 0; c < cols; c++)
                        {
                            d[c] = lut[s[c]];
                        }
                    }
                }
            }

            return result;
        }

        private static unsafe void ExtractOddBytes(byte* src, byte* dst, int count)
        {
            var x = 0;
            if (Avx2.IsSupported)
            {
                for (; x + 32 <= count; x += 32)
                {
                    var s = src + (x * 2);
                    var hi0 = Avx2.ShiftRightLogical(Avx.LoadVector256(s).AsUInt16(), 8).AsInt16();
                    var hi1 = Avx2.ShiftRightLogical(Avx.LoadVector256(s + 32).AsUInt16(), 8).AsInt16();
                    var packed = Avx2.PackUnsignedSaturate(hi0, hi1);
                    var ordered = Avx2.Permute4x64(packed.AsUInt64(), 0b11_01_10_00).AsByte();
                    Avx.Store(dst + x, ordered);
                }
            }

            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                for (; x + 16 <= count; x += 16)
                {
                    var s = src + (x * 2);
                    var hi0 = Vector128.ShiftRightLogical(Vector128.Load(s).AsUInt16(), 8);
                    var hi1 = Vector128.ShiftRightLogical(Vector128.Load(s + 16).AsUInt16(), 8);
                    Vector128.Narrow(hi0, hi1).Store(dst + x);
                }
            }

            for (; x < count; x++)
            {
                dst[x] = src[(x * 2) + 1];
            }
        }

        private static unsafe void UpsampleHorizontal2xLinear(byte* yRow, byte* dstRow)
        {
            dstRow[0] = yRow[0];
            var k = 0;
            const int pairCount = TrackingWidth - 1;

            if (Avx2.IsSupported)
            {
                var two = Vector256.Create((short)2);
                for (; k + 16 <= pairCount; k += 16)
                {
                    var a = Avx2.ConvertToVector256Int16(yRow + k);
                    var b = Avx2.ConvertToVector256Int16(yRow + k + 1);
                    var sum = Avx2.Add(Avx2.Add(a, b), two);
                    var o1 = Avx2.ShiftRightLogical(Avx2.Add(sum, Avx2.Add(a, a)), 2);
                    var o2 = Avx2.ShiftRightLogical(Avx2.Add(sum, Avx2.Add(b, b)), 2);
                    var interleaved = Avx2.Or(o1, Avx2.ShiftLeftLogical(o2, 8)).AsByte();
                    Avx.Store(dstRow + (2 * k + 1), interleaved);
                }
            }
            else if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                var two = Vector128.Create((ushort)2);
                for (; k + 16 <= pairCount; k += 16)
                {
                    var (aLo, aHi) = Vector128.Widen(Vector128.Load(yRow + k));
                    var (bLo, bHi) = Vector128.Widen(Vector128.Load(yRow + k + 1));

                    var sumLo = aLo + bLo + two;
                    var o1Lo = Vector128.ShiftRightLogical(sumLo + aLo + aLo, 2);
                    var o2Lo = Vector128.ShiftRightLogical(sumLo + bLo + bLo, 2);
                    (o1Lo | Vector128.ShiftLeft(o2Lo, 8)).AsByte().Store(dstRow + (2 * k + 1));

                    var sumHi = aHi + bHi + two;
                    var o1Hi = Vector128.ShiftRightLogical(sumHi + aHi + aHi, 2);
                    var o2Hi = Vector128.ShiftRightLogical(sumHi + bHi + bHi, 2);
                    (o1Hi | Vector128.ShiftLeft(o2Hi, 8)).AsByte().Store(dstRow + (2 * k + 17));
                }
            }

            for (; k < pairCount; k++)
            {
                int a = yRow[k];
                int b = yRow[k + 1];
                dstRow[(2 * k) + 1] = (byte)((3 * a + b + 2) >> 2);
                dstRow[(2 * k) + 2] = (byte)((a + 3 * b + 2) >> 2);
            }

            dstRow[(TrackingWidth * 2) - 1] = yRow[TrackingWidth - 1];
        }

        public void Dispose()
        {
            _gray.Dispose();
            _resized.Dispose();
            _blurred.Dispose();
        }
    }
}
