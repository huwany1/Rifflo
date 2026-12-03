using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Rifflo.Settings;

namespace Rifflo.Overlay;

internal sealed class CaptionPanel : FrameworkElement
{
    private readonly TranslateTransform _translation = new();
    private readonly DrawingGroup _positionedLine;
    private readonly OverlayFrameClock _frames;
    private readonly DispatcherTimer _wake;
    private readonly FrameTrace? _trace;
    private string _title = "";
    private string _artist = "";
    private string _source = "";
    private long _revision;
    private long _sessionId;
    private double _fontSize = 20;
    private double _targetWidth = 260;
    private double _viewportWidth;
    private double _measuredHeightLimit = double.NaN;
    private Brush _foreground = Brushes.White;
    private CaptionScrollMode _mode;
    private CaptionDrawing? _line;
    private CaptionDrawing? _staticLine;
    private CaptionDrawing? _marqueeLine;
    private CaptionDrawing? _fittedLine;
    private long _scrollStart;
    private bool _subscribed;
    private bool _restart;
    private bool _detachedActive;
    private bool _marqueeEnabled = true;

    public CaptionPanel(OverlayFrameClock? frames = null, bool traceFrames = false)
    {
        _frames = frames ?? new OverlayFrameClock();
        _wake = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
        _wake.Tick += Wake;
        _trace = traceFrames ? new FrameTrace() : null;
        _positionedLine = new DrawingGroup { Transform = _translation };
        ClipToBounds = true;
        IsVisibleChanged += (_, _) => RestartScroll();
        Unloaded += (_, _) => StopScroll();
    }

    public double ContentWidth => _line?.Width ?? 0;
    public double Offset => -_translation.X;
    public bool IsScrolling => _subscribed || _wake.IsEnabled;
    public long OffsetCommitCount { get; private set; }
    public FrameSample[] GetFrames() => _trace?.Snapshot() ?? [];
    internal event Action? OffsetChanged;

    private bool IsRenderActive => IsVisible || _detachedActive;

    internal void SetDetachedActive(bool active)
    {
        _detachedActive = active;
        RestartScroll();
    }

    public void SetTrack(string title, string artist, string source = "", long revision = 0, bool marqueeEnabled = true,
        long sessionId = 0)
    {
        var trackChanged = _sessionId != sessionId || _revision != revision ||
            !string.Equals(_source, source, StringComparison.OrdinalIgnoreCase);
        _source = source;
        _revision = revision;
        _sessionId = sessionId;
        if (_title == title && _artist == artist && _marqueeEnabled == marqueeEnabled)
        {
            if (trackChanged)
                RestartScroll();
            return;
        }

        _title = title;
        _artist = artist;
        _marqueeEnabled = marqueeEnabled;
        InvalidateLine(restart: true);
    }

    public void SetAppearance(double fontSize, SolidColorBrush foreground)
    {
        var fontChanged = _fontSize != fontSize;
        _fontSize = fontSize;
        _foreground = foreground;
        var color = foreground.Color;
        var luminance = color.R * 0.2126 + color.G * 0.7152 + color.B * 0.0722;
        var shadow = new DropShadowEffect
        {
            BlurRadius = 4,
            Color = luminance >= 130 ? Colors.Black : Colors.White,
            Opacity = 1,
            ShadowDepth = 0,
            RenderingBias = RenderingBias.Performance
        };
        shadow.Freeze();
        Effect = shadow;
        InvalidateLine(fontChanged);
    }

    public void SetViewport(double width, CaptionScrollMode mode)
    {
        if (_targetWidth != width)
        {
            _targetWidth = width;
            _restart = true;
            InvalidateMeasure();
        }

        if (_mode != mode)
        {
            _mode = mode;
            RestartScroll();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateLine(restart: true);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var width = Math.Min(_targetWidth, availableSize.Width);
        var height = SelectLine(width, pixelsPerDip, availableSize.Height);
        if (_restart)
        {
            _restart = false;
            RestartScroll();
        }
        return new Size(width, Math.Min(availableSize.Height, Math.Ceiling(height * pixelsPerDip) / pixelsPerDip));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_viewportWidth != finalSize.Width)
        {
            _viewportWidth = finalSize.Width;
            SelectLine(_viewportWidth, VisualTreeHelper.GetDpi(this).PixelsPerDip, _measuredHeightLimit);
            RestartScroll();
        }
        _translation.Y = Math.Max(0, (finalSize.Height - (_line?.Height ?? 0)) / 2);
        return finalSize;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        if (RenderSize.Width <= 0 || RenderSize.Height <= 0)
            return;

        // Clip before the viewport's shadow effect so even very long content has a screen-sized render surface.
        drawing.PushClip(new RectangleGeometry(new Rect(RenderSize)));
        drawing.DrawDrawing(_positionedLine);
        drawing.Pop();
    }

