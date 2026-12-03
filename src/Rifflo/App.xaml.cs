using System.Diagnostics;
using System.IO;
using System.Windows;
using Rifflo.Settings;

namespace Rifflo;

public partial class App : Application
{
    private static readonly TimeSpan InstanceBusyWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan InstanceBusyPollInterval = TimeSpan.FromMilliseconds(100);
    private Mutex? _mutex;
    private EventWaitHandle? _showSettings;
    private EventWaitHandle? _instanceBusy;
    private RegisteredWaitHandle? _settingsWait;
    private AppController? _controller;
    private bool _ownsMutex;

    protected override void OnStartup(StartupEventArgs args)
    {
        base.OnStartup(args);
        string settingsPath;
        try { settingsPath = SettingsStore.CurrentUserPath; }
        catch (Exception error) when (error is ArgumentException or IOException)
        {
            Console.Error.WriteLine("RIFFLO_SETTINGS_PATH 无法解析为有效的设置文件路径。");
            Shutdown(1);
            return;
        }

        var defaultSettingsPath = SettingsStore.DefaultPath;
        var (instanceName, trayName) = SettingsInstanceIdentity.Get(settingsPath, defaultSettingsPath);
        _showSettings = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + ".Settings");
        // Keep the original event name for handoff from earlier versions.
        _instanceBusy = new EventWaitHandle(true, EventResetMode.ManualReset, instanceName + ".Exiting");
        _mutex = new Mutex(initiallyOwned: false, instanceName);
        if (!TryClaimInstance(instanceName, _mutex, _instanceBusy, _showSettings))
            return;

        var store = new SettingsStore(settingsPath);
        var settings = LoadSettings(store);
        if (settings is null)
        {
            Shutdown(1);
            return;
        }

        var testMediaPrefix = instanceName == SettingsInstanceIdentity.DefaultName ? null : Environment.GetEnvironmentVariable("RIFFLO_TEST_MEDIA_PREFIX")?.Trim();
        var (diagnostics, eventTrace) = DiagnosticOutputs.FromEnvironment(settingsPath, defaultSettingsPath);
        _controller = new AppController(this, trayName, testMediaPrefix, store, settings, diagnostics, eventTrace);
        _settingsWait = ThreadPool.RegisterWaitForSingleObject(_showSettings, (_, _) =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.InvokeAsync(() => _controller?.ShowSettings());
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        _controller.Start();
        ClearInstanceBusy();
    }

    internal void SignalInstanceBusy() => _instanceBusy?.Set();

    internal void ClearInstanceBusy() => _instanceBusy?.Reset();

    private bool TryClaimInstance(string name, Mutex owner, EventWaitHandle busy, EventWaitHandle activation)
    {
        using var handoff = new Mutex(initiallyOwned: false, name + ".Handoff");
        var waitStarted = Stopwatch.GetTimestamp();
        var activated = false;
        while (!activated && Stopwatch.GetElapsedTime(waitStarted) < InstanceBusyWait)
        {
            if (!TryAcquireMutex(handoff, InstanceBusyPollInterval))
                continue;

            try
            {
                // A ready event can outlive a terminated owner while launches already have it open.
                // A new owner must publish its startup state before another launch can send activation.
                if (TryAcquireMutex(owner, TimeSpan.Zero))
                {
                    _ownsMutex = true;
                    busy.Set();
                    return true;
                }

                if (!busy.WaitOne(0))
                {
                    activation.Set();
                    activated = true;
                }
            }
            finally { handoff.ReleaseMutex(); }

            if (!activated)
                Thread.Sleep(InstanceBusyPollInterval);
        }

        if (!activated)
            MessageBox.Show("Rifflo 正在启动或退出。请稍后重新启动。", "Rifflo", MessageBoxButton.OK, MessageBoxImage.Information);
        Shutdown(activated ? 0 : 1);
        return false;
    }

    private static AppSettings? LoadSettings(SettingsStore store)
    {
        while (true)
        {
            try { return store.Load(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                var retry = MessageBox.Show($"无法读取 Rifflo 设置。\n{error.Message}\n\n请选择“确定”重试，或“取消”退出。",
                    "Rifflo", MessageBoxButton.OKCancel, MessageBoxImage.Error, MessageBoxResult.Cancel);
                if (retry != MessageBoxResult.OK)
                    return null;
            }
        }
    }

    private static bool TryAcquireMutex(Mutex mutex, TimeSpan timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }

    protected override void OnExit(ExitEventArgs args)
    {
        if (_ownsMutex)
            SignalInstanceBusy();
        _settingsWait?.Unregister(null);
        try { _controller?.Dispose(); }
        finally
        {
            _controller = null;
            if (_ownsMutex)
                _mutex?.ReleaseMutex();
            _mutex?.Dispose();
            _instanceBusy?.Dispose();
            _showSettings?.Dispose();
            base.OnExit(args);
        }
    }
}
