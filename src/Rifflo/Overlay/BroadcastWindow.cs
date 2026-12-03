using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Rifflo.Settings;

namespace Rifflo.Overlay;

internal enum BroadcastPlayback { Waiting, Playing, Paused }

internal sealed class BroadcastWindow : IDisposable
{
    internal const string Title = "Rifflo 直播输出";
    internal const string WindowClass = "Rifflo.BroadcastOutput";
    internal const int Width = 640;
    internal const int Height = 128;
    private const int Stride = Width * 4;
    private static readonly Size CanvasSize = new(Width, Height);
    private readonly OverlaySurface _surface;
    private readonly Border _canvas;
    private readonly Func<BroadcastNativeWindow> _createNativeWindow;
    private readonly RenderTargetBitmap _frame = new(Width, Height, 96, 96, PixelFormats.Pbgra32);
    private (BroadcastPlayback State, string Title, string Artist, string Source, long Revision, long SessionId) _caption;
    private BroadcastNativeWindow? _window;
    private BroadcastChromaMatte? _chromaMatte;
    private int[]? _keyPixels;
    private byte[]? _browserPixels;
    private Action<ReadOnlySpan<byte>>? _browserFrameConsumer;
    private DispatcherOperation? _render;
    private AppSettings? _appearance;
    private bool _disposed;

    public BroadcastWindow(OverlayFrameClock frames) : this(frames, static () => new BroadcastNativeWindow()) { }

    internal BroadcastWindow(OverlayFrameClock frames, Func<BroadcastNativeWindow> createNativeWindow)
    {
        _createNativeWindow = createNativeWindow;
        _surface = new OverlaySurface(frames)
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        _surface.Caption.OffsetChanged += QueueRender;
        _canvas = new Border { Child = _surface, UseLayoutRounding = true, ClipToBounds = true };
        TextOptions.SetTextRenderingMode(_canvas, TextRenderingMode.Grayscale);
        ApplySettings(AppSettings.Defaults);
        SetPlayback(BroadcastPlayback.Waiting);
    }

    public nint Handle => _window?.Handle ?? 0;
    public event Action<Win32Exception>? NativePresentationFailed;

    public void ApplySettings(AppSettings settings)
    {
        if (_appearance == settings)
            return;

        _surface.ApplyAppearance(settings);
        if (_appearance is null || _appearance.BroadcastBackground != settings.BroadcastBackground || _appearance.Opacity != settings.Opacity)
        {
            Color? keyColor = settings.BroadcastBackground switch
            {
                BroadcastBackground.Green => Colors.Lime,
                BroadcastBackground.Magenta => Colors.Magenta,
                BroadcastBackground.Blue => Colors.Blue,
                _ => null
            };
            _chromaMatte = keyColor is { } key ? new BroadcastChromaMatte(key, settings.Opacity) : null;
        }
        // Reserve the configured caption viewport and a full line for all playback states.
        _surface.Caption.Height = Math.Ceiling(settings.FontSize * 1.75);
        _surface.Spectrum.Visibility = settings.SpectrumEnabled ? Visibility.Visible : Visibility.Collapsed;
        _appearance = settings;
        QueueRender();
    }

    public void SetPlayback(BroadcastPlayback playback, string title = "", string artist = "", string source = "", long revision = 0,
        long sessionId = 0)
    {
        var caption = playback switch
        {
            BroadcastPlayback.Playing => (playback, title, artist, source, revision, sessionId),
            BroadcastPlayback.Paused => (playback, "音乐已暂停", "", "", 0L, 0L),
            _ => (BroadcastPlayback.Waiting, "等待播放", "", "", 0L, 0L)
        };
        if (caption == _caption)
            return;

        _caption = caption;
        _surface.Caption.SetTrack(_caption.Title, _caption.Artist, _caption.Source, _caption.Revision,
            marqueeEnabled: _caption.State == BroadcastPlayback.Playing, sessionId: _caption.SessionId);
        QueueRender();
    }

    public void SetBands(ReadOnlySpan<float> bands)
    {
        var previousDrawCount = _surface.Spectrum.DrawCount;
        _surface.Spectrum.SetBands(bands);
        if (_surface.Spectrum.DrawCount != previousDrawCount && _surface.Spectrum.Visibility == Visibility.Visible)
            QueueRender();
    }

