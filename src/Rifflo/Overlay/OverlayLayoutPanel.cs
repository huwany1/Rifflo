using System.Windows;
using System.Windows.Controls;
using Rifflo.Settings;

namespace Rifflo.Overlay;

internal sealed class OverlayLayoutPanel : Panel
{
    private const double HorizontalGap = 12;
    private const double VerticalGap = 5;
    private readonly CaptionPanel _caption;
    private readonly SpectrumView _spectrum;
    private OverlayLayout _layout;
    private double _horizontalGap = HorizontalGap;
    private double _verticalGap = VerticalGap;

    public OverlayLayoutPanel(CaptionPanel caption, SpectrumView spectrum)
    {
        _caption = caption;
        _spectrum = spectrum;
        Children.Add(caption);
        Children.Add(spectrum);
    }

    public void SetLayout(OverlayLayout layout)
    {
        if (_layout == layout)
            return;

        _layout = layout;
        InvalidateMeasure();
    }

    internal static Size WorkAreaContentSize(WorkArea area, Size insets, bool reserveDefaultMargin)
    {
        var reservedPixels = reserveDefaultMargin ? PlacementMath.ToPixels(PlacementMath.MarginDip, area.Dpi) : 0;
        var reservedMargin = reservedPixels * 96.0 / area.Dpi;
        // Keep one DIP for rounding the window chrome and content to physical pixels.
        return new Size(Math.Max(0, area.WidthDip - reservedMargin - insets.Width - 1),
            Math.Max(0, area.HeightDip - reservedMargin - insets.Height - 1));
    }

    private bool IsHorizontal => _layout is OverlayLayout.CaptionLeft or OverlayLayout.SpectrumLeft;
    private bool HasSpectrum => _spectrum.Visibility == Visibility.Visible;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!HasSpectrum)
        {
            _caption.Measure(availableSize);
            return _caption.DesiredSize;
        }

        var (width, height) = (availableSize.Width, availableSize.Height);
        _horizontalGap = Math.Min(HorizontalGap, width / 3);
        // Reserve room for the caption when the working area is cramped.
        var captionMinimum = Math.Min(48, width / 2);
        var spectrumWidth = IsHorizontal ? Math.Max(0, width - _horizontalGap - captionMinimum) : width;
        var spectrumHeight = IsHorizontal ? height : height - Math.Min(24, height / 2);
        _spectrum.Measure(new Size(spectrumWidth, spectrumHeight));
        var spectrum = _spectrum.DesiredSize;
        var captionWidth = IsHorizontal ? Math.Max(0, width - _horizontalGap - spectrum.Width) : width;
        var remainingHeight = Math.Max(0, height - spectrum.Height);
        _verticalGap = Math.Min(VerticalGap, remainingHeight / 3);
        var captionHeight = IsHorizontal ? height : remainingHeight - _verticalGap;
        _caption.Measure(new Size(captionWidth, captionHeight));
        var caption = _caption.DesiredSize;

        return IsHorizontal
            ? new Size(caption.Width + _horizontalGap + spectrum.Width, Math.Max(caption.Height, spectrum.Height))
            : new Size(Math.Max(caption.Width, spectrum.Width), caption.Height + _verticalGap + spectrum.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var caption = _caption.DesiredSize;
        if (!HasSpectrum)
        {
            _caption.Arrange(new Rect(new Point(0, 0), caption));
            return finalSize;
        }

        var spectrum = _spectrum.DesiredSize;
        var captionFirst = _layout is OverlayLayout.CaptionAbove or OverlayLayout.CaptionLeft;
        var (first, second) = captionFirst ? ((UIElement)_caption, (UIElement)_spectrum) : (_spectrum, _caption);
        var firstSize = first.DesiredSize;
        var secondSize = second.DesiredSize;
        if (IsHorizontal)
        {
            first.Arrange(new Rect(0, finalSize.Height - firstSize.Height, firstSize.Width, firstSize.Height));
            second.Arrange(new Rect(firstSize.Width + _horizontalGap, finalSize.Height - secondSize.Height, secondSize.Width, secondSize.Height));
        }
        else
        {
            first.Arrange(new Rect(new Point(0, 0), firstSize));
            second.Arrange(new Rect(new Point(0, firstSize.Height + _verticalGap), secondSize));
        }
        return finalSize;
    }
}
