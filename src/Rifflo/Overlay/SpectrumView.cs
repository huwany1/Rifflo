using System.Windows;
using System.Windows.Media;
using Rifflo.Settings;

namespace Rifflo.Overlay;

internal sealed class SpectrumView : FrameworkElement
{
    private const double BarWidth = 6;
    private const double Gap = 2;
    private const double HeightDip = 28;
    private readonly DrawingGroup _bars = new();
    private readonly FrameTrace? _trace;
    private float[] _levels = new float[AppSettings.Defaults.BarCount];
    private double[] _renderedBarHeights = new double[AppSettings.Defaults.BarCount];
    private Brush _brush = Brushes.White;
    private double _renderedWidth;
    private double _renderedHeight;
    private bool _geometryDirty = true;
    private bool _appearanceDirty = true;

    public SpectrumView(bool traceFrames = false)
    {
        _trace = traceFrames ? new FrameTrace() : null;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
                UpdateBars();
        };
    }

    public long DrawCount { get; private set; }
    public long ChangedCount { get; private set; }
    public ReadOnlySpan<double> RenderedBarHeights => _renderedBarHeights;
    public FrameSample[] GetFrames() => _trace?.Snapshot() ?? [];

    public void SetAppearance(int count, Brush brush)
    {
        if (_levels.Length != count)
        {
            _levels = new float[count];
            _renderedBarHeights = new double[count];
            _geometryDirty = true;
            InvalidateMeasure();
        }
        _brush = brush;
        _appearanceDirty = true;
        UpdateBars();
    }

    public void SetBands(ReadOnlySpan<float> levels)
    {
        for (var i = 0; i < _levels.Length; i++)
        {
            var level = i < levels.Length && float.IsFinite(levels[i]) ? Math.Clamp(levels[i], 0, 1) : 0;
            if (Math.Abs(level - _levels[i]) < 0.004 && (level != 0 || _levels[i] == 0))
                continue;

            _levels[i] = level;
            _geometryDirty = true;
        }
        UpdateBars();
    }

    private double NaturalWidth => _levels.Length * (BarWidth + Gap) - Gap;

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Min(availableSize.Width, NaturalWidth), Math.Min(availableSize.Height, HeightDip));

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        UpdateBars();
        drawing.DrawDrawing(_bars);
    }

    private void UpdateBars()
    {
        var viewWidth = ActualWidth;
        var viewHeight = ActualHeight;
        var resized = viewWidth != _renderedWidth || viewHeight != _renderedHeight;
        if (viewWidth <= 0 || viewHeight <= 0 || (IsLoaded && !IsVisible) ||
            (!resized && !_geometryDirty && !_appearanceDirty))
            return;

        var scale = viewWidth / NaturalWidth;
        var stride = (BarWidth + Gap) * scale;
        var width = BarWidth * scale;
        var minimum = Math.Min(width, viewHeight);
        if (_bars.Children.Count != _levels.Length)
        {
            _bars.Children.Clear();
            for (var i = 0; i < _levels.Length; i++)
                _bars.Children.Add(new GeometryDrawing(_brush, null, new RectangleGeometry()));
        }

        var heightsChanged = false;
        var meanHeight = 0.0;
        for (var i = 0; i < _levels.Length; i++)
        {
            var height = minimum + _levels[i] * (viewHeight - minimum);
            var heightChanged = _renderedBarHeights[i] != height;
            _renderedBarHeights[i] = height;
            heightsChanged |= heightChanged;
            meanHeight += height;

            var bar = (GeometryDrawing)_bars.Children[i];
            if (_appearanceDirty)
                bar.Brush = _brush;
            if (heightChanged || resized)
            {
                var geometry = (RectangleGeometry)bar.Geometry;
                geometry.Rect = new Rect(i * stride, viewHeight - height, width, height);
            }
        }

        _renderedWidth = viewWidth;
        _renderedHeight = viewHeight;
        _geometryDirty = _appearanceDirty = false;
        DrawCount++;
        if (!heightsChanged)
            return;

        ChangedCount++;
        _trace?.Record(meanHeight / _levels.Length);
    }
}
