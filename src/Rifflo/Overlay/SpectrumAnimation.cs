namespace Rifflo.Overlay;

internal static class SpectrumAnimation
{
    public const double PresetPeriodSeconds = 8;
    private const double ReleaseSeconds = 0.25;

    public static void FillPreset(Span<float> levels, double elapsedSeconds, double sensitivity)
    {
        var phase = Math.Tau * (elapsedSeconds % PresetPeriodSeconds) / PresetPeriodSeconds;
        var bassPulse = Math.Pow(0.5 + 0.5 * Math.Cos(phase * 14 + 0.25 * Math.Sin(phase * 2)), 3);
        var backbeat = Math.Pow(0.5 + 0.5 * Math.Sin(phase * 9 - 0.3 * Math.Cos(phase * 3)), 2);
        for (var i = 0; i < levels.Length; i++)
        {
            var band = (i + 0.5) / levels.Length;
            var ripple = 0.5 + 0.5 * Math.Sin(phase * 4 + band * 13 + 0.65 * Math.Sin(phase * 7 - band * 20));
            var bassOffset = band - 0.16;
            var bass = (0.38 + 0.60 * bassPulse) * Math.Exp(-100 * bassOffset * bassOffset);
            var midOffset = band - 0.35;
            var mids = (0.15 + 0.28 * backbeat) * Math.Exp(-24 * midOffset * midOffset);
            var detail = 0.76 + 0.24 * Math.Cos(band * 83 + phase * 3);
            levels[i] = (float)Math.Clamp(((bass + mids) * detail + 0.035 + 0.12 * ripple) * Math.Sqrt(sensitivity), 0, 1);
        }
    }

    public static bool FadeToSilence(Span<float> levels, double elapsedSeconds)
    {
        var retention = (float)Math.Exp(-elapsedSeconds / ReleaseSeconds);
        var active = false;
        for (var i = 0; i < levels.Length; i++)
        {
            var level = levels[i] * retention;
            levels[i] = level >= 0.003f ? level : 0;
            active |= levels[i] > 0;
        }

        return active;
    }
}
