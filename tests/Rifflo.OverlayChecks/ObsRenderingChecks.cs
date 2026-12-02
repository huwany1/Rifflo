using System.ComponentModel;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Rifflo;
using Rifflo.Obs;
using Rifflo.Overlay;
using Rifflo.Settings;

internal static class ObsRenderingChecks
{
    private const int Width = BroadcastWindow.Width;
    private const int Height = BroadcastWindow.Height;
    private const int Stride = Width * 4;
    private const int SpectrumStart = 360;
    private const string Title = "听见海风 · City Lights";
    private const string Artist = "林海 Hisaishi Quartet";
    private static readonly float[] Bands = [
        0, .352f, .742f, .544f, .19f, .468f, .62f, .87f, .39f, .29f, .162f, .08f, 0, 0, .283f, .84f,
        .24f, .17f, .8f, .39f, .088f, .27f, .41f, .422f, .31f, .18f, .32f, .64f, .52f, .28f, .06f, 0
    ];
    private const string Red = "#F22918";
    private const string Blue = "#1B49ED";

    internal static void Run()
    {
        using var clock = new OverlayFrameClock();
        using var output = new BroadcastWindow(clock);
        var settings = Appearance(white: false, opacity: 1);
        Prepare(output, settings);
        FlushRender();
        Require(output.Handle == 0 && !clock.IsRunning, "Inactive output must have neither a native window nor an animation clock.");

        byte[]? latest = null;
        void Receive(ReadOnlySpan<byte> frame) => latest = frame.ToArray();
        output.SetBrowserFrameConsumer(Receive);
        FlushRender();
        var opaque = latest ?? throw new InvalidOperationException("A browser-only source did not produce its first frame.");
        Require(output.Handle == 0, "The browser-only frame must not require a native window.");
        Require(opaque.AsSpan(opaque.Length - 4).SequenceEqual(new byte[4]), "Unused OBS pixels must have zero alpha.");

        var (textCore, textEdge, barCore, barEdge) = FindProbes(opaque);
        var half = Draw(settings with { Opacity = .5 });
        var maxHalfError = 0d;
        for (var index = 0; index < opaque.Length; index++)
            maxHalfError = Math.Max(maxHalfError, Math.Abs(half[index] - opaque[index] / 2d));
        Require(maxHalfError <= 2, $"Group opacity applied incorrectly to the premultiplied frame. Error {maxHalfError}.");
        foreach (var index in new[] { textCore, textEdge, barCore, barEdge })
            Require(Math.Abs(half[index + 3] - opaque[index + 3] / 2d) <= 1, "Each probe must apply opacity once.");

        output.SetShown(true);
        var nativeHandle = output.Handle;
        Require(nativeHandle != 0, "Native output must open independently.");
        foreach (var background in Enum.GetValues<BroadcastBackground>())
        {
            var browser = Draw(settings with { Opacity = .5, BroadcastBackground = background });
            Require(browser.AsSpan().SequenceEqual(half) && output.Handle == nativeHandle,
                $"Native background {background} must preserve both the browser frame and the window identity.");
        }
        output.SetShown(false);
        Require(output.Handle == 0 && !DesktopWindow.GetWindowRect(nativeHandle, out _),
            "Disabling native output must destroy its window while the browser remains subscribed.");
        var browserOnly = Draw(settings with { Opacity = .5, BroadcastBackground = BroadcastBackground.Blue });
        Require(browserOnly.AsSpan().SequenceEqual(half), "Closing native output must preserve browser opacity and pixels.");

        output.SetPlayback(BroadcastPlayback.Playing, string.Concat(Enumerable.Repeat(Title + " ", 12)), Artist, "fixture", 2);
        FlushRender();
        var first = latest ?? throw new InvalidOperationException("The changed caption did not produce a frame.");
        WaitFor(() => !ReferenceEquals(first, latest), TimeSpan.FromSeconds(CaptionMarquee.HoldSeconds + 2));
        Require(latest is not null && !latest.AsSpan().SequenceEqual(first) && output.Handle == 0,
            "A long caption must continue moving with only a browser subscriber.");

        output.SetBrowserFrameConsumer(null);
        Require(!clock.IsRunning, "The last subscriber must release a browser-only marquee clock.");
        latest = null;
        output.SetPlayback(BroadcastPlayback.Paused);
        FlushRender();
        Require(latest is null, "The detached output must stop publishing after disconnect.");
        output.SetBrowserFrameConsumer(Receive);
        FlushRender();
        Require(latest is not null && !latest.AsSpan().SequenceEqual(first),
            "A subscriber reconnecting to a static paused state must receive the current frame.");
        var paused = latest;
        FlushRender();
        Require(ReferenceEquals(paused, latest) && !clock.IsRunning, "A held frame must not start a rendering loop.");

        CheckAppearanceAndPlayback();
        CheckNativePresentationRecovery();

        Console.WriteLine($"OBS WPF checks passed. Opaque text/bar alpha {opaque[textCore + 3]}/{opaque[barCore + 3]}. " +
            $"Edge alpha {opaque[textEdge + 3]}/{opaque[barEdge + 3]}. " +
            $"Maximum half-opacity deviation {maxHalfError:F1}/255. All four native backgrounds produced identical OBS pixels.");

        byte[] Draw(AppSettings appearance)
        {
            latest = null;
            output.ApplySettings(appearance);
            output.SetBrowserFrameConsumer(Receive);
            FlushRender();
            return latest ?? throw new InvalidOperationException("The current OBS frame was not published.");
        }
    }

