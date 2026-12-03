using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Rifflo.Settings;

namespace Rifflo.Overlay;

internal sealed class OverlayWindow : Window
{
    private static readonly Brush DragBackground = OverlaySurface.FrozenBrush(Color.FromArgb(6, 0, 0, 0));
    private readonly OverlaySurface _surface;
    private readonly CaptionPanel _caption;
    private readonly SpectrumView _spectrum;
    private readonly OverlayLayoutPanel _layout;
    private readonly OverlayDragController _drag;
    private nint _handle;
    private OverlayPosition? _position;
    private AppSettings? _appearance;
    private bool _placementQueued;

    public OverlayWindow(bool preview, OverlayFrameClock frames, bool traceFrames = false)
    {
        _surface = new OverlaySurface(frames, preview, traceFrames);
        _caption = _surface.Caption;
        _spectrum = _surface.Spectrum;
        _layout = _surface.Layout;
        Title = preview ? "Rifflo 外观预览" : "Rifflo 桌面悬浮窗";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        AllowsTransparency = true;
        Background = DragBackground;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;

        Content = _surface;

        _drag = new OverlayDragController(this);
        _drag.WorkAreaChanged += QueuePlacement;
        _drag.Completed += FinishDrag;
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(_handle).AddHook(WindowMessage);
            ApplyWindowStyles();
        };
        SizeChanged += (_, _) => QueuePlacement();
        DpiChanged += (_, _) => QueuePlacement();
    }

    public event Action? PositionInvalidated;
    public event Action<OverlayPosition>? PositionDragged;
    public long DrawCount => _spectrum.DrawCount;
    public long SpectrumChangedCount => _spectrum.ChangedCount;
    public long CaptionOffsetCommitCount => _caption.OffsetCommitCount;
    public FrameSample[] GetSpectrumFrames() => _spectrum.GetFrames();
    public FrameSample[] GetCaptionFrames() => _caption.GetFrames();
    public double[] GetRenderedBarHeights() => _spectrum.IsVisible ? _spectrum.RenderedBarHeights.ToArray() : [];
    private bool PositionLocked => _appearance?.PositionLocked == true;

    public void SetTrack(string title, string artist, string source = "", long revision = 0, long sessionId = 0) =>
        _caption.SetTrack(title, artist, source, revision, sessionId: sessionId);
    public void SetBands(ReadOnlySpan<float> bands) => _spectrum.SetBands(bands);

    public void SetSpectrumVisible(bool visible) => _spectrum.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    public void ApplySettings(AppSettings settings)
    {
        var positionLockChanged = PositionLocked != settings.PositionLocked;
        if (_appearance is null || _appearance.Topmost != settings.Topmost)
            Topmost = settings.Topmost;
        if (_appearance is null || _appearance.Opacity != settings.Opacity)
            Opacity = settings.Opacity;
        _surface.ApplyAppearance(settings);

        _appearance = settings;
        if (positionLockChanged)
        {
            if (settings.PositionLocked)
                _drag.Cancel();
            _drag.Enabled = !settings.PositionLocked;
            Background = settings.PositionLocked ? Brushes.Transparent : DragBackground;
            QueuePlacement();
        }
        if (positionLockChanged)
            ApplyWindowStyles();
    }

    private void ApplyWindowStyles()
    {
        if (_handle != 0)
            DesktopWindow.Configure(_handle, PositionLocked);
    }

    public void SetPosition(OverlayPosition? position)
    {
        if (_position != position)
        {
            _position = position;
            QueuePlacement();
        }
    }

    public void SetShown(bool show)
    {
        if (show == IsVisible)
            return;
        if (show)
        {
            ApplyWindowStyles();
            var savedArea = FindSavedArea();
            if ((savedArea ?? DesktopWindow.FindPrimaryWorkArea()) is { } area)
                LimitLayout(area, reserveDefaultMargin: savedArea is null);
            Show();
            UpdateLayout();
            Place();
        }
        else
        {
            _drag.Cancel();
            Hide();
        }
    }

    public bool TryGetBounds(out DesktopWindow.Rect bounds)
    {
        bounds = default;
        return _handle != 0 && DesktopWindow.GetWindowRect(_handle, out bounds);
    }

    internal OverlayLayoutSnapshot GetLayoutDiagnostics() => new(
        GetElementBounds(_caption), GetElementBounds(_spectrum), _caption.ContentWidth, _caption.Offset,
        _caption.IsScrolling, VisualTreeHelper.GetDpi(this).DpiScaleX);

    private OverlayElementBounds? GetElementBounds(FrameworkElement element)
    {
        if (!element.IsVisible)
            return null;

        var origin = element.TranslatePoint(new Point(0, 0), this);
        return new OverlayElementBounds(origin.X, origin.Y, element.ActualWidth, element.ActualHeight);
    }

    private nint WindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case DesktopWindow.ShowWindow when wParam != 0 && lParam == 0:
                // WPF has measured the content at this point and the HWND is still hidden.
                Place(beforeShow: true);
                break;
            case DesktopWindow.MouseActivate:
                handled = true;
                return DesktopWindow.NoActivate;
            case DesktopWindow.HitTest when PositionLocked:
                handled = true;
                return DesktopWindow.HitTransparent;
            case DesktopWindow.DisplayChange:
            case DesktopWindow.SettingChange:
                QueuePlacement();
                break;
        }
        return 0;
    }

    private void QueuePlacement()
    {
        if (_placementQueued || Dispatcher.HasShutdownStarted)
            return;
        _placementQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _placementQueued = false;
            Place();
        }, DispatcherPriority.Loaded);
    }

    private WorkArea? FindSavedArea() => _position is { } position ? DesktopWindow.FindWorkArea(position) : null;

    private void Place(bool beforeShow = false)
    {
        if (!IsVisible || _handle == 0)
            return;

        if (_drag.IsDragging)
        {
            if (_drag.DragWorkArea is { } dragArea)
                LimitLayout(dragArea, reserveDefaultMargin: false);
            return;
        }

        if (DesktopWindow.FindPrimaryWorkArea() is not { } primary)
            return;

        var savedArea = FindSavedArea();
        var area = savedArea ?? primary;
        LimitLayout(area, reserveDefaultMargin: savedArea is null);
        if (beforeShow)
            UpdateLayout();
        if (ActualWidth <= 0 || ActualHeight <= 0)
            return;

        var placement = ApplyPlacement(_position, savedArea, primary);
        if (placement.Recovered && !beforeShow)
        {
            _position = null;
            PositionInvalidated?.Invoke();
        }
    }

    private void FinishDrag(OverlayPosition position)
    {
        if (DesktopWindow.FindPrimaryWorkArea() is not { } primary)
            return;

        var area = _drag.DragWorkArea ?? DesktopWindow.FindWorkArea(position);
        LimitLayout(area ?? primary, reserveDefaultMargin: area is null);
        _position = ApplyPlacement(position, area, primary).Position;
        PositionDragged?.Invoke(_position);
    }

    private (OverlayPosition Position, bool Recovered) ApplyPlacement(OverlayPosition? position, WorkArea? savedArea, WorkArea primary)
    {
        var placement = PlacementMath.Resolve(position, savedArea, primary, ActualWidth, ActualHeight);
        var area = savedArea ?? primary;
        if (VisualTreeHelper.GetDpi(this).PixelsPerInchX != area.Dpi)
        {
            // Use the target's physical frame size so the source DPI cannot keep most of the window on its previous display.
            DesktopWindow.MoveAndResize(_handle, placement.Position.X, placement.Position.Y,
                PlacementMath.ToPixels(ActualWidth, area.Dpi), PlacementMath.ToPixels(ActualHeight, area.Dpi));
            UpdateLayout();
            placement = PlacementMath.Resolve(position, savedArea, primary, ActualWidth, ActualHeight);
        }

        MoveTo(placement.Position);
        return placement;
    }

    private void LimitLayout(WorkArea area, bool reserveDefaultMargin)
    {
        var padding = _surface.Padding;
        var border = _surface.BorderThickness;
        var insets = new Size(padding.Left + padding.Right + border.Left + border.Right,
            padding.Top + padding.Bottom + border.Top + border.Bottom);
        var maximum = OverlayLayoutPanel.WorkAreaContentSize(area, insets, reserveDefaultMargin);
        if (_layout.MaxWidth == maximum.Width && _layout.MaxHeight == maximum.Height)
            return;

        _layout.MaxWidth = maximum.Width;
        _layout.MaxHeight = maximum.Height;
        if (IsVisible)
            UpdateLayout();
    }

    private void MoveTo(OverlayPosition position)
    {
        if (!TryGetBounds(out var bounds) || bounds.Left != position.X || bounds.Top != position.Y)
            DesktopWindow.Move(_handle, position.X, position.Y);
    }

}

internal sealed record OverlayElementBounds(double X, double Y, double Width, double Height);

internal sealed record OverlayLayoutSnapshot(OverlayElementBounds? Caption, OverlayElementBounds? Spectrum,
    double CaptionContentWidth, double CaptionOffset, bool CaptionScrolling, double DpiScale);
