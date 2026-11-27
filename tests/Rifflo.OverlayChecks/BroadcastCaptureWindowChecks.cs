using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using Rifflo.Overlay;
using Rifflo.Settings;

internal static class BroadcastCaptureWindowChecks
{
    private const int ExtendedStyle = -20;
    private const long Transparent = 0x20;
    private const long ToolWindow = 0x80;
    private const long Layered = 0x00080000;
    private const long NoActivate = 0x08000000;

    public static void Run()
    {
        CheckParkingCoordinates();
        using var frames = new OverlayFrameClock();
        var real = new OverlayWindow(preview: false, frames);
        var preview = new OverlayWindow(preview: true, frames);

        try
        {
            var settings = AppSettings.Defaults with { BroadcastCaptureEnabled = true, PositionLocked = true };
            ApplySettings(settings);

            // Force WPF to create real HWNDs without showing either window on the desktop.
            var realInterop = new WindowInteropHelper(real);
            var previewInterop = new WindowInteropHelper(preview);
            var realHandle = realInterop.EnsureHandle();
            var previewHandle = previewInterop.EnsureHandle();
            Require(realHandle != previewHandle && realHandle != 0 && previewHandle != 0,
                "Real and preview overlays must have separate valid HWNDs.");
            using var output = new BroadcastNativeWindow();
            Require(output.Handle != realHandle && output.Handle != previewHandle,
                "Live output must have a native HWND separate from the desktop and preview windows.");
            CheckIdentity(output.Handle);
            CheckStyle(output.Handle, expectedToolWindow: false, expectedTransparent: true, "output", expectedLayered: false);
            output.Present(transparent: true);
            CheckStyle(output.Handle, expectedToolWindow: false, expectedTransparent: true, "output");
            output.Present(transparent: false);
            CheckConstantDesktopAlpha(output.Handle);
            Require(!IsWindowVisible(output.Handle), "Native identity checks must leave the output hidden.");
            CheckStyle(output.Handle, expectedToolWindow: false, expectedTransparent: true, "output");

            CheckWindows(settings);
            foreach (var (broadcast, locked, live) in new[]
            {
                (true, false, true),
                (true, true, true),
                (false, true, true),
                (false, false, true),
                (true, false, true),
                (true, false, false),
                (false, false, false)
            })
            {
                settings = settings with { BroadcastCaptureEnabled = broadcast, PositionLocked = locked, LiveCaptureEnabled = live };
                ApplySettings(settings);
                CheckWindows(settings);
            }

            void CheckWindows(AppSettings state)
            {
                Require(realInterop.Handle == realHandle && previewInterop.Handle == previewHandle,
                    "Hot changes must preserve both original HWNDs.");
                CheckStyle(realHandle, expectedToolWindow: true, state.PositionLocked, "real");
                CheckStyle(previewHandle, expectedToolWindow: true, state.PositionLocked, "preview");
            }
        }
        finally
        {
            preview.Close();
            real.Close();
        }

        CheckStaticCaption(frames);
        Require(ReadSeparateProcessIdentity() == ReadSeparateProcessIdentity(),
            "Separate process starts must advertise identical class, title and size.");
        Console.WriteLine("Broadcast HWND checks passed: stable screen placement, display mode styles, desktop/preview isolation, static caption and cross-process identity.");

        void ApplySettings(AppSettings settings)
        {
            real.ApplySettings(settings);
            preview.ApplySettings(settings);
        }
    }

    private static void CheckParkingCoordinates()
    {
        var displays = new[]
        {
            new DesktopWindow.Rect { Left = 0, Top = 0, Right = 1920, Bottom = 1080 },
            new DesktopWindow.Rect { Left = -2560, Top = -900, Right = 2560, Bottom = 1440 },
            new DesktopWindow.Rect { Left = 0, Top = -2160, Right = 5120, Bottom = 2160 }
        };
        foreach (var desktop in displays)
        {
            var parked = BroadcastNativeWindow.ResolveParkingOrigin(desktop, BroadcastWindow.Width);
            Require(parked.X > desktop.Right && parked.Y == desktop.Top,
                "A parking position must be outside the entire virtual desktop, including offset monitors.");
        }

        var secondary = new DesktopWindow.Rect { Left = -1920, Top = -1080, Right = 0, Bottom = 0 };
        var displayOrigin = BroadcastNativeWindow.ResolveDisplayOrigin(secondary, BroadcastWindow.Width, BroadcastWindow.Height);
        Require(displayOrigin.X == -1912 && displayOrigin.Y == -1072,
            "Monitor placement must use physical offsets for displays left of or above the primary.");
        var tightDisplay = new DesktopWindow.Rect { Left = 0, Top = 0, Right = 644, Bottom = 130 };
        var tightOrigin = BroadcastNativeWindow.ResolveDisplayOrigin(tightDisplay, BroadcastWindow.Width, BroadcastWindow.Height);
        Require(tightOrigin.X == 4 && tightOrigin.Y == 2, "The entire frame must fit without the usual inset on a tight display.");

        var disconnected = BroadcastNativeWindow.ResolveParkingOrigin(null, BroadcastWindow.Width);
        Require(disconnected.X < -10000 && disconnected.Y < -10000,
            "Display enumeration with no usable bounds must fall back away from the visible origin.");
    }

