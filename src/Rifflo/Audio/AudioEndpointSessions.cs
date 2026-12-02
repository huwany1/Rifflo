using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Rifflo.Audio;

internal sealed class AudioEndpointSessions : IDisposable
{
    private readonly MMDeviceEnumerator enumerator = new();
    private readonly MMDeviceNotificationClient changes;
    private readonly Action<AudioSourceChange> changed;
    private readonly List<DeviceSessions> devices = [];
    private HashSet<string> activeOutputs = new(StringComparer.Ordinal);
    private int endpointListChanged;

    public AudioEndpointSessions(Action<AudioSourceChange> changed)
    {
        this.changed = changed;
        try
        {
            changes = enumerator.CreateNotificationClient(useSynchronizationContext: false);
            changes.DefaultDeviceChanged += OnDefaultChanged;
            changes.DeviceStateChanged += OnDeviceStateChanged;
            changes.DeviceAdded += OnDeviceAdded;
            changes.DeviceRemoved += OnDeviceRemoved;
        }
        catch
        {
            enumerator.Dispose();
            throw;
        }
    }

    public void RefreshDevices()
    {
        ClearDevices();
        using var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        var nextOutputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in endpoints)
        {
            string endpointId;
            try { endpointId = endpoint.ID; }
            catch
            {
                DisposeSafely(endpoint);
                throw;
            }

            var device = new DeviceSessions(endpoint, endpointId, changed);
            devices.Add(device);
            device.Start();
            nextOutputs.Add(endpointId);
        }
        Volatile.Write(ref activeOutputs, nextOutputs);
    }

    public bool TakeEndpointListChange() => Interlocked.Exchange(ref endpointListChanged, 0) != 0;

    public bool ActiveOutputsChanged()
    {
        using var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        var current = new HashSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in endpoints)
        {
            using (endpoint)
                current.Add(endpoint.ID);
        }
        return !activeOutputs.SetEquals(current);
    }

    public IReadOnlyList<ActiveAudioSession> ReadActive(bool includeLevels = false)
    {
        var result = new List<ActiveAudioSession>();
        foreach (var device in devices)
            device.AddActive(result, includeLevels);
        return result;
    }

    public bool HasDevices => devices.Count != 0;

    private void OnDefaultChanged(object? sender, DefaultDeviceChangedEventArgs args)
    {
        if (args.Flow == DataFlow.Render)
            changed(AudioSourceChange.OutputTopology);
    }

    private void OnDeviceAdded(object? sender, DeviceNotificationEventArgs args) => QueueEndpointListCheck();

    private void OnDeviceRemoved(object? sender, DeviceNotificationEventArgs args)
    {
        // A removed ID may no longer resolve. It can still identify an output in use.
        if (Volatile.Read(ref activeOutputs).Contains(args.DeviceId))
            changed(AudioSourceChange.OutputTopology);
        else
            QueueEndpointListCheck();
    }

    private void OnDeviceStateChanged(object? sender, DeviceStateChangedEventArgs args)
    {
        if (args.NewState != DeviceState.Active && Volatile.Read(ref activeOutputs).Contains(args.DeviceId))
            changed(AudioSourceChange.OutputTopology);
        else
            QueueEndpointListCheck();
    }

    private void QueueEndpointListCheck()
    {
        Volatile.Write(ref endpointListChanged, 1);
        changed(AudioSourceChange.EndpointList);
    }

    private void ClearDevices()
    {
        foreach (var device in devices)
            DisposeSafely(device);
        devices.Clear();
    }

    public void Dispose()
    {
        changes.DefaultDeviceChanged -= OnDefaultChanged;
        changes.DeviceStateChanged -= OnDeviceStateChanged;
        changes.DeviceAdded -= OnDeviceAdded;
        changes.DeviceRemoved -= OnDeviceRemoved;
        DisposeSafely(changes);
        ClearDevices();
        DisposeSafely(enumerator);
    }

    private static void DisposeSafely(IDisposable disposable)
    {
        try { disposable.Dispose(); }
        catch (Exception error) { Debug.WriteLine(error); }
    }

    private sealed class DeviceSessions(MMDevice device, string endpointId, Action<AudioSourceChange> changed) : IDisposable
    {
        private readonly object pendingGate = new();
        private readonly Queue<AudioSessionControl> pending = [];
        private readonly Dictionary<string, (AudioSessionControl Control, SessionEvents Events)> sessions = new(StringComparer.Ordinal);
        private readonly AudioMuteState endpointMute = new(muted => changed(muted
            ? AudioSourceChange.InvalidateSamples(endpointId) : AudioSourceChange.Session));
        private AudioSessionManager? manager;
        private AudioEndpointVolume? endpointVolume;
        private bool disposed;

        public void Start()
        {
            manager = device.AudioSessionManager;
            manager.OnSessionCreated += OnSessionCreated;
            endpointVolume = device.AudioEndpointVolume;
            endpointVolume.OnVolumeNotification += OnEndpointVolumeChanged;

            // GetCount enables IAudioSessionNotification delivery on this MTA worker.
            var collection = manager.Sessions;
            int count = collection.Count;
            for (int index = 0; index < count; index++)
                Register(collection[index]);
        }

        private void OnSessionCreated(object sender, AudioSessionControl session)
        {
            bool wasDisposed;
            lock (pendingGate)
            {
                wasDisposed = disposed;
                if (!wasDisposed)
                    pending.Enqueue(session);
            }
            // Avoid entering any WASAPI COM session APIs on the notification thread.
            if (wasDisposed)
                _ = Task.Run(() => DisposeSafely(session));
            else
                changed(AudioSourceChange.Session);
        }

        private void Register(AudioSessionControl session)
        {
            try
            {
                if (!session.IsSystemSoundsSession)
                {
                    var id = session.GetSessionInstanceIdentifier;
                    if (!sessions.ContainsKey(id))
                    {
                        sessions.Add(id, (session, new SessionEvents(changed, AudioSourceChange.InvalidateSamples(endpointId, id))));
                        return;
                    }
                }
            }
            catch (Exception error) { Debug.WriteLine(error); }

            DisposeSafely(session);
        }

        public void AddActive(List<ActiveAudioSession> result, bool includeLevels)
        {
            while (true)
            {
                AudioSessionControl? session;
                lock (pendingGate)
                {
                    if (!pending.TryDequeue(out session))
                        break;
                }
                Register(session);
            }

            var expired = new List<string>();
            var muteRevision = endpointMute.BeginRead();
            var deviceMuted = endpointVolume is not null && (endpointVolume.Mute || endpointVolume.MasterVolumeLevelScalar == 0);
            deviceMuted = endpointMute.CompleteRead(muteRevision, deviceMuted);
            foreach (var (id, (session, events)) in sessions)
            {
                // A failed callback registration can be retried on the next inspection.
                // The active session still counts when reading the current mute state.
                try { session.RegisterEventClient(events); }
                catch (Exception error) { Debug.WriteLine(error); }

                try
                {
                    var state = session.State;
                    if (state == AudioSessionState.AudioSessionStateExpired)
                        expired.Add(id);
                    if (state != AudioSessionState.AudioSessionStateActive)
                        continue;

                    uint pid = session.GetProcessID;
                    if (pid != 0)
                        result.Add(new(pid, deviceMuted ? true : ReadSessionMute(session, events.Mute), endpointId,
                            includeLevels ? ReadPeak(session) : null, id));
                }
                catch (Exception error) { Debug.WriteLine(error); }
            }

            foreach (var id in expired)
            {
                DisposeSafely(sessions[id].Control);
                sessions.Remove(id);
            }
        }

        private static bool? ReadSessionMute(AudioSessionControl session, AudioMuteState muteState)
        {
            try
            {
                var muteRevision = muteState.BeginRead();
                var volume = session.SimpleAudioVolume;
                bool muted = volume.Mute || volume.Volume == 0;
                return muteState.CompleteRead(muteRevision, muted);
            }
            catch (Exception error)
            {
                Debug.WriteLine(error);
                return null;
            }
        }

        private static float? ReadPeak(AudioSessionControl session)
        {
            try { return session.AudioMeterInformation.MasterPeakValue; }
            catch (Exception error) { Debug.WriteLine(error); return null; }
        }

        public void Dispose()
        {
            lock (pendingGate)
                disposed = true;

            if (manager is not null)
                manager.OnSessionCreated -= OnSessionCreated;
            if (endpointVolume is not null)
                endpointVolume.OnVolumeNotification -= OnEndpointVolumeChanged;
            foreach (var (session, _) in sessions.Values)
                DisposeSafely(session);
            sessions.Clear();
            while (pending.TryDequeue(out var session))
                DisposeSafely(session);
            DisposeSafely(device);
        }

        private void OnEndpointVolumeChanged(AudioVolumeNotificationData data) =>
            endpointMute.Notify(data.MasterVolume, data.Muted);
    }

    private sealed class SessionEvents(Action<AudioSourceChange> changed, AudioSourceChange invalidation) : IAudioSessionEventsHandler
    {
        public AudioMuteState Mute { get; } = new(muted => changed(muted ? invalidation : AudioSourceChange.Session));
        public void OnVolumeChanged(float volume, bool isMuted) => Mute.Notify(volume, isMuted);
        public void OnStateChanged(AudioSessionState state) =>
            changed(state == AudioSessionState.AudioSessionStateActive ? AudioSourceChange.Session : invalidation);
        public void OnSessionDisconnected(AudioSessionDisconnectReason reason) => changed(invalidation);
        public void OnDisplayNameChanged(string displayName) { }
        public void OnIconPathChanged(string iconPath) { }
        public void OnChannelVolumeChanged(uint channelCount, IntPtr newVolumes, uint channelIndex) { }
        public void OnGroupingParamChanged(ref Guid groupingId) { }
    }
}
