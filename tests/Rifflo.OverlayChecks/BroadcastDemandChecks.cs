using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

internal static class BroadcastDemandChecks
{
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    internal static void Run(string assemblyPath)
    {
        var product = Assembly.LoadFrom(Path.GetFullPath(assemblyPath));
        var application = (Application)Activator.CreateInstance(ProductType(product, "App"))!;
        application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var directory = Directory.CreateTempSubdirectory("Rifflo-BroadcastDemand-");
        try
        {
            var profilePath = Path.Join(directory.FullName, "settings.json");
            CheckRecovery(product, application, profilePath, withBrowser: false);
            CheckRecovery(product, application, profilePath, withBrowser: true);
            CheckDesktopOnlyPauseTail(product, application, profilePath);
        }
        finally
        {
            application.Shutdown();
            directory.Delete();
        }
    }

    private static void CheckRecovery(Assembly product, Application application, string profilePath, bool withBrowser)
    {
        var settings = Activator.CreateInstance(ProductType(product, "Settings.AppSettings"))!;
        settings.GetType().GetProperty("BroadcastCaptureEnabled")!.SetValue(settings, true);
        var store = Activator.CreateInstance(ProductType(product, "Settings.SettingsStore"), profilePath)!;
        using var controller = (IDisposable)Activator.CreateInstance(ProductType(product, "AppController"),
            application, "Rifflo Audit", null, store, settings, null, null)!;
        Invoke(controller, "UpdateBroadcastOutputs");
        Invoke(controller, "ToggleVisibility");
        var output = ReadField(controller, "_broadcast")!;
        var handle = NativeHandle(output);
        Require(handle != 0, "The test must start with a native capture window.");
        if (withBrowser)
            Invoke(output, "SetBrowserFrameConsumer", (Action<ReadOnlySpan<byte>>)IgnoreBrowserFrame);

        ApplyTrack("Playing before window loss");
        Require(ReadField(controller, "_requestedSource") is not null, "A working capture output must request audio with the desktop hidden.");
        Require(DestroyWindow(handle), "Only the test's own capture window must be lost.");
        ApplyTrack("Playing after window loss");
        application.Dispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
        Require(NativeHandle(output) == 0, "A native presentation failure must release the window before retry.");
        Require((ReadField(controller, "_requestedSource") is not null) == withBrowser,
            "A hidden desktop window must request audio after native output fails only while an OBS consumer remains.");

        var retryFrame = new DispatcherFrame();
        var retryWait = Stopwatch.StartNew();
        var watchRetry = new DispatcherTimer(DispatcherPriority.ApplicationIdle, application.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(25)
        };
        watchRetry.Tick += (_, _) =>
        {
            if (NativeHandle(output) != 0 || retryWait.Elapsed >= TimeSpan.FromSeconds(4))
                retryFrame.Continue = false;
        };
        watchRetry.Start();
        try { Dispatcher.PushFrame(retryFrame); }
        finally { watchRetry.Stop(); }
        Require(NativeHandle(output) != 0, "A successful retry must bring back the native capture window.");
        Require(ReadField(controller, "_requestedSource") is not null, "Restoring native output must restore audio capture demand.");
        Console.WriteLine($"Native broadcast loss and recovery checks passed with OBS consumer = {withBrowser}.");

        void ApplyTrack(string title)
        {
            var playing = Enum.Parse(ProductType(product, "Media.PlayState"), "Playing");
            var track = Activator.CreateInstance(ProductType(product, "Media.TrackState"), "Rifflo.Audit.NoRealSource.exe", title, "", playing)!;
            Invoke(controller, "ApplyTrack", track);
        }
    }

    private static void CheckDesktopOnlyPauseTail(Assembly product, Application application, string profilePath)
    {
        var settings = Activator.CreateInstance(ProductType(product, "Settings.AppSettings"))!;
        settings.GetType().GetProperty("BroadcastCaptureEnabled")!.SetValue(settings, true);
        var store = Activator.CreateInstance(ProductType(product, "Settings.SettingsStore"), profilePath)!;
        using var controller = (IDisposable)Activator.CreateInstance(ProductType(product, "AppController"),
            application, "Rifflo Audit", null, store, settings, null, null)!;
        Invoke(controller, "UpdateBroadcastOutputs");
        var desktop = (Window)ReadField(controller, "_real")!;
        var spectrum = ReadField(controller, "_broadcastSpectrum")!;
        Require(NativeHandle(ReadField(controller, "_broadcast")!) != 0, "The test must start with a native capture window.");
        ApplyTrack("Playing", Stopwatch.GetTimestamp(), desktopTail: false);
        Require(desktop.IsVisible && Playback() == "Playing", "Playback should begin on both outputs.");

        var pausedAt = Stopwatch.GetTimestamp();
        ApplyTrack("Paused", pausedAt, desktopTail: false);
        Require(desktop.IsVisible && Playback() == "Paused", "A current paused title should remain paused on the broadcast output.");
        ApplyTrack("Paused", pausedAt, desktopTail: true);
        Require(desktop.IsVisible && Playback() == "Waiting",
            "When session metadata becomes empty, only the desktop should retain the caption during its pause tail.");
        var status = (string)controller.GetType().GetMethod("GetStatusText", Instance)!.Invoke(controller, null)!;
        Require(status.StartsWith("等待支持系统媒体信息的播放器", StringComparison.Ordinal),
            "A desktop-only pause tail must not keep a stale current title in settings status.");
        Console.WriteLine("Desktop-only pause tail and broadcast waiting state checks passed.");

        string Playback() => spectrum.GetType().GetProperty("Playback")!.GetValue(spectrum)!.ToString()!;

        void ApplyTrack(string state, long timestamp, bool desktopTail)
        {
            var trackType = ProductType(product, "Media.TrackState");
            var playback = Enum.Parse(ProductType(product, "Media.PlayState"), state);
            var track = Activator.CreateInstance(trackType, "Rifflo.Audit.NoRealSource.exe", "Same caption", "", playback)!;
            trackType.GetProperty("ObservedAt", Instance)!.SetValue(track, timestamp);
            trackType.GetProperty("IsPauseTailCaption", Instance)!.SetValue(track, desktopTail);
            Invoke(controller, "ApplyTrack", track);
        }
    }

    private static Type ProductType(Assembly product, string name) => product.GetType("Rifflo." + name, throwOnError: true)!;
    private static object? ReadField(object target, string name) => target.GetType().GetField(name, Instance)!.GetValue(target);
    private static nint NativeHandle(object output) => (nint)output.GetType().GetProperty("Handle")!.GetValue(output)!;
    private static void Invoke(object target, string name, params object[] args) => target.GetType().GetMethod(name, Instance)!.Invoke(target, args);
    private static void IgnoreBrowserFrame(ReadOnlySpan<byte> frame) { }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);
}
