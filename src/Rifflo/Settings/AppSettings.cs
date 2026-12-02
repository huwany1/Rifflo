using System.Text.Json.Serialization;

namespace Rifflo.Settings;

public sealed record OverlayPosition([property: JsonRequired] int X, [property: JsonRequired] int Y)
{
    [JsonConverter(typeof(MonitorIdSettingConverter))]
    public string? MonitorId { get; init; }
}

public enum OverlayLayout
{
    SpectrumAbove,
    CaptionAbove,
    CaptionLeft,
    SpectrumLeft
}

public enum CaptionScrollMode
{
    Loop,
    Bounce
}

public enum BroadcastBackground
{
    Transparent,
    Green,
    Magenta,
    Blue
}

public sealed record AppSettings
{
    public const int DefaultAnimationFrameRate = 30;
    public const int HighAnimationFrameRate = 60;
    public const double MinimumTextWidth = 160;
    public const double MaximumTextWidth = 640;
    public static AppSettings Defaults { get; } = new();

    [JsonConverter(typeof(ShowArtistSettingConverter))]
    public bool ShowArtist { get; init; } = true;
    [JsonConverter(typeof(FontSizeSettingConverter))]
    public double FontSize { get; init; } = 20;
    [JsonConverter(typeof(TextColorSettingConverter))]
    public string TextColor { get; init; } = "#F5F7FA";
    [JsonConverter(typeof(BarColorSettingConverter))]
    public string BarColor { get; init; } = "#FFFFFF";
    [JsonConverter(typeof(OpacitySettingConverter))]
    public double Opacity { get; init; } = 0.95;
    [JsonConverter(typeof(BarCountSettingConverter))]
    public int BarCount { get; init; } = 32;
    [JsonConverter(typeof(SpectrumEnabledSettingConverter))]
    public bool SpectrumEnabled { get; init; } = true;
    [JsonConverter(typeof(LiveCaptureEnabledSettingConverter))]
    public bool LiveCaptureEnabled { get; init; } = true;
    [JsonConverter(typeof(SensitivitySettingConverter))]
    public double Sensitivity { get; init; } = 1;
    [JsonConverter(typeof(LayoutSettingConverter))]
    public OverlayLayout Layout { get; init; } = OverlayLayout.SpectrumAbove;
    [JsonConverter(typeof(TextWidthSettingConverter))]
    public double TextWidth { get; init; } = 260;
    [JsonConverter(typeof(ScrollModeSettingConverter))]
    public CaptionScrollMode ScrollMode { get; init; } = CaptionScrollMode.Loop;
    [JsonConverter(typeof(AnimationFrameRateSettingConverter))]
    public int AnimationFrameRate { get; init; } = DefaultAnimationFrameRate;
    [JsonConverter(typeof(PositionSettingConverter))]
    public OverlayPosition? Position { get; init; }
    [JsonConverter(typeof(PositionLockedSettingConverter))]
    public bool PositionLocked { get; init; }
    [JsonConverter(typeof(TopmostSettingConverter))]
    public bool Topmost { get; init; } = true;
    [JsonConverter(typeof(BroadcastCaptureEnabledSettingConverter))]
    public bool BroadcastCaptureEnabled { get; init; }
    [JsonConverter(typeof(BroadcastBackgroundSettingConverter))]
    public BroadcastBackground BroadcastBackground { get; init; }
    [JsonConverter(typeof(ObsBrowserSourceEnabledSettingConverter))]
    public bool ObsBrowserSourceEnabled { get; init; }
    [JsonConverter(typeof(PreferredSourceSettingConverter))]
    public string PreferredSource { get; init; } = "";

    public AppSettings Normalize() => this with
    {
        FontSize = Clamp(FontSize, 12, 36, Defaults.FontSize),
        TextColor = NormalizeColor(TextColor, Defaults.TextColor),
        BarColor = NormalizeColor(BarColor, Defaults.BarColor),
        Opacity = Clamp(Opacity, 0.2, 1, Defaults.Opacity),
        BarCount = Math.Clamp(BarCount, 8, 32),
        Sensitivity = Clamp(Sensitivity, 0.25, 3, Defaults.Sensitivity),
        Layout = Enum.IsDefined(Layout) ? Layout : Defaults.Layout,
        TextWidth = Clamp(TextWidth, MinimumTextWidth, MaximumTextWidth, Defaults.TextWidth),
        ScrollMode = Enum.IsDefined(ScrollMode) ? ScrollMode : Defaults.ScrollMode,
        BroadcastBackground = Enum.IsDefined(BroadcastBackground) ? BroadcastBackground : Defaults.BroadcastBackground,
        AnimationFrameRate = AnimationFrameRate == HighAnimationFrameRate ? HighAnimationFrameRate : DefaultAnimationFrameRate,
        Position = Position is { MonitorId: { } monitorId } && string.IsNullOrWhiteSpace(monitorId)
            ? Position with { MonitorId = null }
            : Position,
        PreferredSource = PreferredSource?.Trim() ?? ""
    };

    private static double Clamp(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static string NormalizeColor(string? value, string fallback)
    {
        if (value is not { Length: 7 } || value[0] != '#')
            return fallback;

        foreach (var character in value.AsSpan(1))
            if (!Uri.IsHexDigit(character))
                return fallback;

        return value.ToUpperInvariant();
    }
}
