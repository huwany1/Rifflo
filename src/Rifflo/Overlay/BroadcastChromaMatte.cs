using System.Windows.Media;

namespace Rifflo.Overlay;

internal sealed class BroadcastChromaMatte
{
    private const int MinimumCoverage = 16;
    private const int ProtectedCoverage = 32;
    private const uint Opaque = 0xFF000000;

    private readonly Color _keyColor;
    private readonly int _keyPixel;
    private readonly double _opacity;
    private readonly Blend[] _blends = new Blend[256];

    internal BroadcastChromaMatte(Color keyColor, double opacity)
    {
        _keyColor = keyColor;
        _keyPixel = Pack(keyColor.R, keyColor.G, keyColor.B);
        _opacity = opacity;

        for (var coverage = MinimumCoverage + 1; coverage < _blends.Length; coverage++)
        {
            var alpha = coverage / 255.0;
            var ramp = Math.Min(1, (coverage - MinimumCoverage) / (double)(ProtectedCoverage - MinimumCoverage));
            var neutral = (1 - alpha) * ramp * ramp * (3 - 2 * ramp) * opacity;
            _blends[coverage] = new Blend(neutral / alpha, 1 - alpha * opacity - neutral);
        }
    }

    internal void Apply(Span<int> pixels)
    {
        // The input is premultiplied at full surface opacity. Work within each pixel's original
        // coverage, replacing part of the key contribution with its foreground luminance.
        for (var i = 0; i < pixels.Length; i++)
        {
            var pixel = (uint)pixels[i];
            var coverage = (int)(pixel >> 24);
            if (coverage <= MinimumCoverage)
            {
                pixels[i] = _keyPixel;
                continue;
            }

            var red = (pixel >> 16) & 255;
            var green = (pixel >> 8) & 255;
            var blue = pixel & 255;
            var blend = _blends[coverage];
            var neutral = (0.2126 * red + 0.7152 * green + 0.0722 * blue) * blend.Neutral;
            pixels[i] = Pack(
                Round(red * _opacity + neutral + _keyColor.R * blend.Key),
                Round(green * _opacity + neutral + _keyColor.G * blend.Key),
                Round(blue * _opacity + neutral + _keyColor.B * blend.Key));
        }
    }

    private static int Round(double value) => Math.Clamp((int)(value + 0.5), 0, 255);

    private static int Pack(int red, int green, int blue) =>
        unchecked((int)(Opaque | ((uint)red << 16) | ((uint)green << 8) | (uint)blue));

    private readonly record struct Blend(double Neutral, double Key);
}