    private static void CheckNativePresentationRecovery()
    {
        using var clock = new OverlayFrameClock();
        var failCreation = true;
        using var output = new BroadcastWindow(clock, () =>
        {
            if (failCreation)
            {
                failCreation = false;
                throw new Win32Exception("Native broadcast creation failed in the test.");
            }

            return new BroadcastNativeWindow();
        });

        var failures = 0;
        byte[]? latest = null;
        output.SetBrowserFrameConsumer(frame => latest = frame.ToArray());
        output.NativePresentationFailed += _ =>
        {
            Require(output.Handle == 0, "The failed native output must be released before reporting the error.");
            failures++;
        };

        output.SetShown(true);
        FlushRender();
        Require(failures == 1 && output.Handle == 0 && latest is not null,
            "Native creation failure must leave the browser's initial frame available and allow retry.");

        foreach (var background in new[] { BroadcastBackground.Transparent, BroadcastBackground.Green })
        {
            var previousFailures = failures;
            output.ApplySettings(AppSettings.Defaults with { BroadcastBackground = background });
            output.SetShown(true);
            var previousFrame = latest;
            Require(output.Handle != 0 && DestroyWindow(output.Handle), "Only the test's native broadcast window is lost.");
            output.SetPlayback(BroadcastPlayback.Playing, $"Playing after {background} window loss");
            FlushRender();
            Require(failures == previousFailures + 1 && output.Handle == 0 && latest is not null &&
                !latest.AsSpan().SequenceEqual(previousFrame),
                $"A lost {background} HWND must leave the current browser frame available and allow retry.");
        }

        output.SetShown(true);
        Require(failures == 3 && output.Handle != 0, "Native output returns after the next successful retry.");
    }

