using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Rifflo.Overlay;
using Rifflo.Settings;

internal static class CaptionSessionChecks
{
    private const string Artist = "Artist";
    private const string Source = "Microsoft.Edge";
    private const long FirstSession = 41;
    private const long SecondSession = 42;
    private const double ScrollOffset = 65;
    private static readonly string Title = "A familiar title " + new string('W', 30);

    public static void Run()
    {
        using var clock = new OverlayFrameClock();
        CheckDesktop(clock);
        CheckBrowserFrames(clock);
        Console.WriteLine("Caption session changes restart identical desktop and broadcast titles while steady session updates preserve motion.");
    }

    private static void CheckDesktop(OverlayFrameClock clock)
    {
        var overlay = new OverlayWindow(preview: false, clock);
        try
        {
            overlay.ApplySettings(AppSettings.Defaults);
            overlay.SetTrack(Title, Artist, Source, sessionId: FirstSession);
            var surface = (OverlaySurface)overlay.Content;
            surface.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            surface.Arrange(new Rect(surface.DesiredSize));
            var caption = surface.Caption;
            var width = AdvanceMarquee(caption);

            overlay.SetTrack(Title, Artist, "MICROSOFT.EDGE", sessionId: FirstSession);
            Require(overlay.GetLayoutDiagnostics().CaptionOffset == ScrollOffset,
                "Repeated metadata from the same desktop session should preserve the offset.");

            overlay.SetTrack(Title, Artist, Source, sessionId: SecondSession);
            Require(overlay.GetLayoutDiagnostics().CaptionOffset == 0 && caption.ContentWidth == width,
                "Switching to a new desktop session with identical metadata should restart the measured caption.");
        }
        finally
        {
            overlay.Close();
        }
    }

    private static void CheckBrowserFrames(OverlayFrameClock clock)
    {
        using var output = new BroadcastWindow(clock);
        output.ApplySettings(AppSettings.Defaults with { SpectrumEnabled = false });
        byte[]? latest = null;
        output.SetBrowserFrameConsumer(frame => latest = frame.ToArray());
        output.SetPlayback(BroadcastPlayback.Playing, Title, Artist, Source, sessionId: FirstSession);
        PumpRender();
        Require(latest is not null, "The initial browser frame must be published.");
        var initial = latest!;
        var caption = ((OverlaySurface)typeof(BroadcastWindow).GetField("_surface", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(output)!).Caption;
        var width = AdvanceMarquee(caption);
        PumpRender();
        var moved = latest!;
        Require(!moved.AsSpan().SequenceEqual(initial), "Moving an overflowing caption should visibly change the browser frame.");

        output.SetPlayback(BroadcastPlayback.Playing, Title, Artist, Source, sessionId: FirstSession);
        PumpRender();
        Require(caption.Offset == ScrollOffset && ReferenceEquals(moved, latest),
            "Repeated metadata from the same broadcast session should preserve the offset and skip republishing.");

        output.SetPlayback(BroadcastPlayback.Playing, Title, Artist, Source, sessionId: SecondSession);
        PumpRender();
        Require(caption.Offset == 0 && caption.ContentWidth == width && latest!.AsSpan().SequenceEqual(initial),
            "Switching to a new broadcast session with identical metadata should publish the beginning of the caption again.");
    }

    private static double AdvanceMarquee(CaptionPanel caption)
    {
        var width = caption.ContentWidth;
        Require(width > caption.ActualWidth + ScrollOffset, "The fixture caption must overflow past the simulated offset.");
        typeof(CaptionPanel).GetMethod("SetOffset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<double>>(caption)(ScrollOffset);
        return width;
    }

    private static void PumpRender() => Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
