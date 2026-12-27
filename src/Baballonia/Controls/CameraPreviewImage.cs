using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Baballonia.Controls;

/// <summary>
/// Lightweight image display control for live camera frames.
/// Avoids full-tree layout passes when frames swap with identical dimensions.
/// </summary>
public sealed class CameraPreviewImage : Control
{
    public static readonly StyledProperty<IImage?> SourceProperty =
        AvaloniaProperty.Register<CameraPreviewImage, IImage?>(nameof(Source));

    public static readonly StyledProperty<Stretch> StretchProperty =
        AvaloniaProperty.Register<CameraPreviewImage, Stretch>(nameof(Stretch), Stretch.Uniform);

    public static readonly StyledProperty<StretchDirection> StretchDirectionProperty =
        AvaloniaProperty.Register<CameraPreviewImage, StretchDirection>(
            nameof(StretchDirection),
            StretchDirection.Both);

    static CameraPreviewImage()
    {
        AffectsRender<CameraPreviewImage>(StretchProperty, StretchDirectionProperty);
        AffectsMeasure<CameraPreviewImage>(StretchProperty, StretchDirectionProperty);
    }

    public IImage? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public Stretch Stretch
    {
        get => GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    public StretchDirection StretchDirection
    {
        get => GetValue(StretchDirectionProperty);
        set => SetValue(StretchDirectionProperty, value);
    }

    protected override bool BypassFlowDirectionPolicies => true;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SourceProperty)
        {
            var oldImage = change.GetOldValue<IImage?>();
            var newImage = change.GetNewValue<IImage?>();

            if (oldImage is null && newImage is null)
            {
                return;
            }

            if ((oldImage is null) != (newImage is null) ||
                (oldImage is not null && newImage is not null && oldImage.Size != newImage.Size))
            {
                InvalidateMeasure();
            }

            InvalidateVisual();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var source = Source;
        return source is null
            ? default
            : Stretch.CalculateSize(availableSize, source.Size, StretchDirection);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var source = Source;
        return source is null
            ? default
            : Stretch.CalculateSize(finalSize, source.Size, StretchDirection);
    }

    public override void Render(DrawingContext context)
    {
        var source = Source;
        if (source is null || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        var sourceSize = source.Size;
        if (sourceSize.Width <= 0 || sourceSize.Height <= 0)
        {
            return;
        }

        var viewPort = new Rect(Bounds.Size);
        var scale = Stretch.CalculateScaling(Bounds.Size, sourceSize, StretchDirection);
        if (scale.X <= 0 || scale.Y <= 0)
        {
            return;
        }

        var scaledSize = sourceSize * scale;
        var destRect = viewPort
            .CenterRect(new Rect(scaledSize))
            .Intersect(viewPort);
        var sourceRect = new Rect(sourceSize)
            .CenterRect(new Rect(destRect.Size / scale));

        context.DrawImage(source, sourceRect, destRect);
    }
}
