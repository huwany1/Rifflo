using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Rifflo.Overlay;
using Rifflo.Settings;

internal static class OverlayPlacementChecks
{
    private const int WindowPositionChanging = 0x0046;
    private const int WindowPositionChanged = 0x0047;
    private const uint KeepSize = 0x0001;
    private const uint KeepPosition = 0x0002;

    internal static void Run()
    {
        var primary = DesktopWindow.FindPrimaryWorkArea() ??
            throw new InvalidOperationException("Desktop placement checks need a primary work area.");
        var target = FindSecondaryWorkArea(primary) ?? primary;
        using var frames = new OverlayFrameClock();
        var overlay = new OverlayWindow(preview: false, frames);
        DesktopWindow.Rect? firstVisibleBounds = null;
        uint firstVisibleDpi = 0;
        WorkArea? movingIntoArea = null;
        DesktopWindow.Rect? firstProposedMove = null;
        var settings = AppSettings.Defaults with
        {
            FontSize = 12,
            TextWidth = AppSettings.MaximumTextWidth,
            Layout = OverlayLayout.CaptionLeft
        };
        overlay.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(overlay).Handle;
            HwndSource.FromHwnd(handle).AddHook(ObserveWindow);
        };

        try
        {
            overlay.ApplySettings(settings);
            overlay.SetTrack("A track on the desktop", "Artist");
            CheckFirstVisible("initial default", null, primary);
            overlay.SetShown(false);

            overlay.ApplySettings(settings with { FontSize = 36, Layout = OverlayLayout.SpectrumAbove });
            var saved = new OverlayPosition(target.Right - 1, target.Bottom - 1) { MonitorId = target.MonitorId };
            CheckFirstVisible("restored near the right and bottom edges", saved, target);

            overlay.ApplySettings(settings with { FontSize = 36 });
            var primaryEdge = new OverlayPosition(primary.Right - 1, primary.Bottom - 1) { MonitorId = primary.MonitorId };
            CheckVisiblePosition("moved to the primary screen edge", primaryEdge, primary);
            CheckVisiblePosition("moved to a saved screen edge", saved, target);
            CheckVisiblePosition("reset while visible", null, primary);
            overlay.SetShown(false);

            var invalidations = 0;
            overlay.PositionInvalidated += () => invalidations++;
            var missing = saved with { MonitorId = "disconnected-test-monitor" };
            CheckFirstVisible("recovered from a disconnected display", missing, primary);
            if (invalidations != 1)
                throw new InvalidOperationException("Recovering a saved position should invalidate it exactly once.");

            Console.WriteLine($"Overlay HWND placement passed for initial display, restore, visible moves and recovery at {primary.Dpi}/{target.Dpi} DPI.");
            if (target.Dpi == primary.Dpi)
                Console.WriteLine("Overlay HWND placement at mixed DPI requires displays with different scaling.");
        }
        finally
        {
            overlay.Close();
        }

        void CheckFirstVisible(string scenario, OverlayPosition? saved, WorkArea area)
        {
            firstVisibleBounds = null;
            overlay.SetPosition(saved);
            overlay.SetShown(true);
            Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
            if (firstVisibleBounds is not { } first || !overlay.TryGetBounds(out var actual))
                throw new InvalidOperationException($"No visible HWND was observed for {scenario}.");
            if (firstVisibleDpi != area.Dpi || first.Left != actual.Left || first.Top != actual.Top ||
                first.Right != actual.Right || first.Bottom != actual.Bottom)
                throw new InvalidOperationException($"The overlay was first visible at [{first.Left}, {first.Top}, {first.Right}, {first.Bottom}] " +
                    $"at {firstVisibleDpi} DPI for {scenario}, then settled at [{actual.Left}, {actual.Top}, {actual.Right}, {actual.Bottom}] " +
                    $"on the {area.Dpi} DPI target.");

            CheckPosition(scenario, saved, area, actual);
        }

