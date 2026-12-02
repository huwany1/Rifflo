using System.Diagnostics;
using System.IO;
using System.Windows;
using Rifflo.Settings;

namespace Rifflo;

public partial class App : Application
{
    private static readonly TimeSpan InstanceExitWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan InstanceExitPollInterval = TimeSpan.FromMilliseconds(100);
    private Mutex? _mutex;
    private EventWaitHandle? _showSettings;
    private EventWaitHandle? _instanceExiting;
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
        _instanceExiting = new EventWaitHandle(false, EventResetMode.ManualReset, instanceName + ".Exiting");
        _mutex = new Mutex(initiallyOwned: true, instanceName, out _ownsMutex);
        if (!_ownsMutex)
            _ownsMutex = TryAcquireInstance(_mutex, TimeSpan.Zero);
        var waitStarted = Stopwatch.GetTimestamp();
        while (!_ownsMutex && _instanceExiting.WaitOne(0))
        {
            if (Stopwatch.GetElapsedTime(waitStarted) >= InstanceExitWait)
            {
                MessageBox.Show("Rifflo 仍在退出。退出完成后，请重新启动。", "Rifflo", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown(1);
                return;
            }

            // Another waiting launch can take ownership and start accepting activation requests.
            _ownsMutex = TryAcquireInstance(_mutex, InstanceExitPollInterval);
        }

        if (!_ownsMutex)
        {
            _showSettings.Set();
            Shutdown();
            return;
        }

        _instanceExiting.Reset();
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
    }

    internal void SignalInstanceExit() => _instanceExiting?.Set();

    internal void CancelInstanceExit() => _instanceExiting?.Reset();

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

    private static bool TryAcquireInstance(Mutex mutex, TimeSpan timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }

    protected override void OnExit(ExitEventArgs args)
    {
        if (_ownsMutex)
            SignalInstanceExit();
        _settingsWait?.Unregister(null);
        try { _controller?.Dispose(); }
        finally
        {
            _controller = null;
            if (_ownsMutex)
                _mutex?.ReleaseMutex();
            _mutex?.Dispose();
            _instanceExiting?.Dispose();
            _showSettings?.Dispose();
            base.OnExit(args);
        }
    }
}
