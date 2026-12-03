using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Rifflo.Media;

namespace Rifflo.Audio;

public sealed partial class AudioMonitor
{
    public AudioMonitor(bool collectDiagnostics = false)
        : this(collectDiagnostics, collectOwnershipEvidence: false)
    {
    }

    internal AudioMonitor(bool collectDiagnostics, bool collectOwnershipEvidence)
        : this(static changed => new WindowsAudioSource(changed),
            WindowsAudioRecorder.OpenAsync, AudioTiming.Default, collectDiagnostics, collectOwnershipEvidence)
    {
    }
}

internal sealed class WindowsAudioSource(Action<AudioSourceChange> changed) : IAudioSource
{
    private readonly WindowsAppRegistration registrations = new();
    private readonly KuGouExecutableTrust kuGouTrust = new();
    private AudioEndpointSessions? endpoints;
    private int deviceRevision = -1;

    public AudioObservation Inspect(string source, AudioCompetition competition, int revision, bool includeLevels,
        bool includeOwnershipEvidence, BrowserMediaOwner? browserOwner, CancellationToken token)
    {
        endpoints ??= new AudioEndpointSessions(changed);
        bool checkEndpointList = endpoints.TakeEndpointListChange();
        if (revision != deviceRevision)
        {
            endpoints.RefreshDevices();
            deviceRevision = revision;
        }
        else if (checkEndpointList && endpoints.ActiveOutputsChanged())
            return new(default, [], TopologyChanged: true);

        token.ThrowIfCancellationRequested();
        if (!endpoints.HasDevices)
            throw new AudioOutputUnavailableException();

        var ownershipProbe = includeOwnershipEvidence ? new AudioOwnershipProbe() : null;
        var startedAt = ownershipProbe is not null ? Stopwatch.GetTimestamp() : 0;
        var sessionReadBoundary = ProcessSnapshot.ReadIdentityBoundary();
        var active = endpoints.ReadActive(includeLevels);
        token.ThrowIfCancellationRequested();
        var processes = ProcessSnapshot.Read(source, active, competition.Sources, sessionReadBoundary);
        token.ThrowIfCancellationRequested();
        if (browserOwner is not null &&
            (ProcessSnapshot.ReadBrowserOwner(browserOwner.ProcessId, browserOwner.WindowHandle) is not { } owner ||
                owner.CreatedAt != browserOwner.CreatedAt || owner.Generation != browserOwner.Generation))
            browserOwner.Revoke();

        var match = AudioSourceMatcher.Match(source, processes, active, LookupExecutableTargets, kuGouTrust.IsTrusted,
            competition.Sources, ownershipProbe, browserOwner, hasUnidentifiedCompetitor: competition.HasUnidentifiedSource);
        var ownership = ownershipProbe?.Describe(source, processes, active, startedAt, Stopwatch.GetTimestamp());
        if (ownership is not null && browserOwner is not null)
            ownership = ownership with
            {
                BrowserOwner = new(browserOwner.ProcessId, browserOwner.CreatedAt, browserOwner.WindowHandle.ToInt64(), browserOwner.IsCurrent)
            };
        return new(match, includeLevels ? active : [], ownership);

        IReadOnlyList<string> LookupExecutableTargets(string id)
        {
            token.ThrowIfCancellationRequested();
            return registrations.GetExecutableTargets(id);
        }
    }

    public void Dispose() => endpoints?.Dispose();
}

internal sealed class WindowsAudioRecorder(SafeProcessHandle handle, long createdAt, WasapiRecorder recorder) : IAudioRecorder
{
    public event AudioPacket? Packet;
    public event Action? Stopped;

    public static async Task<IAudioRecorder?> OpenAsync(ProcessIdentity target, CancellationToken token)
    {
        var handle = ProcessSnapshot.OpenVerified(target);
        WasapiRecorder? recorder = null;
        bool transferred = false;
        try
        {
            if (handle.IsInvalid)
                return null;

            token.ThrowIfCancellationRequested();
            recorder = await new WasapiRecorderBuilder()
                .WithProcessLoopback(target.Id, ProcessLoopbackMode.IncludeTargetProcessTree)
                .WithFormat(new WaveFormat(SpectrumAnalyzer.SampleRate, 16, 2))
                .WithBufferLength(30)
                .WithEventSync()
                .BuildAsync().ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            if (!ProcessSnapshot.IsCurrent(handle, target.CreatedAt))
                return null;

            transferred = true;
            return new WindowsAudioRecorder(handle, target.CreatedAt, recorder);
        }
        finally
        {
            if (!transferred)
            {
                handle.Dispose();
                if (recorder is not null)
                    await recorder.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public bool IsAlive => ProcessSnapshot.IsCurrent(handle, createdAt);

    public void Start()
    {
        recorder.DataAvailable += OnData;
        recorder.RecordingStopped += OnStopped;
        recorder.StartRecording();
    }

    private void OnData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        // WASAPI reports the first frame's QPC in 100 ns units.
        var capturedAt = (flags & AudioClientBufferFlags.TimestampError) != 0 ? 0 :
            (long)(qpcPosition * ((double)Stopwatch.Frequency / TimeSpan.TicksPerSecond));
        Packet?.Invoke(buffer, (flags & AudioClientBufferFlags.Silent) != 0,
            (flags & AudioClientBufferFlags.DataDiscontinuity) != 0, capturedAt);
    }

    private void OnStopped(object? sender, StoppedEventArgs args)
    {
        if (args.Exception is not null)
            Debug.WriteLine(args.Exception);
        Stopped?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        recorder.DataAvailable -= OnData;
        recorder.RecordingStopped -= OnStopped;
        handle.Dispose();
        await recorder.DisposeAsync().ConfigureAwait(false);
    }
}
