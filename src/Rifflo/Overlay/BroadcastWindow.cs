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
    private readonly RenderTargetBitmap _frame = new(Width, Height, 96, 96, PixelFormats.Pbgra32);
    private (BroadcastPlayback State, string Title, string Artist, string Source, long Revision) _caption;
    private BroadcastNativeWindow? _window;
    private BroadcastChromaMatte? _chromaMatte;
    private int[]? _keyPixels;
    private DispatcherOperation? _render;
    private AppSettings? _appearance;
    private bool _shown;
    private bool _disposed;

    public BroadcastWindow(OverlayFrameClock frames)
    {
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
        // Keyed output needs geometric coverage before applying the user's global opacity.
        _surface.Opacity = _chromaMatte is null ? settings.Opacity : 1;
        // Reserve the configured caption viewport and a full line for all playback states.
        _surface.Caption.Height = Math.Ceiling(settings.FontSize * 1.75);
        _surface.Spectrum.Visibility = settings.SpectrumEnabled ? Visibility.Visible : Visibility.Collapsed;
        _appearance = settings;
        QueueRender();
    }

    public void SetPlayback(BroadcastPlayback playback, string title = "", string artist = "", string source = "", long revision = 0)
    {
        var caption = playback switch
        {
            BroadcastPlayback.Playing => (playback, title, artist, source, revision),
            BroadcastPlayback.Paused => (playback, "音乐已暂停", "", "", 0L),
            _ => (BroadcastPlayback.Waiting, "等待播放", "", "", 0L)
        };
        if (caption == _caption)
            return;

        _caption = caption;
        _surface.Caption.SetTrack(_caption.Title, _caption.Artist, _caption.Source, _caption.Revision,
            marqueeEnabled: _caption.State == BroadcastPlayback.Playing);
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
        if (_shown == shown)
            return;

        if (shown)
        {
            _window ??= new BroadcastNativeWindow();
            Render();
            _window.Show();
        }
        else
        {
            _window?.Hide();
        }

        _shown = shown;
        _surface.Caption.SetDetachedActive(shown);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        SetShown(false);
        _disposed = true;
        _render?.Abort();
        _window?.Dispose();
        _window = null;
    }

    private void QueueRender()
    {
        if (!_shown || _render?.Status == DispatcherOperationStatus.Pending)
            return;

        _render = _canvas.Dispatcher.InvokeAsync(() =>
        {
            if (_shown)
                Render();
        }, DispatcherPriority.Render);
    }

    private void Render()
    {
        if (_window is not { } window)
            return;

        _canvas.Measure(CanvasSize);
        _canvas.Arrange(new Rect(CanvasSize));
        _canvas.UpdateLayout();
        _frame.Clear();
        _frame.Render(_canvas);
        if (_chromaMatte is { } matte)
        {
            _keyPixels ??= new int[Width * Height];
            _frame.CopyPixels(_keyPixels, Stride, 0);
            matte.Apply(_keyPixels);
            Marshal.Copy(_keyPixels, 0, window.Pixels, _keyPixels.Length);
        }
        else
        {
            _frame.CopyPixels(Int32Rect.Empty, window.Pixels, Stride * Height, Stride);
        }
        window.Present(transparent: _chromaMatte is null);
    }
}
