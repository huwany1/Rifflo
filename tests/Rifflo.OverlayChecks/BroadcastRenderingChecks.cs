using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Rifflo.Overlay;
using Rifflo.Settings;

internal static class BroadcastRenderingChecks
{
    private const int Green = 0x00FF00;
    private const int Magenta = 0xFF00FF;
    private const int SpectrumStart = 185;
    private const int Close = 0x0010;
    private const int Print = 0x0317;
    private const int PrintClient = 0x0318;
    private const int ClientArea = 0x0004;
    private const uint ClientOnly = 0x00000001;
    private const uint RenderFullContent = 0x00000002;
    private const int Sentinel = unchecked((int)0xCCBA4321);
    private static readonly float[] ChromaBands = [0, 0, 0, .07f, .1f, .44f, .73f, .60f, .47f, .30f, .13f, .07f, .03f, 0, 0, 0, 0, 0, 0, 0];
    private const string ChromaTitle = "海の見える街 (能看见海的街道)";
    private const string ChromaArtist = "久石譲";

    internal static void CheckChromaMatte()
    {
        const uint text = 0xFFF5F7FA;
        const uint bar = 0xFF80FFFF;
        const uint edge = 0x400C2424; // 25% coverage, premultiplied muted cyan.
        const uint black = 0xFF000000;
        foreach (var key in new[] { Colors.Lime, Colors.Magenta, Colors.Blue })
        {
            var keyColor = 0xFF000000u | ((uint)key.R << 16) | ((uint)key.G << 8) | key.B;
            int[] pixels = [0, unchecked((int)0x100B0E0Fu), unchecked((int)text),
                unchecked((int)bar), unchecked((int)edge), unchecked((int)black), unchecked((int)keyColor)];
            new BroadcastChromaMatte(key, 1).Apply(pixels);
            Require((uint)pixels[0] == keyColor && (uint)pixels[1] == keyColor,
                "Uncovered and very faint pixels must reproduce the exact configured RGB key.");
            Require((uint)pixels[2] == text && (uint)pixels[3] == bar &&
                (uint)pixels[5] == black && (uint)pixels[6] == keyColor,
                "Fully opaque custom foregrounds and outlines must retain their exact source RGB.");
            Require((uint)pixels[4] == 0xFF688080u,
                "A covered cyan edge must preserve its hue with neutral protection independent of key color.");

            int[] translucent = [0, unchecked((int)text), unchecked((int)edge)];
            new BroadcastChromaMatte(key, .5).Apply(translucent);
            Require((uint)translucent[0] == keyColor, "The key color must ignore surface opacity.");
            var red = (translucent[1] >> 16) & 255;
            var green = (translucent[1] >> 8) & 255;
            var blue = translucent[1] & 255;
            Require(red == (245 + key.R + 1) / 2 && green == (247 + key.G + 1) / 2 &&
                blue == (250 + key.B + 1) / 2, "A partially opaque interior must mix the chosen color at the expected strength.");
        }

        Console.WriteLine("Broadcast chroma matte checks passed: three exact keys, unchanged covered colors, and opacity-aware edge mixing.");
    }

    internal static void CaptureChromaFrames(string directory)
    {
        Directory.CreateDirectory(directory);
        using var frames = new OverlayFrameClock();
        using var output = new BroadcastWindow(frames);
        var settings = AppSettings.Defaults with
        {
            FontSize = 20,
            TextWidth = 200,
            BarColor = "#80FFFF",
            BarCount = 20,
            Layout = OverlayLayout.SpectrumAbove,
            ScrollMode = CaptionScrollMode.Bounce,
            Opacity = 1
        };
        output.ApplySettings(settings);
        const int width = BroadcastWindow.Width, height = BroadcastWindow.Height;
        using var capture = new CaptureDc(width, height);
        output.SetPlayback(BroadcastPlayback.Playing, ChromaTitle, ChromaArtist, "fixture", 1);
        output.SetBands(ChromaBands);
        output.SetShown(true);
        foreach (var background in Enum.GetValues<BroadcastBackground>())
        {
            output.ApplySettings(settings with { BroadcastBackground = background });
            SaveChromaFrame(output.Handle, capture, directory, background.ToString());
        }
        Console.WriteLine($"Saved native {width} × {height} title and spectrum frames to {directory}.");
    }

