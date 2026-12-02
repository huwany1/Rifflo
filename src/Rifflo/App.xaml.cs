using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Rifflo.Settings;

namespace Rifflo;

public partial class App : Application
{
    private const string InstanceName = @"Local\Rifflo.ebb9f26fd18a4bf091d3933224eee542";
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

        var (instanceName, trayName) = GetInstanceIdentity(settingsPath);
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
        var testMediaPrefix = instanceName == InstanceName ? null : Environment.GetEnvironmentVariable("RIFFLO_TEST_MEDIA_PREFIX")?.Trim();
        _controller = new AppController(this, trayName, testMediaPrefix, new SettingsStore(settingsPath));
        _settingsWait = ThreadPool.RegisterWaitForSingleObject(_showSettings, (_, _) =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.InvokeAsync(() => _controller?.ShowSettings());
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        _controller.Start();
    }

    internal void SignalInstanceExit() => _instanceExiting?.Set();

    private static bool TryAcquireInstance(Mutex mutex, TimeSpan timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }

    private static (string InstanceName, string TrayName) GetInstanceIdentity(string path)
    {
        path = SettingsStore.InstanceIdentityPath(path);
        if (string.Equals(path, SettingsStore.DefaultPath, StringComparison.OrdinalIgnoreCase))
            return (InstanceName, "Rifflo");

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        return (InstanceName + "." + hash, $"Rifflo ({hash[..8]})");
    }

    protected override void OnExit(ExitEventArgs args)
    {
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
