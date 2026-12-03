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
    private EventWaitHandle? _settingsHandled;
    private RegisteredWaitHandle? _settingsWait;
    private AppController? _controller;
    private bool _ownsMutex;
    private bool _deferredSettingsRequest;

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
        _mutex = new Mutex(initiallyOwned: false, instanceName);
        if (!TryClaimInstance(instanceName, _mutex, _showSettings))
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
                Dispatcher.InvokeAsync(OpenRequestedSettings);
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        _controller.Start();
        ClearInstanceBusy();
    }

    internal void SignalInstanceBusy() => _instanceBusy?.Set();

    internal void ClearInstanceBusy()
    {
        _instanceBusy?.Reset();
        if (_deferredSettingsRequest)
            OpenRequestedSettings();
    }

    private void OpenRequestedSettings()
    {
        if (Dispatcher.HasShutdownStarted || _controller is null)
            return;

        // An exit confirmation pumps the dispatcher. Wait for its outcome before opening settings.
        _deferredSettingsRequest = _instanceBusy?.WaitOne(0) == true;
        if (_deferredSettingsRequest)
            return;

        _controller.ShowSettings();
        _settingsHandled?.Set();
    }

    private bool TryClaimInstance(string name, Mutex owner, EventWaitHandle activation)
    {
        using var handoff = new Mutex(initiallyOwned: false, name + ".Handoff");
        var busyName = name + ".Exiting"; // Keep the original event name for earlier versions.
        var acknowledgementName = name + ".SettingsHandled";
        var waitStarted = Stopwatch.GetTimestamp();
        var activated = false;
        while (!activated && Stopwatch.GetElapsedTime(waitStarted) < InstanceBusyWait)
        {
            if (!TryAcquireMutex(handoff, InstanceBusyPollInterval))
                continue;

            try
            {
                if (TryBecomeOwner(owner, busyName, acknowledgementName))
                    return true;

                if (!IsInstanceBusy(busyName))
                {
                    activated = TryActivateOrTakeOwnership(owner, busyName, activation, acknowledgementName, waitStarted);
                    if (_ownsMutex)
                        return true;
                }
            }
            finally { handoff.ReleaseMutex(); }

            if (!activated)
                Thread.Sleep(InstanceBusyPollInterval);
        }

        if (!activated)
            MessageBox.Show("Rifflo 正在启动、退出或暂时无法响应。请稍后重新启动。", "Rifflo", MessageBoxButton.OK, MessageBoxImage.Information);
        Shutdown(activated ? 0 : 1);
        return false;
    }

    private bool TryActivateOrTakeOwnership(Mutex owner, string busyName, EventWaitHandle activation,
        string acknowledgementName, long waitStarted)
    {
        var requestSent = false;
        while (Stopwatch.GetElapsedTime(waitStarted) < InstanceBusyWait)
        {
            // Retain the acknowledgement handle only while polling. A legacy owner may take over
            // without using the handoff mutex, and the old event must disappear when its owner exits.
            if (EventWaitHandle.TryOpenExisting(acknowledgementName, out var acknowledgement))
            {
                using (acknowledgement)
                {
                    if (!requestSent)
                    {
                        acknowledgement.Reset();
                        activation.Set();
                        requestSent = true;
                    }
                    if (acknowledgement.WaitOne(InstanceBusyPollInterval))
                        return true;
                }
            }
            else if (!IsInstanceBusy(busyName))
            {
                if (!TryBecomeOwner(owner, busyName, acknowledgementName))
                    activation.Set(); // Older instances accept activation without acknowledgement.
                return true;
            }
            else
            {
                Thread.Sleep(InstanceBusyPollInterval);
            }

            if (TryBecomeOwner(owner, busyName, acknowledgementName))
                return true;
        }
        return false;
    }

    private bool TryBecomeOwner(Mutex owner, string busyName, string acknowledgementName)
    {
        if (!TryAcquireMutex(owner, TimeSpan.Zero))
            return false;

        // A held event can outlive a terminated owner. Publish startup under the handoff mutex.
        _ownsMutex = true;
        _instanceBusy = new EventWaitHandle(true, EventResetMode.ManualReset, busyName);
        _instanceBusy.Set();
        _settingsHandled = new EventWaitHandle(false, EventResetMode.ManualReset, acknowledgementName);
        return true;
    }

    private static bool IsInstanceBusy(string busyName)
    {
        if (!EventWaitHandle.TryOpenExisting(busyName, out var busy))
            return false;

        using (busy)
            return busy.WaitOne(0);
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
            _settingsHandled?.Dispose();
            if (_ownsMutex)
                _mutex?.ReleaseMutex();
            _mutex?.Dispose();
            _instanceBusy?.Dispose();
            _showSettings?.Dispose();
            base.OnExit(args);
        }
    }
}
