using Baballonia.VFTCapture.Linux.V4L2;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests;

[TestClass]
public class V4L2FormatTests
{
    private const v4l2_pix_fmt Yuyv = v4l2_pix_fmt.V4L2_PIX_FMT_YUYV;
    private static readonly Data.v4l2_pix_format Current = new()
    {
        pixelformat = v4l2_pix_fmt.V4L2_PIX_FMT_MJPEG,
        width = 640,
        height = 480
    };

    [TestMethod]
    public void MissingIntervalsPreserveDimensionsAndRequestSupportedPixelFormat()
    {
        var selected = Device.SelectFormat(Yuyv, Current, [Discrete(640, 480)], (_, _, _) => []);

        Assert.AreEqual(Yuyv, selected.pixel_format);
        Assert.AreEqual(640u, selected.width);
        Assert.AreEqual(480u, selected.height);
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    public void SizeRangeDoesNotUseMaxWidthAsHeight(int sizeType)
    {
        var range = new Data.v4l2_frmsizeenum
        {
            type = (uint)sizeType,
            stepwise = new() { min_width = 32, max_width = 1920, min_height = 32, max_height = 1080 }
        };

        var selected = Device.SelectFormat(Yuyv, Current, [range],
            (_, _, _) => throw new AssertFailedException("A size range is not a discrete resolution."));

        Assert.AreEqual(640u, selected.width);
        Assert.AreEqual(480u, selected.height);
    }

    [TestMethod]
    public void DiscreteSizesPreferHighestFpsThenLargestResolution()
    {
        var selected = Device.SelectFormat(Yuyv, Current,
            [Discrete(320, 240), Discrete(640, 480), Discrete(1280, 720)],
            (format, width, height) =>
            [
                new()
                {
                    pixel_format = format, width = width, height = height,
                    type = v4l2_frmivaltypes.V4L2_FRMIVAL_TYPE_DISCRETE,
                    discrete = new() { numerator = 1, denominator = width > 640 ? 30u : 60u }
                }
            ]);

        Assert.AreEqual(640u, selected.width);
        Assert.AreEqual(480u, selected.height);
        Assert.AreEqual(60u, selected.discrete.denominator);
    }

    private static Data.v4l2_frmsizeenum Discrete(uint width, uint height) =>
        new() { type = 1, discrete = new() { width = width, height = height } };
}