    private double SelectLine(double width, double pixelsPerDip, double heightLimit)
    {
        if (!_measuredHeightLimit.Equals(heightLimit))
        {
            if (_staticLine is { } previous && (previous.Height > heightLimit || previous.Height == _measuredHeightLimit))
            {
                _staticLine = _marqueeLine = _fittedLine = null;
                _restart = true;
            }
            _measuredHeightLimit = heightLimit;
        }

        if (_staticLine is null)
        {
            var natural = CaptionDrawing.Create(_title, _artist, _fontSize, _foreground, pixelsPerDip);
            // Fit tall glyphs inside the layout before deciding whether to scroll.
            _staticLine = natural.Width > 0 && natural.Height > heightLimit
                ? natural.ScaleTo(natural.Width * heightLimit / natural.Height, heightLimit)
                : natural;
        }

        var line = _staticLine;
        if (width > 0 && line.Width > width + 1e-6)
        {
            if (_marqueeEnabled)
            {
                // Ideal glyph origins retain fractions in the scrolling translation.
                line = _marqueeLine ??= CaptionDrawing.Create(_title, _artist, _fontSize, _foreground, pixelsPerDip,
                    TextFormattingMode.Ideal).MatchLayout(_staticLine);
            }
            else
            {
                if (_fittedLine?.Width != width)
                    _fittedLine = line.ScaleTo(width, line.Height * width / line.Width);
                line = _fittedLine;
            }
        }
        if (!ReferenceEquals(_line, line))
        {
            _line = line;
            _positionedLine.Children.Clear();
            _positionedLine.Children.Add(line.Drawing);
        }
        return line.Height;
    }

    private void InvalidateLine(bool restart)
    {
        _line = _staticLine = _marqueeLine = _fittedLine = null;
        _restart |= restart;
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void RestartScroll()
    {
        StopScroll();
        _scrollStart = Stopwatch.GetTimestamp();
        var holdSeconds = UpdateScrollOffset(_scrollStart);
        if (IsRenderActive && holdSeconds > 0)
            ScheduleWake(holdSeconds);
    }

    private void StopScroll()
    {
        _wake.Stop();
        SetSubscribed(false);
    }

    private void ScheduleWake(double seconds)
    {
        SetSubscribed(false);
        _wake.Interval = TimeSpan.FromSeconds(seconds);
        _wake.Start();
    }

    private void Wake(object? sender, EventArgs args)
    {
        _wake.Stop();
        if (IsRenderActive)
            SetSubscribed(true);
    }

    private void SetSubscribed(bool subscribe)
    {
        if (_subscribed == subscribe)
            return;

        _subscribed = subscribe;
        if (subscribe)
            _frames.Tick += Scroll;
        else
            _frames.Tick -= Scroll;
    }

    private void Scroll(long now)
    {
        if (!_subscribed || !IsRenderActive)
            return;

        var holdSeconds = UpdateScrollOffset(now);
        if (holdSeconds > 0)
            ScheduleWake(holdSeconds);
    }

    private double UpdateScrollOffset(long now)
    {
        var overflow = ContentWidth - _viewportWidth;
        var distance = _marqueeEnabled && _viewportWidth > 0 && overflow > 1e-6 ? overflow : 0;
        SetOffset(CaptionMarquee.GetOffset(distance, _mode,
            Stopwatch.GetElapsedTime(_scrollStart, now).TotalSeconds, out var holdSeconds, _line?.RightToLeft == true));
        return holdSeconds;
    }

    private void SetOffset(double value)
    {
        if (Offset == value)
            return;

        _translation.X = -value;
        if (IsRenderActive)
        {
            OffsetCommitCount++;
            _trace?.Record(value);
            OffsetChanged?.Invoke();
        }
    }
}
