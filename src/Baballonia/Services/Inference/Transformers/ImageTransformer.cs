using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.Models;
using OpenCvSharp;
using System;

namespace Baballonia.Services.Inference;

public class ImageTransformer : IImageTransformer, IDisposable
{
    public CameraSettings Transformation = new(Camera.Face, new RegionOfInterest());
    public Size TargetSize = new(224, 224);

    // Each transformer belongs to one pipeline. Keep scratch buffers private to that worker.
    private Mat? _adjusted;
    private Mat<double>? _matrix;
    private CameraSettings? _matrixSettings;
    private Size _matrixSource;
    private Size _matrixTarget;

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

    internal bool ApplyInto(Mat image, Mat destination, Rect? region = null)
    {
        var settings = Transformation;
        var crop = settings.Roi;
        var width = region?.Width ?? image.Width;
        var height = region?.Height ?? image.Height;
        var validCrop = crop.X >= 0 && crop.Y >= 0 && crop.Width > 0 && crop.Height > 0 &&
                        crop.Width < width && crop.Height < height &&
                        crop.X <= width - crop.Width && crop.Y <= height - crop.Height;
        // The eye crop is relative to its half of the camera. Compose the two regions
        // before creating a Mat so each eye needs only one native ROI header.
        if (validCrop)
            region = new Rect((region?.X ?? 0) + crop.X, (region?.Y ?? 0) + crop.Y, crop.Width, crop.Height);
        using var roi = region is { } bounds ? new Mat(image, bounds) : null;

        // In the common grayscale case, resize directly from the camera buffer or ROI.
        var source = roi ?? image;
        if (source.Channels() >= 2)
        {
            _adjusted ??= new Mat();
            if (settings.UseRedChannel)
                Cv2.ExtractChannel(source, _adjusted, 0);
            else
                Cv2.CvtColor(source, _adjusted, ColorConversionCodes.BGR2GRAY);
            source = _adjusted;
        }

        if (settings.Gamma != 1f)
        {
            _adjusted ??= new Mat();
            source.ConvertTo(_adjusted, source.Type(), settings.Gamma);
            source = _adjusted;
        }

        if (settings.RotationRadians != 0 || settings.UseHorizontalFlip || settings.UseVerticalFlip)
        {
            Cv2.WarpAffine(source, destination, GetMatrix(settings, source.Size()), TargetSize);
            return true;
        }

        if (source.Empty() || TargetSize.Width <= 0 || TargetSize.Height <= 0)
            return false;

        Cv2.Resize(source, destination, TargetSize);
        return true;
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