    private static void CheckAppearanceAndPlayback()
    {
        const string shortTitle = "City 风";
        var levels = new BroadcastSpectrum();
        using var clock = new OverlayFrameClock();
        using var output = new BroadcastWindow(clock);
        byte[]? latest = null;
        var settings = Appearance(white: false, opacity: .5) with { TextWidth = 190, FontSize = 24, BarCount = 16 };
        output.ApplySettings(settings);
        output.SetBrowserFrameConsumer(frame => latest = frame.ToArray());

        var baseline = Present(BroadcastPlayback.Waiting, seconds: 0, revision: 0, artist: "");
        Present(BroadcastPlayback.Playing, seconds: 1, revision: 1, artist: "Lin");
        var playing = Present(BroadcastPlayback.Playing, seconds: 1.3, revision: 1, artist: "Lin");
        var paused = Present(BroadcastPlayback.Paused, seconds: 2, revision: 1, artist: "");
        var fading = Present(BroadcastPlayback.Paused, seconds: 2.2, revision: 1, artist: "");
        var finished = Present(BroadcastPlayback.Paused, seconds: 2.5, revision: 1, artist: "");
        Require(CountBlue(playing) == CountBlue(paused) && CountBlue(paused) > CountBlue(fading) &&
            CountBlue(fading) > CountBlue(finished) && CountBlue(finished) == CountBlue(baseline),
            "Browser-only playback must preserve the current spectrum on pause, decay smoothly and settle at baseline.");
        Require(!baseline.AsSpan().SequenceEqual(finished) && !playing.AsSpan().SequenceEqual(finished),
            "Waiting, paused and playing browser captions must be visibly distinct.");

        Present(BroadcastPlayback.Playing, seconds: 3, revision: 2, artist: "Lin");
        var resumed = Present(BroadcastPlayback.Playing, seconds: 3.3, revision: 2, artist: "Lin");
        Require(resumed.AsSpan().SequenceEqual(playing), "Resuming with the same track and bands must restore its frame.");

        Present(BroadcastPlayback.Paused, seconds: 3.4, revision: 2, artist: "");
        var partialPause = Present(BroadcastPlayback.Paused, seconds: 3.6, revision: 2, artist: "");
        var earlyResume = Present(BroadcastPlayback.Playing, seconds: 3.6, revision: 2, artist: "Lin", silent: true);
        var silentResume = Present(BroadcastPlayback.Playing, seconds: 3.85, revision: 2, artist: "Lin", silent: true);
        Require(CountBlue(partialPause) > CountBlue(baseline) && CountBlue(earlyResume) == CountBlue(partialPause) &&
            CountBlue(silentResume) == CountBlue(baseline),
            "Resuming early into silence must render the residual bars fading down to the baseline.");

        Present(BroadcastPlayback.Playing, seconds: 4, revision: 2, artist: "Lin");
        output.SetPlayback(BroadcastPlayback.Playing, "Blue Train 车", "林", "fixture", revision: 3);
        var changedTitle = Frame();
        Require(!changedTitle.AsSpan().SequenceEqual(resumed), "A new track revision must update the current browser source.");

        foreach (var layout in Enum.GetValues<OverlayLayout>())
        {
            output.ApplySettings(settings with { Layout = layout });
            var frame = Frame();
            var caption = FindInk(frame, blueInk: false);
            var bars = FindInk(frame, blueInk: true);
            var ordered = layout switch
            {
                OverlayLayout.CaptionLeft => caption.Left < bars.Left,
                OverlayLayout.SpectrumLeft => bars.Left < caption.Left,
                OverlayLayout.CaptionAbove => caption.Top < bars.Top,
                _ => bars.Top < caption.Top
            };
            Require(ordered && caption.Count > 50 && bars.Count > 50, $"Browser layout {layout} has incorrectly ordered foreground.");
        }

        output.ApplySettings(settings with { SpectrumEnabled = false, ShowArtist = false });
        output.SetPlayback(BroadcastPlayback.Playing, "Blue Train 车", "", "fixture", revision: 3);
        var captionOnly = Frame();
        Require(CountBlue(captionOnly) == 0 && FindInk(captionOnly, blueInk: false).Count < FindInk(changedTitle, blueInk: false).Count,
            "The active browser output must reflect disabling the spectrum and artist.");

        output.ApplySettings(settings with { BarCount = 8, TextWidth = 230, FontSize = 32, TextColor = "#FFFFFF", BarColor = "#FFFFFF" });
        output.SetBands(Bands.AsSpan(0, 8));
        var white = Frame();
        var spectrumLeft = 13 + 230 + 12;
        var baselineY = 7 + 1 + (int)Math.Ceiling(32 * 1.75) - 1;
        var barRuns = 0;
        var inBar = false;
        for (var x = spectrumLeft; x < Width; x++)
        {
            var index = baselineY * Stride + x * 4;
            var filled = white[index] == 128 && white[index + 1] == 128 && white[index + 2] == 128 && white[index + 3] == 128;
            if (filled && !inBar)
                barRuns++;
            inBar = filled;
        }
        Require(barRuns == 8, $"The wider text viewport must place eight half-opacity white bars at the updated baseline. Found {barRuns}.");

        output.ApplySettings(settings with { FontSize = 36, TextWidth = 190.4, BarColor = "#FF0000", Opacity = 1 });
        output.SetBands(ReadOnlySpan<float>.Empty);
        output.SetPlayback(BroadcastPlayback.Playing, "Scale check", "", "fixture", revision: 4);
        var fixedDpi = Frame();
        const int firstBarCenter = 218;
        const int rowAfterSpectrum = 71;
        Require(fixedDpi.Length == Width * Height * 4 &&
            fixedDpi[((rowAfterSpectrum - 1) * Width + firstBarCenter) * 4 + 3] == 255 &&
            fixedDpi[(rowAfterSpectrum * Width + firstBarCenter) * 4 + 3] == 0,
            "The 640×128 frame must place the spectrum on the same whole-pixel baseline at any desktop scale.");
        Console.WriteLine("OBS WPF appearance checks passed. All four layouts, artist/spectrum visibility, font, caption width, color, bar count, pause and resume updated in one source.");

        byte[] Present(BroadcastPlayback playback, double seconds, long revision, string artist, bool silent = false)
        {
            var ticks = (long)(Stopwatch.Frequency * seconds);
            levels.SetPlayback(playback, ticks);
            levels.Update(silent ? new float[settings.BarCount] : Bands.AsSpan(0, settings.BarCount), enabled: true, ticks);
            output.SetPlayback(playback, shortTitle, artist, "fixture", revision);
            output.SetBands(levels.Bands);
            return Frame();
        }

        byte[] Frame()
        {
            FlushRender();
            return latest ?? throw new InvalidOperationException("Missing browser output frame.");
        }

        static int CountBlue(byte[] frame) => FindInk(frame, blueInk: true).Count;
    }