    private static void CheckStaticCaption(OverlayFrameClock frames)
    {
        var caption = new CaptionPanel(frames);
        caption.SetViewport(160, CaptionScrollMode.Loop);
        caption.SetAppearance(36, System.Windows.Media.Brushes.White);
        caption.SetDetachedActive(true);
        try
        {
            foreach (var message in new[] { "等待播放", "音乐已暂停" })
            {
                caption.SetTrack(message, "", marqueeEnabled: false);
                Arrange();
                Require(caption.ContentWidth > 0 && caption.ContentWidth <= caption.ActualWidth &&
                    caption.Offset == 0 && !caption.IsScrolling,
                    $"'{message}' should fit within the narrowest supported viewport without scrolling.");
            }

            caption.SetTrack(new string('W', 40), "");
            Arrange();
            Require(caption.ContentWidth > caption.ActualWidth && caption.IsScrolling,
                "An overflowing playing title must schedule scrolling even with a detached render root.");
        }
        finally
        {
            caption.SetDetachedActive(false);
        }

        void Arrange()
        {
            caption.Measure(new Size(160, 70));
            caption.Arrange(new Rect(caption.DesiredSize));
        }
    }

    internal static void WriteIdentity()
    {
        using var window = new BroadcastNativeWindow();
        Console.WriteLine(CheckIdentity(window.Handle));
    }

    internal static string CheckIdentity(nint hwnd)
    {
        var name = new StringBuilder(128);
        var title = new StringBuilder(128);
        Require(GetClassName(hwnd, name, name.Capacity) > 0 && name.ToString() == "Rifflo.BroadcastOutput",
            "The native output class must be stable.");
        Require(GetWindowText(hwnd, title, title.Capacity) > 0 && title.ToString() == "Rifflo 直播输出",
            "The native output title must have its dedicated name.");
        Require(DesktopWindow.GetWindowRect(hwnd, out var bounds) &&
            bounds.Width == 640 && bounds.Height == 128,
            $"The native output must have the fixed 640×128 rectangle, actual {bounds.Width}×{bounds.Height}.");
        return $"{name}|{title}|{bounds.Width}x{bounds.Height}";
    }

    internal static void CheckConstantDesktopAlpha(nint hwnd)
    {
        Require(GetLayeredWindowAttributes(hwnd, out _, out var opacity, out var flags) && opacity == 1 && flags == 2,
            "The keyed output must use exactly 1/255 desktop opacity and retain the complete RGB source.");
    }

    private static string ReadSeparateProcessIdentity()
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the test host.");
        var options = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            options.ArgumentList.Add(typeof(BroadcastCaptureWindowChecks).Assembly.Location);
        options.ArgumentList.Add("--broadcast-identity");
        using var process = Process.Start(options) ?? throw new InvalidOperationException("Cannot start identity check.");
        Require(process.WaitForExit(10000) && process.ExitCode == 0, "The identity child process must complete successfully.");
        return process.StandardOutput.ReadToEnd().Trim();
    }

    private static void CheckStyle(nint hwnd, bool expectedToolWindow, bool expectedTransparent, string window, bool expectedLayered = true)
    {
        var style = GetWindowLongPtr(hwnd, ExtendedStyle).ToInt64();
        Require((style & NoActivate) != 0 && ((style & Layered) != 0) == expectedLayered,
            $"The {window} window must remain no-activate and use the expected layered style. Actual style {style:X8}.");
        Require(((style & ToolWindow) != 0) == expectedToolWindow,
            $"The {window} window's tool style should be {expectedToolWindow}. Actual style {style:X8}.");
        Require(((style & Transparent) != 0) == expectedTransparent,
            $"The {window} window's transparent hit testing should be {expectedTransparent}. Actual style {style:X8}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hwnd, StringBuilder name, int length);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hwnd, StringBuilder title, int length);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool GetLayeredWindowAttributes(nint hwnd, out uint color, out byte opacity, out uint flags);
}