    internal static void CapturePublishedChromaFrames(string assemblyPath, string directory)
    {
        Directory.CreateDirectory(directory);
        var assembly = Assembly.LoadFrom(Path.GetFullPath(assemblyPath));
        var settingsType = Resolve("Settings.AppSettings");
        var backgroundType = Resolve("Settings.BroadcastBackground");
        var windowType = Resolve("Overlay.BroadcastWindow");
        using var frames = (IDisposable)Activator.CreateInstance(Resolve("Overlay.OverlayFrameClock"))!;
        using var output = (IDisposable)Activator.CreateInstance(windowType, frames)!;
        var settings = Activator.CreateInstance(settingsType)!;
        Set("FontSize", 20.0);
        Set("TextWidth", 200.0);
        Set("BarColor", "#80FFFF");
        Set("BarCount", 20);
        Set("Layout", Enum.Parse(Resolve("Settings.OverlayLayout"), "SpectrumAbove"));
        Set("ScrollMode", Enum.Parse(Resolve("Settings.CaptionScrollMode"), "Bounce"));
        Set("Opacity", 1.0);
        var apply = windowType.GetMethod("ApplySettings")!;
        apply.Invoke(output, [settings]);
        var setPlayback = windowType.GetMethod("SetPlayback")!;
        object[] playbackArguments = [Enum.Parse(Resolve("Overlay.BroadcastPlayback"), "Playing"), ChromaTitle, ChromaArtist, "fixture", 1L];
        if (setPlayback.GetParameters().Length == 6)
            playbackArguments = [..playbackArguments, Type.Missing];
        setPlayback.Invoke(output, playbackArguments);
        windowType.GetMethod("SetBands")!.CreateDelegate<SetBands>(output)(ChromaBands);
        windowType.GetMethod("SetShown")!.Invoke(output, [true]);
        var handle = (nint)windowType.GetProperty("Handle")!.GetValue(output)!;
        Require(DesktopWindow.GetWindowRect(handle, out var bounds), "The release output must have a measurable native frame.");
        using var capture = new CaptureDc(bounds.Width, bounds.Height);
        foreach (var background in Enum.GetNames(backgroundType))
        {
            // ApplySettings keeps the previous record, so pass a fresh instance for each mode change.
            settings = settingsType.GetMethod("<Clone>$")!.Invoke(settings, null)!;
            Set("BroadcastBackground", Enum.Parse(backgroundType, background));
            apply.Invoke(output, [settings]);
            SaveChromaFrame(handle, capture, directory, background);
        }
        Console.WriteLine($"Saved native {bounds.Width} × {bounds.Height} frames from {assembly.Location} to {directory}.");

        Type Resolve(string name) => assembly.GetType($"Rifflo.{name}", throwOnError: true)!;
        void Set(string name, object value) => settingsType.GetProperty(name)!.SetValue(settings, value);
    }

    private delegate void SetBands(ReadOnlySpan<float> bands);

    private static void SaveChromaFrame(nint handle, CaptureDc capture, string directory, string background)
    {
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
        SendMessage(handle, PrintClient, capture.Handle, ClientArea);
        GdiFlush();
        var pixels = new int[capture.Width * capture.Height];
        Marshal.Copy(capture.Pixels, pixels, 0, pixels.Length);
        var bitmap = BitmapSource.Create(capture.Width, capture.Height, 96, 96, PixelFormats.Pbgra32, null, pixels, capture.Width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(directory, $"rifflo-{background.ToLowerInvariant()}.png"));
        encoder.Save(file);
    }