    private static (int Left, int Top, int Count) FindInk(byte[] frame, bool blueInk)
    {
        int left = Width, top = Height, count = 0;
        for (var pixel = 0; pixel < frame.Length; pixel += 4)
        {
            var blue = frame[pixel];
            var red = frame[pixel + 2];
            var difference = blueInk ? blue - red : red - blue;
            if (difference <= 25)
                continue;
            left = Math.Min(left, pixel / 4 % Width);
            top = Math.Min(top, pixel / 4 / Width);
            count++;
        }
        return (left, top, count);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);

    internal static void ServeFixture(int port, string directory, bool white, double opacity, int? frameRate)
    {
        Directory.CreateDirectory(directory);
        using var clock = new OverlayFrameClock();
        using var output = new BroadcastWindow(clock);
        Prepare(output, Appearance(white, opacity));
        byte[]? reference = null;
        output.SetBrowserFrameConsumer(frame => reference = frame.ToArray());
        FlushRender();
        output.SetBrowserFrameConsumer(null);
        var pixels = reference ?? throw new InvalidOperationException("The WPF fixture did not render.");
        WriteReference(directory, pixels);

        using var source = new ObsBrowserSource(port);
        var dispatcher = Dispatcher.CurrentDispatcher;
        var sequence = 0;
        var markerFrame = new byte[pixels.Length];
        var dynamicActive = false;
        source.SubscriberDemandChanged += QueueDemand;
        if (frameRate is { } fps)
            clock.SetFrameRate(fps);

        File.WriteAllText(Path.Combine(directory, "url.txt"), source.Address);
        Console.WriteLine($"OBS fixture: {source.Address}");
        Console.Out.Flush();
        UpdateDemand();
        Console.CancelKeyPress += Quit;
        try { Dispatcher.Run(); }
        finally
        {
            Console.CancelKeyPress -= Quit;
            source.SubscriberDemandChanged -= QueueDemand;
            if (dynamicActive)
                clock.Tick -= Advance;
        }

        void QueueDemand()
        {
            if (!dispatcher.HasShutdownStarted)
                dispatcher.InvokeAsync(UpdateDemand);
        }

        void UpdateDemand()
        {
            var requested = source.HasSubscribers;
            if (frameRate is null)
            {
                if (requested)
                    source.PublishFrame(pixels);
                return;
            }

            if (dynamicActive != requested)
            {
                dynamicActive = requested;
                if (requested)
                    clock.Tick += Advance;
                else
                    clock.Tick -= Advance;
            }
            output.SetBrowserFrameConsumer(requested ? PublishDynamic : null);
        }

        void Advance(long _)
        {
            sequence = (sequence + 1) & 0xFFF;
            Span<float> testBands = stackalloc float[Bands.Length];
            Bands.CopyTo(testBands);
            for (var bit = 0; bit < 12; bit++)
                testBands[bit] = (sequence & (1 << bit)) != 0 ? .91f : .2f;
            output.SetBands(testBands);
        }

        void PublishDynamic(ReadOnlySpan<byte> frame)
        {
            frame.CopyTo(markerFrame);
            MarkCell(markerFrame, 16, white: true);
            for (var bit = 0; bit < 12; bit++)
                MarkCell(markerFrame, 28 + bit * 10, white: (sequence & (1 << bit)) != 0);
            source.PublishFrame(markerFrame);
        }

        void Quit(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
        }
    }