        void CheckVisiblePosition(string scenario, OverlayPosition? saved, WorkArea area)
        {
            var handle = new WindowInteropHelper(overlay).Handle;
            var beforeDpi = GetDpiForWindow(handle);
            movingIntoArea = area;
            firstProposedMove = null;
            overlay.SetPosition(saved);
            Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
            movingIntoArea = null;
            if (!overlay.IsVisible || !overlay.TryGetBounds(out var actual))
                throw new InvalidOperationException($"No visible HWND was observed for {scenario}.");

            var actualDpi = GetDpiForWindow(handle);
            if (actualDpi != area.Dpi)
                throw new InvalidOperationException($"The overlay kept {actualDpi} DPI after {scenario}, expected {area.Dpi} DPI.");

            if (beforeDpi != area.Dpi)
            {
                if (firstProposedMove is not { } first)
                    throw new InvalidOperationException($"No physical move into the {area.Dpi} DPI work area was observed for {scenario}.");
                if (first.Right > area.Right || first.Bottom > area.Bottom)
                    throw new InvalidOperationException($"The first physical move for {scenario} reached ({first.Right}, {first.Bottom}), " +
                        $"past the {area.Dpi} DPI work area at ({area.Right}, {area.Bottom}).");
            }

            CheckPosition(scenario, saved, area, actual);
        }

        void CheckPosition(string scenario, OverlayPosition? saved, WorkArea area, DesktopWindow.Rect actual)
        {
            var savedArea = saved is not null && area.MatchesMonitor(saved) ? area : (WorkArea?)null;
            var expected = PlacementMath.Resolve(saved, savedArea,
                primary, actual.Width * 96.0 / area.Dpi, actual.Height * 96.0 / area.Dpi).Position;
            if (actual.Left != expected.X || actual.Top != expected.Y || actual.Right > area.Right || actual.Bottom > area.Bottom)
                throw new InvalidOperationException($"The overlay was not clamped to the expected work area for {scenario}.");
        }

        nint ObserveWindow(nint window, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message == WindowPositionChanged && firstVisibleBounds is null && IsWindowVisible(window) &&
                DesktopWindow.GetWindowRect(window, out var bounds))
            {
                firstVisibleBounds = bounds;
                firstVisibleDpi = GetDpiForWindow(window);
            }

            if (message == WindowPositionChanging && firstProposedMove is null && movingIntoArea is { } destination)
            {
                var proposed = Marshal.PtrToStructure<WindowPosition>(lParam);
                if ((proposed.Flags & KeepPosition) == 0 && proposed.X >= destination.Left && proposed.X < destination.Right &&
                    proposed.Y >= destination.Top && proposed.Y < destination.Bottom && DesktopWindow.GetWindowRect(window, out var current))
                {
                    var keepSize = (proposed.Flags & KeepSize) != 0;
                    firstProposedMove = new DesktopWindow.Rect
                    {
                        Left = proposed.X,
                        Top = proposed.Y,
                        Right = proposed.X + (keepSize ? current.Width : proposed.Width),
                        Bottom = proposed.Y + (keepSize ? current.Height : proposed.Height)
                    };
                }
            }

            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition
    {
        public nint Window;
        public nint InsertAfter;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public uint Flags;
    }

    private static WorkArea? FindSecondaryWorkArea(WorkArea primary)
    {
        WorkArea? secondary = null;
        EnumDisplayMonitors(0, 0, FindSecondary, 0);
        return secondary;

        bool FindSecondary(nint monitor, nint dc, ref DesktopWindow.Rect bounds, nint data)
        {
            if (DesktopWindow.GetWorkArea(monitor) is not { } area || area == primary)
                return true;
            secondary = area;
            return area.Dpi == primary.Dpi;
        }
    }

    private delegate bool MonitorEnumerator(nint monitor, nint dc, ref DesktopWindow.Rect bounds, nint data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorEnumerator callback, nint data);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
}
