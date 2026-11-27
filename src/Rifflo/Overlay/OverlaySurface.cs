using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Rifflo.Settings;

namespace Rifflo.Overlay;

internal sealed class OverlaySurface : Border
{
    private readonly bool _preview;
    private AppSettings? _appearance;

    internal OverlaySurface(OverlayFrameClock frames, bool preview = false, bool traceFrames = false)
    {
        _preview = preview;
        Caption = new CaptionPanel(frames, traceFrames);
        Spectrum = new SpectrumView(traceFrames);
        Layout = new OverlayLayoutPanel(Caption, Spectrum);
        Padding = new Thickness(12, 7, 12, 8);
        CornerRadius = new CornerRadius(9);
        BorderThickness = new Thickness(1);
        Child = Layout;
    }

    internal CaptionPanel Caption { get; }
    internal SpectrumView Spectrum { get; }
    internal OverlayLayoutPanel Layout { get; }

    internal void ApplyAppearance(AppSettings settings)
    {
        if (_appearance is null || _appearance.FontSize != settings.FontSize || _appearance.TextColor != settings.TextColor)
        {
            var foreground = (Color)ColorConverter.ConvertFromString(settings.TextColor);
            Caption.SetAppearance(settings.FontSize, FrozenBrush(foreground));
            if (_preview)
                UpdatePreviewSurface(foreground);
        }

        if (_appearance is null || _appearance.BarCount != settings.BarCount || _appearance.BarColor != settings.BarColor)
            Spectrum.SetAppearance(settings.BarCount, FrozenBrush((Color)ColorConverter.ConvertFromString(settings.BarColor)));

        Layout.SetLayout(settings.Layout);
        Caption.SetViewport(settings.TextWidth, settings.ScrollMode);
        _appearance = settings;
    }

    private void UpdatePreviewSurface(Color color)
    {
        var luminance = color.R * 0.2126 + color.G * 0.7152 + color.B * 0.0722;
        Background = FrozenBrush(luminance >= 130
            ? Color.FromArgb(209, 17, 23, 34) : Color.FromArgb(228, 247, 250, 255));
        BorderBrush = FrozenBrush(luminance >= 130
            ? Color.FromArgb(126, 158, 194, 240) : Color.FromArgb(165, 49, 85, 130));
    }

    internal static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