    internal static void Run()
    {
        using var frames = new OverlayFrameClock();
        using var output = new BroadcastWindow(frames);
        var settings = AppSettings.Defaults with
        {
            Layout = OverlayLayout.CaptionLeft,
            FontSize = 36,
            TextWidth = AppSettings.MinimumTextWidth,
            TextColor = "#FF0000",
            BarColor = "#00FFFF",
            BarCount = 32,
            BroadcastBackground = BroadcastBackground.Green,
            Opacity = 1
        };
        output.ApplySettings(settings);
        const int width = BroadcastWindow.Width, height = BroadcastWindow.Height;
        using var capture = new CaptureDc(width, height);
        var unwritten = Enumerable.Repeat(Sentinel, width * height).ToArray();
        output.SetShown(true);
        var handle = output.Handle;
        var identity = BroadcastCaptureWindowChecks.CheckIdentity(handle);
        Require(DesktopWindow.GetWindowRect(handle, out var initialBounds), "The output must have initial screen bounds.");
        CheckCaptureWindow();

        Capture();
        var waiting = Inspect(Green);
        Require(waiting.CaptionPixels > 20 && waiting.SpectrumPixels > 10,
            $"Waiting needs a visible caption and baseline. Actual: {waiting}.");

        output.SetPlayback(BroadcastPlayback.Playing, string.Concat(Enumerable.Repeat("Take the long way home ", 8)), "Artist", "player", 1);
        output.SetBands(Enumerable.Repeat(0.85f, settings.BarCount).ToArray());
        Capture();
        var playing = Inspect(Green);
        Require(playing.CaptionPixels > 20 && playing.SpectrumPixels > waiting.SpectrumPixels * 2 && playing.CyanPixels > 20,
            "Playing needs visible song pixels and bars raised above the waiting baseline.");

        output.SetPlayback(BroadcastPlayback.Paused);
        output.SetBands([]);
        Capture();
        var paused = Inspect(Green);
        var pausedPixels = ReadCapture();
        Require(paused.CaptionPixels > 20 && paused.CaptionHash != waiting.CaptionHash && paused.CaptionHash != playing.CaptionHash,
            "Pause must render its own static message.");
        Require(paused.FirstSpectrumX == waiting.FirstSpectrumX && Math.Abs(paused.FirstSpectrumX - playing.FirstSpectrumX) <= 1 &&
            paused.SpectrumPixels == waiting.SpectrumPixels,
            "Waiting and pause must share the same anchored spectrum baseline.");

        output.SetPlayback(BroadcastPlayback.Playing, "Current track", "Another artist", "player", 2);
        Capture();
        Require(Inspect(Green).CaptionHash != paused.CaptionHash, "Resume must replace the static message.");

        output.ApplySettings(settings with { BroadcastBackground = BroadcastBackground.Magenta });
        Capture();
        Require(Inspect(Magenta).CaptionPixels > 20, "The alternate key color must preserve the selected red foreground.");
        output.ApplySettings(settings with { BroadcastBackground = BroadcastBackground.Transparent });
        Capture();
        var transparent = Inspect(0);
        Require(transparent.CaptionPixels > 20 && transparent.SpectrumPixels > 10 &&
            transparent.PartiallyTransparentPixels > 0,
            "The Alpha buffer must preserve the antialiased foreground and clear the unused canvas.");
        SendMessage(handle, Close, 0, 0);
        Require(IsWindowVisible(handle), "A close message must keep the capture window available while output is enabled.");
        output.SetPlayback(BroadcastPlayback.Playing, "Next track after close request", "Another artist", "player", 3);
        Capture();
        Require(Inspect(0).CaptionHash != transparent.CaptionHash,
            "The same capture window must present new transparent pixels after a close request.");
        Require(DesktopWindow.GetWindowRect(handle, out var finalBounds) &&
            IsWindowVisible(handle) && output.Handle == handle && identity == BroadcastCaptureWindowChecks.CheckIdentity(handle) &&
            initialBounds.Left == finalBounds.Left && initialBounds.Top == finalBounds.Top,
            "Playback, background changes and rendering must leave the same native identity visible and in place.");
        Console.WriteLine($"HWND {handle:X} | {identity} | frame origin ({finalBounds.Left}, {finalBounds.Top})");
        Console.WriteLine($"Spectrum pixels at baseline and when playing: {paused.SpectrumPixels} and {playing.SpectrumPixels}.");
        Console.WriteLine($"Alpha buffer contains {transparent.PartiallyTransparentPixels} partial-alpha pixels.");
        Console.WriteLine("Broadcast rendering checks passed: native client pixels, keyed RGB and per-pixel Alpha, static pause, stable anchor and HWND.");
        CheckPrintPaths();
        CheckMaximumAppearance();
        output.SetShown(false);
        Require(output.Handle == 0 && !DesktopWindow.GetWindowRect(handle, out _),
            "Disabling output must destroy the capture window even after a close request.");

        void Capture()
        {
            Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
            SendMessage(handle, PrintClient, capture.Handle, ClientArea);
            GdiFlush();
        }

        PixelSummary Inspect(int background)
        {
            var data = new int[width * height];
            Marshal.Copy(capture.Pixels, data, 0, data.Length);
            Require((data[^1] & 0xFFFFFF) == background,
                $"Unused canvas must have the requested background {background:X6}. Actual: {data[^1]:X8}.");
            return Summarize(data, width);
        }

        void CheckPrintPaths()
        {
            Console.WriteLine($"PrintWindow compatibility probe on Windows {Environment.OSVersion.Version}.");
            output.SetPlayback(BroadcastPlayback.Playing, "Capture", "", "player", 3);
            output.SetBands(Enumerable.Repeat(0.85f, settings.BarCount).ToArray());
            var methods = new (string Name, Func<bool> Capture)[]
            {
                ("WM_PRINT", () => { SendMessage(handle, Print, capture.Handle, ClientArea); return true; }),
                ("PrintWindow(0)", () => PrintWindow(handle, capture.Handle, 0)),
                ("PrintWindow(PW_CLIENTONLY)", () => PrintWindow(handle, capture.Handle, ClientOnly)),
                ("PrintWindow(PW_RENDERFULLCONTENT)", () => PrintWindow(handle, capture.Handle, RenderFullContent))
            };
            var modes = new[] { BroadcastBackground.Transparent, BroadcastBackground.Green };
            var exposed = modes.ToDictionary(mode => mode, mode => CaptureMode(mode, "on-screen, uncovered"));
            using var coveringWindow = new HwndSource(new HwndSourceParameters("Rifflo occlusion fixture")
            {
                WindowStyle = unchecked((int)0x90000000), // WS_POPUP | WS_VISIBLE
                ExtendedWindowStyle = 0x08000008, // WS_EX_NOACTIVATE | WS_EX_TOPMOST
                PositionX = initialBounds.Left,
                PositionY = initialBounds.Top,
                Width = width,
                Height = height
            }) { RootVisual = new Border { Background = Brushes.Orange } };
            Require(DesktopWindow.GetWindowRect(coveringWindow.Handle, out var cover) &&
                cover.Left <= initialBounds.Left && cover.Top <= initialBounds.Top &&
                cover.Right >= initialBounds.Right && cover.Bottom >= initialBounds.Bottom &&
                FindWindowAbove(handle, coveringWindow.Handle),
                "The opaque fixture must cover the full target frame from a higher Z order.");

            foreach (var mode in modes)
            {
                var covered = CaptureMode(mode, "on-screen, covered");
                for (var i = 0; i < methods.Length; i++)
                {
                    var sample = covered[i];
                    var identical = sample.Pixels.AsSpan().SequenceEqual(exposed[mode][i].Pixels);
                    Console.WriteLine($"{mode} {methods[i].Name} unchanged by occlusion: {identical}.");
                    // Layered PrintWindow pixels depend on the OS path and flags. Track those as observations.
                    if (mode == BroadcastBackground.Green || i == 0)
                    {
                        Require(sample.Success && identical && sample.Summary.CaptionPixels > 20,
                            $"{mode} {methods[i].Name} should return the same caption under a full occluder.");
                    }
                }
            }

            output.SetPlayback(BroadcastPlayback.Paused);
            output.SetBands([]);
            var updated = CaptureMode(BroadcastBackground.Green, "on-screen, covered after pause");
            var samePauseSpectrum = Enumerable.Range(0, height).All(row =>
                pausedPixels.AsSpan(row * width + SpectrumStart, width - SpectrumStart)
                    .SequenceEqual(updated[1].Pixels.AsSpan(row * width + SpectrumStart, width - SpectrumStart)));
            Require(updated[1].Success && updated[1].Summary.CaptionPixels > 20 &&
                samePauseSpectrum &&
                updated[1].Summary.CaptionHash != exposed[BroadcastBackground.Green][1].Summary.CaptionHash,
                $"PrintWindow must read newly updated pure-color pixels while the source stays fully covered. Expected pause {paused}; " +
                $"playing {exposed[BroadcastBackground.Green][1].Summary}; captured pause {updated[1].Summary}.");
            Console.WriteLine("PrintWindow checks passed: the layered pure-color source stays capturable and updates behind the opaque fixture.");

            (bool Success, int[] Pixels, PixelSummary Summary)[] CaptureMode(BroadcastBackground mode, string position)
            {
                output.ApplySettings(settings with { BroadcastBackground = mode });
                Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
                UpdateWindow(handle);
                DwmFlush();
                return methods.Select(method =>
                {
                    Marshal.Copy(unwritten, 0, capture.Pixels, unwritten.Length);
                    var success = method.Capture();
                    GdiFlush();
                    var pixels = new int[width * height];
                    Marshal.Copy(capture.Pixels, pixels, 0, pixels.Length);
                    var rgb = pixels[^1] & 0xFFFFFF;
                    var summary = Summarize(pixels, width);
                    var untouched = pixels.Count(pixel => pixel == Sentinel);
                    var visible = pixels.Count(pixel => (pixel & 0xFFFFFF) != 0);
                    Console.WriteLine($"{mode} {method.Name} {position}: success={success}, background ARGB=#{pixels[^1]:X8}, " +
                        $"caption={summary.CaptionPixels}, nonblack={visible}, partial-alpha={summary.PartiallyTransparentPixels}, " +
                        $"untouched={untouched}");
                    if (mode == BroadcastBackground.Green)
                        Require(rgb == Green && untouched == 0, "Pure-color capture must contain the designated background without unpainted pixels.");
                    else if (method.Name == "WM_PRINT")
                        Require(pixels[^1] == 0 && summary.PartiallyTransparentPixels > 0,
                            "The directly requested client image should preserve transparent and antialiased pixels.");
                    return (success, pixels, summary);
                }).ToArray();
            }
        }

        void CheckCaptureWindow()
        {
            var enumerated = false;
            EnumWindows((hwnd, _) =>
            {
                enumerated |= hwnd == handle;
                return !enumerated;
            }, 0);
            Require(enumerated && IsWindowVisible(handle) && !IsIconic(handle),
                "The parked capture window must remain visible to enumeration and out of the minimized state.");
            var monitor = MonitorFromWindow(handle, 0);
            var display = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            Require(monitor != 0 && GetMonitorInfo(monitor, ref display) &&
                initialBounds.Left >= display.Bounds.Left && initialBounds.Top >= display.Bounds.Top &&
                initialBounds.Right <= display.Bounds.Right && initialBounds.Bottom <= display.Bounds.Bottom,
                "The complete frame must fit inside a physical monitor for window capture.");
            BroadcastCaptureWindowChecks.CheckConstantDesktopAlpha(handle);
            Console.WriteLine($"Physical monitor: ({display.Bounds.Left}, {display.Bounds.Top})–({display.Bounds.Right}, {display.Bounds.Bottom}). " +
                $"Visible, enumerable, non-minimized capture HWND: ({initialBounds.Left}, {initialBounds.Top})–({initialBounds.Right}, {initialBounds.Bottom}).");

            const uint keepOrderAndFocus = 0x0014;
            Require(SetWindowPos(handle, 0, 0, 0, 500, 80, keepOrderAndFocus),
                "The move/resize probe must reach the window procedure.");
            SendMessage(handle, DesktopWindow.DisplayChange, 0, 0);
            SendMessage(handle, DesktopWindow.SettingChange, 0, 0);
            SendMessage(handle, 0x02E0, 0, 0); // WM_DPICHANGED.
            Require(DesktopWindow.GetWindowRect(handle, out var after) &&
                initialBounds.Left == after.Left && initialBounds.Top == after.Top &&
                identity == BroadcastCaptureWindowChecks.CheckIdentity(handle),
                "Repositioning and topology or DPI notifications must preserve capture placement and fixed dimensions.");
            Console.WriteLine("Move/resize and display, setting and DPI message probes preserved the 640×128 frame.");
        }

        void CheckMaximumAppearance()
        {
            var widest = settings with { TextWidth = AppSettings.MaximumTextWidth };
            output.SetPlayback(BroadcastPlayback.Playing, "悠久の道を歩く歌 " + new string('W', 70), "Fixture", "player", 4);
            output.SetBands(Enumerable.Repeat(0.85f, settings.BarCount).ToArray());
            CheckLayout(OverlayLayout.CaptionLeft, 13, 362, 615, 626);
            CheckLayout(OverlayLayout.SpectrumLeft, 278, 626, 252, 266);
            CheckLayout(OverlayLayout.CaptionAbove, 13, 626, 252, 266);
            CheckLayout(OverlayLayout.SpectrumAbove, 13, 626, 252, 266);
            output.ApplySettings(widest with { SpectrumEnabled = false, BroadcastBackground = BroadcastBackground.Blue });
            Capture();
            var pixels = ReadCapture();
            Require((pixels[^1] & 0xFFFFFF) == 0x0000FF &&
                CountColor(pixels, 0x00FFFF, 0, width - 1) == 0 &&
                CountColor(pixels, 0xFF0000, 13, 626) > 400 &&
                output.Handle == handle && identity == BroadcastCaptureWindowChecks.CheckIdentity(handle),
                "Blue mode with its spectrum disabled must retain the maximum caption and the 640×128 HWND.");
            BroadcastCaptureWindowChecks.CheckConstantDesktopAlpha(handle);
            Console.WriteLine("Maximum geometry checks passed: 36 DIP title, full 32-bar spectrum, all layout orders and fixed 640×128 HWND.");

            void CheckLayout(OverlayLayout layout, int textLeft, int textRight, int lastBarLeft, int lastBarRight)
            {
                output.ApplySettings(widest with { Layout = layout });
                Capture();
                var frame = ReadCapture();
                var captionPixels = CountColor(frame, 0xFF0000, textLeft, textRight);
                var lastBarPixels = CountColor(frame, 0x00FFFF, lastBarLeft, lastBarRight);
                Require((frame[^1] & 0xFFFFFF) == Green &&
                    captionPixels > 400 && captionPixels == CountColor(frame, 0xFF0000, 0, width - 1) &&
                    lastBarPixels > 60 && output.Handle == handle &&
                    identity == BroadcastCaptureWindowChecks.CheckIdentity(handle),
                    $"{layout} must preserve caption and final spectrum bar within the fixed frame. Caption={captionPixels}, last bar={lastBarPixels}.");
                Console.WriteLine($"{layout}: {captionPixels} solid caption pixels and {lastBarPixels} solid pixels in the final bar's region.");
            }
        }

        int[] ReadCapture()
        {
            var frame = new int[width * height];
            Marshal.Copy(capture.Pixels, frame, 0, frame.Length);
            return frame;
        }

        int CountColor(int[] pixels, int color, int left, int right)
        {
            var found = 0;
            for (var row = 0; row < height; row++)
            {
                for (var column = left; column <= right; column++)
                {
                    if ((pixels[row * width + column] & 0xFFFFFF) == color)
                        found++;
                }
            }
            return found;
        }
    }