    public void SetShown(bool shown)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((_window is not null) == shown)
            return;

        if (!shown)
        {
            CloseNativeWindow();
            return;
        }

        var wasActive = IsActive;
        try
        {
            _window = _createNativeWindow();
        }
        catch (Win32Exception error)
        {
            ReportNativeFailure(error);
            return;
        }

        UpdateCaptionActivity(wasActive);
        _render?.Abort();
        Render();
        try
        {
            _window?.Show();
        }
        catch (Win32Exception error)
        {
            ReportNativeFailure(error);
        }
    }

    public void SetBrowserFrameConsumer(Action<ReadOnlySpan<byte>>? consumer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_browserFrameConsumer != consumer)
        {
            var wasActive = IsActive;
            _browserFrameConsumer = consumer;
            UpdateCaptionActivity(wasActive);
            if (consumer is null)
                _browserPixels = null;
        }

        // A disconnect followed by a quick reconnect may reach the dispatcher as one demand update.
        if (consumer is not null)
            QueueRender();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        SetBrowserFrameConsumer(null);
        SetShown(false);
        _disposed = true;
        _render?.Abort();
    }

    internal bool IsActive => _window is not null || _browserFrameConsumer is not null;

    private void CloseNativeWindow()
    {
        var wasActive = IsActive;
        _window?.Dispose();
        _window = null;
        _keyPixels = null;
        UpdateCaptionActivity(wasActive);
    }

    private void ReportNativeFailure(Win32Exception error)
    {
        CloseNativeWindow();
        NativePresentationFailed?.Invoke(error);
    }

    private void UpdateCaptionActivity(bool wasActive)
    {
        if (wasActive == IsActive)
            return;

        _surface.Caption.SetDetachedActive(IsActive);
        if (!IsActive)
            _render?.Abort();
    }

    private void QueueRender()
    {
        if (!IsActive || _render?.Status is DispatcherOperationStatus.Pending or DispatcherOperationStatus.Executing)
            return;

        _render = _canvas.Dispatcher.InvokeAsync(() =>
        {
            if (IsActive)
                Render();
        }, DispatcherPriority.Render);
    }

    private void Render()
    {
        // A detached visual can pick up the desktop DPI again when WPF initializes a window.
        var dpi = VisualTreeHelper.GetDpi(_canvas);
        if (dpi.DpiScaleX != 1 || dpi.DpiScaleY != 1)
            VisualTreeHelper.SetRootDpi(_canvas, new DpiScale(1, 1));
        _canvas.Measure(CanvasSize);
        _canvas.Arrange(new Rect(CanvasSize));
        _canvas.UpdateLayout();
        var native = _window;
        var nativeMatte = native is null ? null : _chromaMatte;
        var opacity = _appearance!.Opacity;

        if (_browserFrameConsumer is not null || nativeMatte is null)
            RenderSurface(opacity);
        if (_browserFrameConsumer is { } publish)
        {
            _browserPixels ??= new byte[Stride * Height];
            _frame.CopyPixels(_browserPixels, Stride, 0);
            publish(_browserPixels);
        }

        if (native is null)
            return;
        if (nativeMatte is not null)
        {
            // The color-key matte uses geometric coverage and applies opacity itself.
            if (_browserFrameConsumer is null || opacity != 1)
                RenderSurface(1);
            _keyPixels ??= new int[Width * Height];
            _frame.CopyPixels(_keyPixels, Stride, 0);
            nativeMatte.Apply(_keyPixels);
            Marshal.Copy(_keyPixels, 0, native.Pixels, _keyPixels.Length);
        }
        else
        {
            _frame.CopyPixels(Int32Rect.Empty, native.Pixels, Stride * Height, Stride);
        }
        try
        {
            native.Present(transparent: nativeMatte is null);
        }
        catch (Win32Exception error)
        {
            ReportNativeFailure(error);
        }
    }

    private void RenderSurface(double opacity)
    {
        _surface.Opacity = opacity;
        _frame.Clear();
        _frame.Render(_canvas);
    }
}