    private static AppSettings Appearance(bool white, double opacity) => AppSettings.Defaults with
    {
        FontSize = 30,
        TextWidth = 335,
        Layout = OverlayLayout.CaptionLeft,
        ScrollMode = CaptionScrollMode.Bounce,
        TextColor = white ? "#FFFFFF" : Red,
        BarColor = white ? "#FFFFFF" : Blue,
        Opacity = opacity
    };

    private static void Prepare(BroadcastWindow output, AppSettings settings)
    {
        output.ApplySettings(settings);
        output.SetPlayback(BroadcastPlayback.Playing, Title, Artist, "fixture", 1);
        output.SetBands(Bands);
    }

    private static (int TextCore, int TextEdge, int BarCore, int BarEdge) FindProbes(byte[] pixels)
    {
        int textCore = -1, textEdge = -1, barCore = -1, barEdge = -1;
        for (var index = 0; index < pixels.Length; index += 4)
        {
            var x = index / 4 % Width;
            var alpha = pixels[index + 3];
            var (blue, green, red) = (pixels[index], pixels[index + 1], pixels[index + 2]);
            if (x < SpectrumStart)
            {
                if (alpha == 255 && red == 242 && green == 41 && blue == 24)
                    textCore = index;
                if (alpha is > 24 and < 230 && red > blue + 12)
                    textEdge = index;
            }
            else
            {
                if (alpha == 255 && blue == 237 && green == 73 && red == 27)
                    barCore = index;
                if (alpha is > 0 and < 255 && blue > red + 8)
                    barEdge = index;
            }
        }
        Require(textCore >= 0 && textEdge >= 0 && barCore >= 0 && barEdge >= 0,
            $"Missing an expected asymmetric BGRA foreground probe. Text {textCore}/{textEdge}, bars {barCore}/{barEdge}.");
        return (textCore, textEdge, barCore, barEdge);
    }

    private static void MarkCell(byte[] frame, int left, bool white)
    {
        var channel = white ? byte.MaxValue : byte.MinValue;
        for (var y = 108; y < 116; y++)
        for (var x = left; x < left + 8; x++)
        {
            var index = y * Stride + x * 4;
            frame[index] = frame[index + 1] = frame[index + 2] = channel;
            frame[index + 3] = 255;
        }
    }

    private static void WriteReference(string directory, byte[] pixels)
    {
        File.WriteAllBytes(Path.Combine(directory, "reference.pbgra32"), pixels);
        var bitmap = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Pbgra32, null, pixels, Stride);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(directory, "reference.png"));
        encoder.Save(file);
    }

    private static void FlushRender() =>
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);

    private static void WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var frame = new DispatcherFrame();
        var started = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            if (condition() || started.Elapsed >= timeout)
                frame.Continue = false;
        };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Require(condition(), "The detached caption did not advance within its expected wake-up interval.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