    private static PixelSummary Summarize(ReadOnlySpan<int> pixels, int width)
    {
        var captionPixels = 0;
        var captionHash = new HashCode();
        var spectrumPixels = 0;
        var cyanPixels = 0;
        var firstSpectrumX = width;
        var partial = 0;
        for (var index = 0; index < pixels.Length; index++)
        {
            var color = pixels[index];
            var x = index % width;
            var red = (color >> 16) & 255;
            var green = (color >> 8) & 255;
            var blue = color & 255;
            var alpha = (color >> 24) & 255;
            if (x < SpectrumStart && red > 150 && green < 100 && blue < 100)
            {
                captionPixels++;
                captionHash.Add(index);
            }
            if (x >= SpectrumStart && color != pixels[^1])
            {
                spectrumPixels++;
                firstSpectrumX = Math.Min(firstSpectrumX, x);
                if (red < 90 && green > 150 && blue > 150)
                    cyanPixels++;
            }
            if (alpha is > 0 and < 255)
                partial++;
        }
        return new(captionPixels, captionHash.ToHashCode(), spectrumPixels, firstSpectrumX, partial, cyanPixels);
    }

    private static bool FindWindowAbove(nint target, nint expected)
    {
        const uint previous = 3;
        for (var hwnd = GetWindow(target, previous); hwnd != 0; hwnd = GetWindow(hwnd, previous))
        {
            if (hwnd == expected)
                return true;
        }
        return false;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private readonly record struct PixelSummary(int CaptionPixels, int CaptionHash, int SpectrumPixels, int FirstSpectrumX,
        int PartiallyTransparentPixels, int CyanPixels);

    private sealed class CaptureDc : IDisposable
    {
        private readonly nint _bitmap;
        private readonly nint _previous;

        internal CaptureDc(int width, int height)
        {
            Width = width;
            Height = height;
            Handle = CreateCompatibleDC(0);
            _bitmap = CreateDIBSection(0, new BitmapHeader(40, Width, -Height, 1, 32, 0, 0, 0, 0, 0, 0),
                0, out var capture, 0, 0);
            Pixels = capture;
            _previous = SelectObject(Handle, _bitmap);
            if (Handle == 0 || Pixels == 0 || _previous == 0)
            {
                Dispose();
                throw new InvalidOperationException("Could not allocate the native capture buffer.");
            }
        }

        internal nint Handle { get; }
        internal nint Pixels { get; }
        internal int Width { get; }
        internal int Height { get; }

        public void Dispose()
        {
            if (_previous != 0)
                SelectObject(Handle, _previous);
            DeleteObject(_bitmap);
            DeleteDC(Handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct BitmapHeader(uint Size, int Width, int Height, ushort Planes, ushort Bits, uint Compression,
        uint ImageSize, int DensityX, int DensityY, uint ColorsUsed, uint ImportantColors);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint window, nint target, uint flags);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool UpdateWindow(nint hwnd);
    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowEnumerator callback, nint parameter);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint source);
    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint dc, in BitmapHeader info, uint colorUsage, out nint pixels, nint section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);

    private delegate bool WindowEnumerator(nint window, nint parameter);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public DesktopWindow.Rect Bounds;
        public DesktopWindow.Rect WorkArea;
        public uint Flags;
    }
}
