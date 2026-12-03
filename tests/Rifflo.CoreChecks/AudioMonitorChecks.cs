using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Rifflo.Audio;
using Rifflo.Media;

internal static class AudioMonitorChecks
{
    private static readonly AudioTiming Timing = new(360, 360, 360, 520, 70, 80, 140, 410, 10);
    private static readonly ProcessIdentity First = new(101, 0, 12, @"C:\players\first.exe", "", "", []);
    private static readonly ProcessIdentity Other = new(202, 0, 18, @"C:\players\other.exe", "", "", []);

    public static void CoalescedPacketTiming()
    {
        const int hopFrames = SpectrumAnalyzer.Size / 2;
        const int shortFrames = hopFrames / 4;
        const int bytesPerFrame = sizeof(short) * 2;
        var coalesced = new SpectrumAnalyzer();
        var split = new SpectrumAnalyzer();
        var coalescedEnvelope = new SpectrumEnvelope(coalesced);
        var splitEnvelope = new SpectrumEnvelope(split);
        var coalescedBands = new float[AudioMonitor.BandCount];
        var splitBands = new float[AudioMonitor.BandCount];
        var quiet = new byte[SpectrumAnalyzer.Size * bytesPerFrame];
        long start = Stopwatch.Frequency;
        coalesced.Push(quiet, true, false, start);
        split.Push(quiet, true, false, start);
        coalescedEnvelope.Read(coalescedBands, 1, start, true);
        splitEnvelope.Read(splitBands, 1, start, true);

        var burst = BurstWithTrailingSilence();
        for (int end = shortFrames; end <= 3 * hopFrames; end += shortFrames)
        {
            long at = TimeAt(end);
            split.Push(burst.AsSpan((end - shortFrames) * bytesPerFrame, shortFrames * bytesPerFrame), false, false, at);
            splitEnvelope.Read(splitBands, 1, at, true);
        }

        var endAt = TimeAt(3 * hopFrames);
        Check(coalesced.Push(burst, false, false, endAt) == 3, "The combined callback supplies three FFT windows.");
        coalescedEnvelope.Read(coalescedBands, 1, endAt, true);
        Check(splitBands.Max() > 0.5f && coalescedBands.Zip(splitBands, (left, right) => Math.Abs(left - right)).Max() < 0.00001f,
            "A brief tone has the same visible height when its sound and trailing silence arrive in a single callback.");

        var detail = new float[SpectrumAnalyzer.DetailBands];
        long sequence = coalesced.WindowSequence;
        coalesced.Push(burst, false, true, endAt + 1);
        Check(coalesced.TryReadNext(detail, ref sequence, endAt + 1, out var windowAt) && windowAt >= endAt,
            "Closely spaced callbacks cannot move the FFT window clock backwards.");

        long resetAt = endAt + Stopwatch.Frequency / 10;
        sequence = coalesced.WindowSequence;
        coalesced.Reset(resetAt);
        coalesced.Push(burst, false, false, resetAt + 1);
        Check(coalesced.TryReadNext(detail, ref sequence, resetAt + 1, out windowAt) && windowAt >= resetAt,
            "A newly admitted packet does not place a window before the sample reset boundary.");

        long TimeAt(int frames) => start + frames * Stopwatch.Frequency / SpectrumAnalyzer.SampleRate;
    }

    public static async Task CoalescedPacketWakesSpectrum()
    {
        var fixture = new Fixture();
        await using var monitor = fixture.CreateMonitor();
        var track = new TrackState("First", "Track", "", PlayState.Playing) { SessionId = 1 };
        var recorder = await Play(fixture, monitor, track, new byte[SpectrumAnalyzer.Size * sizeof(short) * 2]);
        var bands = new float[AudioMonitor.BandCount];
        Check(!monitor.ReadBands(bands, 1, Stopwatch.GetTimestamp()), "The live spectrum begins in silence.");

        var woke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int wakeCount = 0;
        monitor.BandsAvailable += () =>
        {
            Interlocked.Increment(ref wakeCount);
            woke.TrySetResult();
        };
        monitor.WaitForBands(1);

        // Allow space on the monotonic timeline for the packet's overlapped windows.
        await Task.Delay(100);
        recorder.Emit(BurstWithTrailingSilence());
        await woke.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(monitor.ReadBands(bands, 1, Stopwatch.GetTimestamp()) && bands.Max() > 0.2f,
            "A quiet final window still lets the audible part wake and drive the spectrum.");
        monitor.WaitForBands(1);
        Check(Volatile.Read(ref wakeCount) == 1, "A consumed window does not wake the spectrum again.");
    }

    private static byte[] BurstWithTrailingSilence()
    {
        var burst = new byte[3 * (SpectrumAnalyzer.Size / 2) * sizeof(short) * 2];
        Tone(115, SpectrumAnalyzer.Size / 4).CopyTo(burst, 0);
        return burst;
    }

    public static void SensitivityAfterSkippedFrames()
    {
        var analyzer = new SpectrumAnalyzer();
        var regular = new SpectrumEnvelope(analyzer);
        var stalled = new SpectrumEnvelope(analyzer);
        var regularBands = new float[AudioMonitor.BandCount];
        var stalledBands = new float[AudioMonitor.BandCount];
        var start = Stopwatch.Frequency;
        analyzer.Push(Tone(115, SpectrumAnalyzer.Size), false, false, start);
        regular.Read(regularBands, 1, start, true);
        stalled.Read(stalledBands, 1, start, true);

        var highTone = Tone(4500, SpectrumAnalyzer.Size);
        for (int index = 1; index <= 6; index++)
        {
            long at = start + Stopwatch.Frequency * index / 20;
            analyzer.Push(highTone, false, index == 1, at);
            regular.Read(regularBands, 1, at, true);
        }

        long sensitivityChangedAt = start + Stopwatch.Frequency / 3;
        regular.Read(regularBands, 0.2, sensitivityChangedAt, true);
        stalled.Read(stalledBands, 0.2, sensitivityChangedAt, true);
        Check(regularBands.Zip(stalledBands, (left, right) => Math.Abs(left - right)).Max() < 0.00001f &&
            stalledBands.Skip(AudioMonitor.BandCount / 2).Max() > stalledBands.Take(AudioMonitor.BandCount / 2).Max(),
            "A gain change after skipped draws must preserve the timed attack and decay of queued audio.");

        var previousPeak = stalledBands.Max();
        long after = sensitivityChangedAt + Stopwatch.Frequency / 10;
        regular.Read(regularBands, 0.2, after, true);
        stalled.Read(stalledBands, 0.2, after, true);
        Check(regularBands.Zip(stalledBands, (left, right) => Math.Abs(left - right)).Max() < 0.00001f &&
            stalledBands.Max() < previousPeak,
            "The lower gain takes effect from the time it changed at either drawing cadence.");
    }

    public static async Task PacketHealth()
    {
        var fixture = new Fixture();
        await using var monitor = fixture.CreateMonitor();
        var ready = monitor.SelectAsync("First", CancellationToken.None);
        await WaitFor(() => monitor.CaptureStatus.Recording);
        var recorder = fixture.LastRecorder;
        Check(monitor.CaptureStatus.State == AudioCaptureState.Connecting && !ready.IsCompleted,
            "An open recorder awaits its first data packet.");

        recorder.Emit(new byte[4096 * 4], silent: true);
        await ready.WaitAsync(TimeSpan.FromSeconds(5));
        Check(monitor.CaptureStatus.State == AudioCaptureState.Live && !monitor.Capturing,
            "A silent WASAPI packet makes the connection healthy independently of audible signal.");

        int ownedCaptures = fixture.Created;
        var generation = monitor.CaptureStatus.Generation;
        await monitor.SelectAsync("FIRST", CancellationToken.None);
        Check(monitor.CaptureStatus.Generation == generation && fixture.Created == ownedCaptures,
            "Selecting the same source reuses the healthy capture.");

        var nearSilence = new byte[4096 * 4];
        for (int offset = 0; offset < nearSilence.Length; offset += 4)
            nearSilence[offset] = 1;

        long silentUntil = Environment.TickCount64 + Timing.PacketGrace + Timing.CheckInterval * 10;
        while (Environment.TickCount64 < silentUntil)
        {
            recorder.Emit(nearSilence);
            Check(monitor.CaptureStatus.State == AudioCaptureState.Live, "Continual low-level packets keep the real spectrum.");
            await Task.Delay(15);
        }

        var bands = new float[AudioMonitor.BandCount];
        monitor.ReadBands(bands, 1);
        Check(bands.All(level => level == 0) && !monitor.Capturing && monitor.PacketCount > 1 && monitor.FftCount > 0,
            "Sub-threshold signal still counts as healthy audio packets and keeps the bars low.");
        Check(fixture.Created == ownedCaptures, "Identity checks reuse the connected recorder during low-level audio.");
    }

    public static async Task NoPacketsAndRecovery()
    {
        var fixture = new Fixture();
        await using var monitor = fixture.CreateMonitor();
        var ready = monitor.SelectAsync("First", CancellationToken.None);
        await WaitFor(() => monitor.CaptureStatus.Recording);
        var initial = fixture.LastRecorder;
        var initialStart = initial.StartedAt;
        initial.Emit([]);
        await ready.WaitAsync(TimeSpan.FromSeconds(5));
        Check(monitor.CaptureStatus is { State: AudioCaptureState.Fallback, Reason: AudioCaptureReason.NoPackets, Recording: false } &&
            monitor.PacketCount == 0 && Environment.TickCount64 >= initialStart + Timing.FirstPacketGrace,
            "Empty callbacks do not establish data flow and fallback waits for the first-packet grace.");
        await initial.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(fixture.Created == 1, "The recorder is released before rate-limited retry.");

        await WaitFor(() => monitor.CaptureStatus.Recording && fixture.Created == 2);
        Check(monitor.CaptureStatus.State == AudioCaptureState.Fallback,
            "Retry keeps the fallback display until a packet actually arrives.");
        var recovered = fixture.LastRecorder;
        recovered.Emit(new byte[4096 * 4], silent: true);
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);
        Check(!monitor.Capturing, "A silent packet recovers the real quiet display.");

        await Task.Delay(Timing.PacketGrace / 3);
        Check(monitor.CaptureStatus.State == AudioCaptureState.Live, "A short callback gap preserves the live connection.");
        await WaitFor(() => monitor.CaptureStatus is { State: AudioCaptureState.Fallback, Recording: false });
        Check(monitor.CaptureStatus.Reason == AudioCaptureReason.NoPackets, "Sustained packet loss triggers fallback after a live connection.");
        await recovered.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitFor(() => monitor.CaptureStatus.Recording && fixture.Created == 3);
        fixture.LastRecorder.Emit(new byte[4096 * 4], silent: true);
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);
    }

    public static async Task MutingAndTopology()
    {
        var fixture = new Fixture { Match = _ => new(MatchState.Muted, MatchBasis.ExactIdentity, MatchReason.MutedSession) };
        await using var monitor = fixture.CreateMonitor();
        await monitor.SelectAsync("First", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Check(monitor.CaptureStatus is { State: AudioCaptureState.Muted, Recording: false } && fixture.Created == 0,
            "An explicitly muted source is quiet with no recorder and no fallback.");

        fixture.Match = _ => Matched(First);
        fixture.LastSource.Changed();
        await WaitFor(() => monitor.CaptureStatus.Recording);
        var waiting = fixture.LastRecorder;
        fixture.Match = _ => new(MatchState.Muted, MatchBasis.ExactIdentity, MatchReason.MutedSession);
        fixture.LastSource.Changed();
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Muted);
        await waiting.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(Timing.FirstPacketGrace);
        Check(monitor.CaptureStatus is { State: AudioCaptureState.Muted, Reason: AudioCaptureReason.None } &&
            monitor.PacketCount == 0, "Explicit mute supersedes the first-packet deadline and stays quiet without callbacks.");

        fixture.Match = _ => Matched(First);
        fixture.LastSource.Changed();
        await WaitFor(() => monitor.CaptureStatus.Recording);
        var beforeMute = fixture.LastRecorder;
        beforeMute.Emit(new byte[4096 * 4], silent: true);
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);

        fixture.Match = _ => new(MatchState.Muted, MatchBasis.ExactIdentity, MatchReason.MutedSession);
        fixture.LastSource.Changed();
        var count = monitor.PacketCount;
        beforeMute.Emit(new byte[4096 * 4], silent: true);
        Check(monitor.PacketCount == count, "Evidence changes supersede approval before a new match finishes.");
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Muted);
        await beforeMute.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!monitor.CaptureStatus.Recording, "Muting releases the process capture.");

        fixture.Match = _ => Matched(First);
        fixture.LastSource.Changed();
        await WaitFor(() => monitor.CaptureStatus.Recording);
        var beforeDeviceChange = fixture.LastRecorder;
        beforeDeviceChange.Emit(new byte[4096 * 4], silent: true);
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);

        fixture.LastSource.TopologyChanged();
        await beforeDeviceChange.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitFor(() => monitor.CaptureStatus is { State: AudioCaptureState.Connecting, Recording: true });
        Check(fixture.Created == 4, "Output topology change reconnects even when the target process remains the same.");
        fixture.LastRecorder.Emit(new byte[4096 * 4], silent: true);
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);
    }

    public static async Task VolumeChangesAndMute()
    {
        var fixture = new Fixture();
        await using var monitor = fixture.CreateMonitor(timing: Timing with { IdentityInterval = 15_000 });
        var track = new TrackState("First", "Playing track", "", PlayState.Playing) { SessionId = 1 };
        var initial = await Play(fixture, monitor, track, Tone(115, SpectrumAnalyzer.Size));
        var late = initial.CaptureCallback()!;
        var high = Tone(4500, SpectrumAnalyzer.Size);
        var packets = monitor.PacketCount;
        var windows = monitor.FftCount;
        var levels = new float[AudioMonitor.BandCount];
        monitor.ReadBands(levels, 1);
        var endpointMute = new AudioMuteState(muted => VolumeChanged(muted, null));
        var sessionMute = new AudioMuteState(muted => VolumeChanged(muted, "selected-session"));
        endpointMute.CompleteRead(endpointMute.BeginRead(), false);
        sessionMute.CompleteRead(sessionMute.BeginRead(), false);

        for (int index = 0; index < 24; index++)
        {
            var volume = (index + 1) / 24f;
            endpointMute.Notify(volume, false);
            sessionMute.Notify(1 - index / 24f, false);
            initial.Emit(high);
            await Task.Delay(25);
        }

        monitor.ReadBands(levels, 1);
        Check(monitor.CaptureStatus.State == AudioCaptureState.Live && fixture.Created == 1 &&
            monitor.PacketCount == packets + 24 && monitor.FftCount > windows &&
            levels.Skip(AudioMonitor.BandCount / 2).Max() > levels.Take(AudioMonitor.BandCount / 2).Max(),
            "Continuous nonzero endpoint and session volume adjustments preserve live packets and new FFT bands.");

        fixture.Match = _ => new(MatchState.Muted, MatchBasis.ExactIdentity, MatchReason.MutedSession);
        sessionMute.Notify(0, false);
        var beforeMute = monitor.PacketCount;
        late(high, false, false, Stopwatch.GetTimestamp());
        Check(monitor.PacketCount == beforeMute, "A volume change to zero rejects samples from the old recorder immediately.");
        await WaitFor(() => monitor.CaptureStatus is { State: AudioCaptureState.Muted, Recording: false });
        await initial.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        fixture.Match = _ => Matched(First);
        sessionMute.Notify(0.5f, false);
        await WaitFor(() => monitor.CaptureStatus.Recording && fixture.Created == 2);
        var restored = fixture.LastRecorder;
        late(high, false, false, Stopwatch.GetTimestamp());
        Check(monitor.PacketCount == beforeMute, "Unmuting cannot reauthorize a callback from the retired recorder.");
        restored.Emit(high);
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);

        fixture.Match = _ => new(MatchState.Muted, MatchBasis.ExactIdentity, MatchReason.MutedSession);
        endpointMute.Notify(0.8f, true);
        await WaitFor(() => monitor.CaptureStatus is { State: AudioCaptureState.Muted, Recording: false });
        await restored.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        fixture.Match = _ => Matched(First);
        endpointMute.Notify(0.8f, false);
        await WaitFor(() => monitor.CaptureStatus.Recording && fixture.Created == 3);
        fixture.LastRecorder.Emit(high);
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);

        int changes = 0;
        var seedRace = new AudioMuteState(_ => changes++);
        var revision = seedRace.BeginRead();
        seedRace.Notify(0, false);
        Check(seedRace.CompleteRead(revision, false), "An outdated read reports the mute state observed by the callback.");
        revision = seedRace.BeginRead();
        seedRace.Notify(0.5f, true);
        Check(seedRace.CompleteRead(revision, false) && changes == 1,
            "A repeated mute notification still supersedes an in-flight read without requesting another inspection.");
        seedRace.Notify(0.5f, false);
        Check(changes == 2, "The first change back to audible remains observable after initial seeding.");

        int recoveredChanges = 0;
        var recoveredMute = new AudioMuteState(_ => recoveredChanges++);
        recoveredMute.CompleteRead(recoveredMute.BeginRead(), false);
        Check(recoveredMute.CompleteRead(recoveredMute.BeginRead(), true) && recoveredChanges == 0,
            "Polling reports a missed mute without producing a redundant notification.");
        recoveredMute.Notify(0.5f, false);
        Check(recoveredChanges == 1, "A mute change found by polling must enable the next unmute notification.");
        recoveredMute.Notify(0.5f, true);
        Check(!recoveredMute.CompleteRead(recoveredMute.BeginRead(), false) && recoveredChanges == 2,
            "Polling also recovers a missed unmute.");
        recoveredMute.Notify(0.5f, true);
        Check(recoveredChanges == 3, "An unmute found by polling must enable the next mute notification.");

        int concurrentChanges = 0;
        var concurrentMute = new AudioMuteState(_ => Interlocked.Increment(ref concurrentChanges));
        concurrentMute.CompleteRead(concurrentMute.BeginRead(), false);
        Parallel.For(0, 64, _ => concurrentMute.Notify(0.5f, true));
        Check(concurrentChanges == 1, "Concurrent callbacks with the same effective mute only invalidate approval once.");

        void VolumeChanged(bool muted, string? sessionId)
        {
            if (muted)
                fixture.LastSource.SamplesInvalidated("output", sessionId);
            else
                fixture.LastSource.Changed();
        }
    }

    public static async Task RenderTopologyNotifications()
    {
        var fixture = new Fixture();
        await using var monitor = fixture.CreateMonitor(timing: Timing with { IdentityInterval = 15_000, PacketGrace = 15_000 });
        var track = new TrackState("First", "Playing track", "", PlayState.Playing) { SessionId = 1 };
        var samples = Tone(115, SpectrumAnalyzer.Size);
        var recorder = await Play(fixture, monitor, track, samples);
        long packets = monitor.PacketCount;
        long inspections = monitor.MatchAttemptCount;

        var source = fixture.LastSource;
        source.DeviceListChanged();
        recorder.Emit(samples);
        Check(monitor.PacketCount == packets + 1,
            "An unrelated device arrival must preserve approval until the active output inventory is compared.");
        await WaitFor(() => monitor.MatchAttemptCount > inspections);
        Check(monitor.CaptureStatus.State == AudioCaptureState.Live && !recorder.Disposed.Task.IsCompleted && fixture.Created == 1,
            "An unchanged render inventory must keep the recorder.");

        fixture.RenderTopologyChanged();
        source.DeviceListChanged();
        await recorder.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitFor(() => fixture.Created == 2 && monitor.CaptureStatus.Recording);
        fixture.LastRecorder.Emit(samples);
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);
    }

    public static async Task OutputReturnsAfterLastDeviceRemoved()
    {
        var fixture = new Fixture { Match = _ => throw new AudioOutputUnavailableException() };
        await using var monitor = fixture.CreateMonitor(timing: Timing with { WaitingInterval = 10_000, PacketGrace = 15_000 });
        await monitor.SelectAsync("First", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        var source = fixture.LastSource;
        CheckUnavailable();

        await ConnectOutput();
        var first = fixture.LastRecorder;
        fixture.Match = _ => throw new AudioOutputUnavailableException();
        source.TopologyChanged();
        await first.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Fallback);
        CheckUnavailable();

        await ConnectOutput();
        Check(fixture.Created == 2 && !ReferenceEquals(fixture.LastRecorder, first),
            "The output can be reconnected after the last active endpoint was removed.");

        void CheckUnavailable() =>
            Check(monitor.CaptureStatus is { State: AudioCaptureState.Fallback, Reason: AudioCaptureReason.CaptureFailed, Recording: false } &&
                !source.Disposed.Task.IsCompleted, "An empty render inventory preserves the source's device notification subscription.");

        async Task ConnectOutput()
        {
            fixture.Match = _ => Matched(First);
            fixture.RenderTopologyChanged();
            source.DeviceListChanged();
            await WaitFor(() => monitor.CaptureStatus.Recording);
            fixture.LastRecorder.Emit(new byte[SpectrumAnalyzer.Size * 4], silent: true);
            await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);
            Check(ReferenceEquals(fixture.LastSource, source),
                "The original source wakes on a device-list change before its poll retry is due.");
        }
    }

    public static async Task FailedMatchAndCapture()
    {
        var fixture = new Fixture { Match = _ => new(MatchState.Ambiguous, MatchBasis.ExactIdentity, MatchReason.MultipleInstances) };
        await using var monitor = fixture.CreateMonitor();
        await monitor.SelectAsync("First", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Check(monitor.CaptureStatus is { State: AudioCaptureState.Fallback, Reason: AudioCaptureReason.AmbiguousSource } &&
            monitor.CaptureAttemptCount == 0, "Ambiguity falls back without opening any capture.");

        fixture.Open = (_, _) => throw new InvalidOperationException("Injected recorder failure.");
        fixture.Match = _ => Matched(First);
        fixture.LastSource.Changed();
        await WaitFor(() => monitor.CaptureStatus.Reason == AudioCaptureReason.CaptureFailed);
        Check(monitor.CaptureAttemptCount == 1 && !monitor.CaptureStatus.Recording, "Explicit recorder failure is observable and backs off.");

        fixture.Open = null;
        await WaitFor(() => monitor.CaptureStatus.Recording);
        fixture.LastRecorder.Emit(new byte[4096 * 4], silent: true);
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);

        fixture.LastRecorder.Fail();
        await WaitFor(() => monitor.CaptureStatus is
            { State: AudioCaptureState.Fallback, Reason: AudioCaptureReason.CaptureFailed, Recording: false });
    }

    public static async Task BlockedMatchAndReplacement()
    {
        using var releaseOld = new ManualResetEventSlim();
        var fixture = new Fixture
        {
            Match = source =>
            {
                if (source == "Blocked")
                {
                    releaseOld.Wait();
                    return Matched(First);
                }
                return Matched(Other);
            }
        };
        await using var monitor = fixture.CreateMonitor();
        try
        {
            var ready = monitor.SelectAsync("Blocked", CancellationToken.None);
            await WaitFor(() => monitor.MatchAttemptCount == 1);
            var blocked = fixture.LastSource;
            await ready.WaitAsync(TimeSpan.FromSeconds(5));
            Check(monitor.CaptureStatus is { State: AudioCaptureState.Fallback, Reason: AudioCaptureReason.MatchTimeout },
                "Initial matching times out even when the native operation never returns.");
            await WaitFor(() => monitor.MatchAttemptCount == 2);
            await Task.Delay(Timing.MatchGrace + Timing.RetryDelay(2) + Timing.CheckInterval * 5);
            Check(monitor.MatchAttemptCount == 2 && monitor.CaptureAttemptCount == 0,
                "One independent retry is allowed, with a bound on simultaneous stuck operations.");

            var replacement = monitor.SelectAsync("Other", CancellationToken.None);
            await WaitFor(() => monitor.CaptureStatus is { Source: "Other", Recording: true });
            var current = fixture.LastRecorder;
            current.Emit(new byte[4096 * 4], silent: true);
            await replacement.WaitAsync(TimeSpan.FromSeconds(5));

            releaseOld.Set();
            await blocked.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(monitor.CaptureStatus is { State: AudioCaptureState.Live, Source: "Other" } &&
                fixture.Created == 1 && current.Target == Other,
                "Late matching from an earlier generation cannot override the new source or open a recorder.");
        }
        finally { releaseOld.Set(); }
    }

    public static async Task BlockedMatchSameSource()
    {
        using var releaseOld = new ManualResetEventSlim();
        int inspections = 0;
        var fixture = new Fixture
        {
            Match = _ =>
            {
                if (Interlocked.Increment(ref inspections) == 1)
                {
                    releaseOld.Wait();
                    return Matched(Other);
                }
                return Matched(First);
            }
        };
        await using var monitor = fixture.CreateMonitor();
        try
        {
            var ready = monitor.SelectAsync("First", CancellationToken.None);
            await WaitFor(() => monitor.MatchAttemptCount == 1);
            var blocked = fixture.LastSource;
            var generation = monitor.CaptureStatus.Generation;
            await ready.WaitAsync(TimeSpan.FromSeconds(5));
            Check(monitor.CaptureStatus is { State: AudioCaptureState.Fallback, Reason: AudioCaptureReason.MatchTimeout, Recording: false },
                "The first failed match publishes a timeout before retrying.");

            await WaitFor(() => monitor.CaptureStatus is { State: AudioCaptureState.Fallback, Recording: true });
            var recorder = fixture.LastRecorder;
            recorder.Emit(new byte[4096 * 4], silent: true);
            await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);
            Check(monitor.MatchAttemptCount == 2 && monitor.CaptureStatus.Generation == generation &&
                recorder.Target == First && !blocked.Disposed.Task.IsCompleted,
                "A retry restores the original selection on a silent packet while its first lookup remains blocked.");

            monitor.Stop();
            releaseOld.Set();
            await Task.WhenAll(blocked.Disposed.Task, recorder.Disposed.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Check(monitor.CaptureStatus is { State: AudioCaptureState.Idle, Recording: false } &&
                monitor.CaptureAttemptCount == 1 && fixture.Created == 1,
                "A matcher returning after manual shutdown cannot open or publish any recorder.");
        }
        finally { releaseOld.Set(); }
    }

    public static async Task BlockedActivation()
    {
        var stale = new FakeRecorder(First);
        var held = new TaskCompletionSource<IAudioRecorder?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new Fixture { Open = (_, _) => held.Task };
        await using var monitor = fixture.CreateMonitor();
        var ready = monitor.SelectAsync("First", CancellationToken.None);
        await WaitFor(() => monitor.CaptureAttemptCount == 1);
        await ready.WaitAsync(TimeSpan.FromSeconds(5));
        Check(monitor.CaptureStatus is { State: AudioCaptureState.Fallback, Reason: AudioCaptureReason.CaptureFailed, Recording: false },
            "A blocked activation has a bounded wait and falls back.");
        await Task.Delay(Timing.RetryDelay(1) + Timing.CheckInterval * 5);
        Check(monitor.CaptureAttemptCount == 1, "A timed-out activation does not multiply pending recorder creation.");

        fixture.Open = null;
        held.TrySetResult(stale);
        await stale.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(stale.StartedAt == 0, "A recorder returned after activation timed out is disposed without starting.");
        await WaitFor(() => monitor.CaptureStatus.Recording);
        fixture.LastRecorder.Emit(new byte[4096 * 4], silent: true);
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);
    }

    public static async Task CancellationAndLatePackets()
    {
        await CanceledSourceFailureDoesNotFaultDisposal();

        var stale = new FakeRecorder(First);
        var held = new TaskCompletionSource<IAudioRecorder?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new Fixture
        {
            Match = source => Matched(source == "First" ? First : Other),
            Open = (target, _) => target == First ? held.Task : Task.FromResult<IAudioRecorder?>(new FakeRecorder(target))
        };
        await using var monitor = fixture.CreateMonitor();
        using var request = new CancellationTokenSource();
        var ready = monitor.SelectAsync("First", request.Token);
        await WaitFor(() => monitor.CaptureAttemptCount == 1);
        request.Cancel();
        Check(ready.IsCanceled && monitor.CaptureStatus.State == AudioCaptureState.Idle, "Cancellation clears state and the pending selection immediately.");

        fixture.Open = null;
        var replacement = monitor.SelectAsync("Other", CancellationToken.None);
        await WaitFor(() => monitor.CaptureStatus is { Source: "Other", Recording: true });
        var recorder = fixture.LastRecorder;
        var copiedCallback = recorder.CaptureCallback();
        var samples = new byte[4096 * 4];
        recorder.Emit(samples);
        await replacement.WaitAsync(TimeSpan.FromSeconds(5));

        held.TrySetResult(stale);
        await stale.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(stale.StartedAt == 0 && monitor.CaptureStatus.State == AudioCaptureState.Live,
            "Canceled native activation cannot start capturing after selection changes.");

        monitor.Stop();
        var packets = monitor.PacketCount;
        var ffts = monitor.FftCount;
        var attempts = monitor.MatchAttemptCount;
        await recorder.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        copiedCallback?.Invoke(samples, false, false, Stopwatch.GetTimestamp());
        var bands = Enumerable.Repeat(1f, AudioMonitor.BandCount).ToArray();
        monitor.ReadBands(bands, 1);
        await Task.Delay(Timing.RetryDelay(1) + Timing.CheckInterval * 5);
        Check(monitor.CaptureStatus.State == AudioCaptureState.Idle && !monitor.CaptureStatus.Recording &&
            monitor.PacketCount == packets && monitor.FftCount == ffts && monitor.MatchAttemptCount == attempts &&
            bands.All(level => level == 0), "Stopping rejects late packets and suppresses retry, FFTs, and visible bands.");
    }

    private static async Task CanceledSourceFailureDoesNotFaultDisposal()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        await using var monitor = new AudioMonitor(_ =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("Injected source failure after stopping.");
        }, (_, _) => Task.FromResult<IAudioRecorder?>(null), Timing);
        var ready = monitor.SelectAsync("First", CancellationToken.None);

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            monitor.Stop();
            Check(ready.IsCanceled && monitor.CaptureStatus.State == AudioCaptureState.Idle,
                "An in-flight source initialization can be canceled before it fails.");
        }
        finally { release.Set(); }

        // DisposeAsync also joins the canceled worker and must not replay its source failure.
    }

    public static async Task OwnershipDiagnostics()
    {
        var fixture = new Fixture
        {
            Match = _ => new(MatchState.Waiting, MatchBasis.ExactIdentity, MatchReason.NoActiveAudio),
            OwnershipEvidence = new(1000, 1010, null, [], 0, [], 0)
        };
        foreach (var (collectDiagnostics, collectOwnershipEvidence) in new[] { (false, false), (true, false), (true, true) })
        {
            await using var monitor = fixture.CreateMonitor(collectDiagnostics, collectOwnershipEvidence);
            var track = new TrackState("MSEdge", "Fixture", "", PlayState.Playing) { SessionId = 147 };
            monitor.ObserveMediaSelection(track);
            await monitor.SelectAsync(track.Source, AudioCompetition.Empty, CancellationToken.None, track.SessionId)
                .WaitAsync(TimeSpan.FromSeconds(5));
            var status = monitor.CaptureStatus;
            var diagnostics = monitor.ReadDiagnostics() ?? throw new InvalidOperationException("Missing audio diagnostics.");
            Check(status is { State: AudioCaptureState.Fallback, Reason: AudioCaptureReason.MatchTimeout, Recording: false } &&
                monitor.CaptureAttemptCount == 0 && diagnostics is { State: "Waiting", Reason: "NoActiveAudio" },
                "Ownership diagnostics must not change capture or fallback.");
            if (!collectOwnershipEvidence)
            {
                var json = System.Text.Json.JsonSerializer.Serialize(diagnostics, new System.Text.Json.JsonSerializerOptions(
                    System.Text.Json.JsonSerializerDefaults.Web));
                Check(diagnostics.OwnershipEvidence is null && !json.Contains("\"ownershipEvidence\"", StringComparison.Ordinal),
                    "Without opt-in, the backend's evidence must not be collected or appear in the diagnostic snapshot.");
                continue;
            }

            Check(diagnostics.OwnershipEvidence is
                { InspectionStartedAt: 1000, InspectionCompletedAt: 1010, MediaSessionId: 147, EvidenceEpoch: 0, TopologyRevision: 0 } evidence &&
                evidence.RequestGeneration == status.Generation,
                "The ownership evidence must carry the accepted timestamp, request, session and topology.");
            fixture.LastSource.Changed();
            await WaitFor(() => monitor.ReadDiagnostics()?.OwnershipEvidence is { EvidenceEpoch: 1, TopologyRevision: 0 });
            fixture.LastSource.TopologyChanged();
            await WaitFor(() => monitor.ReadDiagnostics()?.OwnershipEvidence is { EvidenceEpoch: 2, TopologyRevision: 1 } refreshed &&
                refreshed.RequestGeneration == status.Generation);
        }
    }

    public static async Task CompetitionChanges()
    {
        var fixture = new Fixture { MatchCompetition = AudioOwnershipChecks.BrowserMatch };
        await using var monitor = fixture.CreateMonitor();
        var playing = new TrackState("Edge App Window", "Example", "", PlayState.Playing);
        monitor.ObserveMediaSelection(playing);
        var selected = monitor.SelectAsync("Edge App Window", AudioCompetition.Empty, CancellationToken.None);
        await WaitFor(() => monitor.CaptureStatus.Recording);
        var original = fixture.LastRecorder;
        var oldCallback = original.CaptureCallback();
        var silent = new byte[4096 * 4];
        original.Emit(silent, silent: true);
        await selected.WaitAsync(TimeSpan.FromSeconds(5));
        long generation = monitor.CaptureStatus.Generation;

        var competitors = AudioCompetition.FromSources(["MSEdge"]);
        monitor.ObserveMediaSelection(playing with { AudioCompetition = competitors });
        Check(monitor.CaptureStatus.State == AudioCaptureState.Idle,
            "The existing live result is revoked at media observation, before the controller starts a new request.");
        var packets = monitor.PacketCount;
        var attempts = monitor.MatchAttemptCount;
        oldCallback?.Invoke(silent, false, false, Stopwatch.GetTimestamp());
        await monitor.SelectAsync("Edge App Window", AudioCompetition.Empty, CancellationToken.None);
        Check(monitor.CaptureStatus.State == AudioCaptureState.Idle && monitor.MatchAttemptCount == attempts &&
            monitor.PacketCount == packets, "An outdated controller request and old packet cannot restore stale approval.");

        var blocked = monitor.SelectAsync("Edge App Window", competitors, CancellationToken.None);
        Check(monitor.CaptureStatus.Generation > generation && monitor.CaptureStatus.State != AudioCaptureState.Live,
            "The new ownership evidence creates an independent selection.");
        await blocked.WaitAsync(TimeSpan.FromSeconds(5));
        await original.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(monitor.PacketCount == packets && fixture.Created == 1 && monitor.CaptureStatus is
            { State: AudioCaptureState.Fallback, Reason: AudioCaptureReason.AmbiguousSource, Recording: false },
            "The shared browser tree stays unapproved and publishes no old or new audio.");

        var blockedGeneration = monitor.CaptureStatus.Generation;
        await monitor.SelectAsync("EDGE APP WINDOW", AudioCompetition.FromSources(["msedge"]), CancellationToken.None);
        Check(monitor.CaptureStatus.Generation == blockedGeneration, "The equivalent active identity set does not create another request.");

        monitor.ObserveMediaSelection(playing);
        var recovery = monitor.SelectAsync("Edge App Window", AudioCompetition.Empty, CancellationToken.None);
        await WaitFor(() => monitor.CaptureStatus.Recording && fixture.Created == 2);
        fixture.LastRecorder.Emit(silent, silent: true);
        await recovery.WaitAsync(TimeSpan.FromSeconds(5));
        Check(monitor.CaptureStatus is { State: AudioCaptureState.Live, Source: "Edge App Window" } &&
            monitor.CaptureStatus.Generation > blockedGeneration, "When the competitor exits, a silent packet restores the original source.");

        monitor.Stop();
        attempts = monitor.MatchAttemptCount;
        monitor.ObserveMediaSelection(playing with { AudioCompetition = competitors });
        monitor.ObserveMediaSelection(playing);
        Check(monitor.CaptureStatus.State == AudioCaptureState.Idle && monitor.MatchAttemptCount == attempts,
            "Media updates without a new controller request never restart stopped capture.");

        var held = new TaskCompletionSource<IAudioRecorder?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new FakeRecorder(First);
        fixture.Open = (_, _) => held.Task;
        var activationAttempts = monitor.CaptureAttemptCount;
        var pending = monitor.SelectAsync("Edge App Window", AudioCompetition.Empty, CancellationToken.None);
        await WaitFor(() => monitor.CaptureAttemptCount > activationAttempts);
        monitor.ObserveMediaSelection(playing with { AudioCompetition = competitors });
        held.TrySetResult(late);
        await late.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(pending.IsCanceled && late.StartedAt == 0 && !monitor.CaptureStatus.Recording,
            "A competing media identity revokes prior approval even if an unbound recorder returns later.");
    }

    public static async Task BrowserOwnerChangesWithSameMedia()
    {
        const string app = "MSEdge";
        const string edge = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
        var exact = new ProcessIdentity(100, 0, 1000, edge, "", "", [app]);
        var other = new ProcessIdentity(200, 0, 2000, edge, "", "", ["MSEdge.Independent.Default"]);
        var processes = new Dictionary<uint, ProcessIdentity> { [exact.Id] = exact, [other.Id] = other };
        var events = new ConcurrentQueue<AudioCaptureEvent>();
        var fixture = new Fixture
        {
            MatchBrowserOwner = (source, owner) => AudioSourceMatcher.Match(source, processes,
                [new(exact.Id, false, "output"), new(other.Id, false, "output")], browserOwner: owner)
        };
        await using var monitor = fixture.CreateMonitor();
        monitor.Trace += events.Enqueue;
        var firstOwner = new BrowserMediaOwner(exact.Id, exact.CreatedAt, 100);
        var nextOwner = new BrowserMediaOwner(other.Id, other.CreatedAt, 200);
        var until = Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency;
        firstOwner.Renew(until);
        nextOwner.Renew(until);

        var playing = new TrackState(app, "Same title", "Same artist", PlayState.Playing)
        {
            SessionId = 7,
            BrowserOwner = firstOwner
        };
        var low = Tone(200, SpectrumAnalyzer.Size);
        var recorder = await Play(fixture, monitor, playing, low);
        Check(recorder.Target == exact, "The first owner authorizes its own recorder.");
        var initial = events.Single(evt => evt.Kind == "AudioFirstFft");
        var stale = recorder.CaptureCallback()!;
        var packets = monitor.PacketCount;
        var ffts = monitor.FftCount;

        var rebound = playing with { BrowserOwner = nextOwner };
        monitor.ObserveMediaSelection(rebound);
        stale(low, false, false, Stopwatch.GetTimestamp());
        var bars = new float[AudioMonitor.BandCount];
        monitor.ReadBands(bars, 1);
        Check(monitor.CaptureStatus.State == AudioCaptureState.Idle && monitor.PacketCount == packets &&
            monitor.FftCount == ffts && bars.All(level => level == 0),
            "Changing the authenticated owner outdates the old request even when source, title, artist and session ID are the same.");
        await recorder.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var current = await Play(fixture, monitor, rebound, Tone(6000, SpectrumAnalyzer.Size));
        var fresh = events.Single(evt => evt.Kind == "AudioFirstFft" && evt.ConnectionId != initial.ConnectionId);
        Check(current.Target == other && fresh.RequestGeneration > initial.RequestGeneration &&
            fresh.SampleGeneration != initial.SampleGeneration && fresh.PeakBand > initial.PeakBand + 35,
            "A new request follows the new owner, with its own recorder and spectrum generation.");

        nextOwner.Revoke();
        current.Emit(low);
        Check(monitor.PacketCount == packets + 1 && monitor.FftCount == ffts + 1,
            "Packets arriving after the owner proof is revoked cannot enter an approved native recorder.");
        await WaitFor(() => monitor.CaptureStatus is { State: AudioCaptureState.Fallback, Recording: false });
    }

    public static async Task BrowserPidReuseRecovery()
    {
        const string app = "MSEdge._/player.html.fixture.Default";
        const string edge = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
        var root = new ProcessIdentity(100, 0, 1000, edge, "", "", [app]);
        var child = new ProcessIdentity(101, root.Id, 1100, edge, "", "", []);
        var reusedRoot = root with { CreatedAt = 2000 };
        var newChild = child with { Id = 102, CreatedAt = 2100 };
        var events = new ConcurrentQueue<AudioCaptureEvent>();
        var fixture = new Fixture { Match = _ => Inspect(root, child) };
        await using var monitor = fixture.CreateMonitor();
        monitor.Trace += events.Enqueue;
        var playing = new TrackState(app, "Fixture A", "", PlayState.Playing) { SessionId = 7 };
        var low = Tone(200, SpectrumAnalyzer.Size);
        var original = await Play(fixture, monitor, playing, low);
        var generation = monitor.CaptureStatus.Generation;
        var firstFft = events.Single(evt => evt.Kind == "AudioFirstFft");
        var latePacket = original.CaptureCallback()!;
        var oldPackets = monitor.PacketCount;
        var oldFfts = monitor.FftCount;

        Check(Inspect(reusedRoot, child) is { State: MatchState.Waiting, Process: null },
            "A stale audio child's older creation time cannot verify membership of the reused browser PID.");
        fixture.Match = _ => Inspect(reusedRoot, child);
        fixture.LastSource.Changed();
        latePacket(low, false, false, Stopwatch.GetTimestamp());
        await WaitFor(() => monitor.CaptureStatus is { State: AudioCaptureState.Fallback, Recording: false });
        await original.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(monitor.PacketCount == oldPackets && monitor.FftCount == oldFfts,
            "The disconnected or stale process contributed no later packets or FFTs.");

        fixture.Match = _ => Inspect(reusedRoot, newChild);
        var recoveryStarted = Stopwatch.GetTimestamp();
        fixture.LastSource.Changed();
        await WaitFor(() => monitor.ReadDiagnostics() is { Approved: true, TargetProcessId: 100, TargetCreatedAt: 2000 });
        Check(monitor.CaptureStatus.Generation == generation && monitor.CaptureStatus.State != AudioCaptureState.Live &&
            fixture.Created == 2 && fixture.LastRecorder.Target == reusedRoot,
            "The same request approves a new recorder keyed to the reused PID's fresh creation time before audio arrives.");
        latePacket(low, false, false, Stopwatch.GetTimestamp());
        Check(monitor.PacketCount == oldPackets && monitor.FftCount == oldFfts,
            "Even a late callback with a current timestamp cannot enter the new recorder's sample history.");

        var halfHigh = Tone(6000, SpectrumAnalyzer.Size / 2);
        fixture.LastRecorder.Emit(halfHigh);
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);
        Check(monitor.PacketCount == oldPackets + 1 && monitor.FftCount == oldFfts,
            "A new packet makes the rebound source live before a complete fresh FFT window exists.");
        fixture.LastRecorder.Emit(halfHigh);
        var newFft = events.Single(evt => evt.Kind == "AudioFirstFft" && evt.ConnectionId != firstFft.ConnectionId);
        Check(monitor.PacketCount == oldPackets + 2 && monitor.FftCount == oldFfts + 1 &&
            newFft.ProcessCreatedAt == reusedRoot.CreatedAt && newFft.SampleGeneration != firstFft.SampleGeneration &&
            newFft.PeakBand > firstFft.PeakBand + 35,
            "New high-frequency packets produce exactly one fresh high-frequency FFT for the replacement process.");
        Console.WriteLine($"  Edge PID reuse fixture recovered to a new FFT in {Stopwatch.GetElapsedTime(recoveryStarted, newFft.Timestamp).TotalMilliseconds:F0} ms.");

        static AudioMatch Inspect(ProcessIdentity root, ProcessIdentity child) => AudioSourceMatcher.Match(app,
            new Dictionary<uint, ProcessIdentity> { [root.Id] = root, [child.Id] = child }, [new(child.Id, false, "output")]);
    }

    public static async Task InactiveSessionClearsBufferedAudio()
    {
        await CoalescedRevocationClearsBufferedAudio("selected-session");
        await CoalescedRevocationClearsBufferedAudio(null);

        var fixture = new Fixture();
        await using var monitor = fixture.CreateMonitor(timing: Timing with { PacketGrace = 2500 });
        var playing = new TrackState("First", "Playing track", "", PlayState.Playing) { SessionId = 1 };
        var recorder = await Play(fixture, monitor, playing, Tone(115, SpectrumAnalyzer.Size + 1000));
        var originalGeneration = monitor.ReadDiagnostics()?.SampleGeneration;
        var previousPacketTime = Stopwatch.GetTimestamp();
        var queuedCallback = recorder.CaptureCallback()!;
        var packets = monitor.PacketCount;
        var windows = monitor.FftCount;

        fixture.Match = _ => new(MatchState.Waiting, MatchBasis.ExactIdentity, MatchReason.NoActiveAudio);
        fixture.LastSource.Changed();
        await WaitFor(() => monitor.ReadDiagnostics() is { State: nameof(MatchState.Waiting), Approved: false });

        // No UI frames ran while the source was inactive, so approval itself must
        // keep the original, unread analyzer frames out of the next display frame.
        fixture.Match = _ => Matched(First);
        fixture.LastSource.Changed();
        await WaitFor(() => monitor.ReadDiagnostics() is { State: nameof(MatchState.Matched), Approved: true });
        var levels = new float[AudioMonitor.BandCount];
        monitor.ReadBands(levels, 1, Stopwatch.GetTimestamp(), out long staleGeneration);
        Check(staleGeneration == 0 && levels.All(level => level == 0) && !monitor.Capturing,
            "Reapproving the connection cannot expose unread FFT frames or signal from before inactivity.");

        queuedCallback(Tone(115, SpectrumAnalyzer.Size), false, false, previousPacketTime);
        queuedCallback(Tone(115, SpectrumAnalyzer.Size), false, false, 0);
        Check(monitor.PacketCount == packets && monitor.FftCount == windows,
            "Packets recorded before inactivity or with an unknown start time cannot enter the new analyzer window.");

        recorder.Emit(Tone(4500, SpectrumAnalyzer.Size - 1));
        Check(monitor.FftCount == windows, "An incomplete fresh PCM window cannot include any pre-inactivity samples.");
        recorder.Emit(Tone(4500, 1));
        monitor.ReadBands(levels, 1, Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10, out long generation);
        Check(monitor.FftCount == windows + 1 && generation != 0 && generation != originalGeneration &&
            levels.Skip(AudioMonitor.BandCount / 2).Max() > levels.Take(AudioMonitor.BandCount / 2).Max() && fixture.Created == 1,
            "A fresh full window drives the same native recorder in a new sample generation.");

        queuedCallback(Tone(4500, 1), false, false, 0);
        Check(monitor.PacketCount == packets + 3, "After time is confirmed, an occasional timestamp error does not interrupt capture.");

        fixture.Match = _ => new(MatchState.Waiting, MatchBasis.ExactIdentity, MatchReason.NoActiveAudio);
        fixture.LastSource.Changed();
        await WaitFor(() => monitor.ReadDiagnostics() is { State: nameof(MatchState.Waiting), Approved: false });
        fixture.Match = _ => Matched(First);
        fixture.LastSource.Changed();
        await WaitFor(() => monitor.ReadDiagnostics() is { State: nameof(MatchState.Matched), Approved: true });
        queuedCallback(Tone(115, SpectrumAnalyzer.Size), false, false, 0);
        await WaitFor(() => monitor.CaptureStatus is { State: AudioCaptureState.Fallback, Reason: AudioCaptureReason.NoPackets });
        await recorder.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitFor(() => fixture.Created == 2 && monitor.CaptureStatus.Recording);
        fixture.LastRecorder.CaptureCallback()!(Tone(4500, SpectrumAnalyzer.Size), false, false, 0);
        await WaitFor(() => monitor.CaptureStatus.State == AudioCaptureState.Live);
        Check(monitor.FftCount == windows + 2, "If every timestamp is unusable, reopening discards the old native queue and restores live audio.");
    }

    public static async Task ReplacedSessionClearsBufferedAudio()
    {
        var selected = First with { AppId = "First" };
        var processes = new Dictionary<uint, ProcessIdentity> { [selected.Id] = selected, [Other.Id] = Other };
        ActiveAudioSession original = new(selected.Id, false, "output", SessionId: "original-session");
        ActiveAudioSession continuing = new(selected.Id, false, "output", SessionId: "continuing-session");
        ActiveAudioSession replacement = new(selected.Id, false, "output", SessionId: "replacement-session");
        var initial = AudioSourceMatcher.Match("First", processes, [original, continuing]);
        var fixture = new Fixture { Match = _ => initial };
        await using var monitor = fixture.CreateMonitor(timing: Timing with { PacketGrace = 2500 });
        var playing = new TrackState("First", "Playing track", "", PlayState.Playing) { SessionId = 1 };
        var recorder = await Play(fixture, monitor, playing, Tone(115, SpectrumAnalyzer.Size + 1000));
        var originalGeneration = monitor.ReadDiagnostics()!.SampleGeneration;
        var packets = monitor.PacketCount;
        var windows = monitor.FftCount;
        var oldPacketAt = Stopwatch.GetTimestamp();

        var reordered = AudioSourceMatcher.Match("First", processes,
            [continuing, new(Other.Id, false, "output", SessionId: "unrelated-session"), original]);
        await ObserveInspection(reordered, "reordered");
        Check(monitor.ReadDiagnostics()?.SampleGeneration == originalGeneration && fixture.Created == 1,
            "Reordering active sessions or finding an unrelated session must preserve the current samples.");

        // Polling sees both sides of the replacement as active. No callback reported inactivity.
        await ObserveInspection(AudioSourceMatcher.Match("First", processes, [continuing, replacement]), "replaced");
        var levels = new float[AudioMonitor.BandCount];
        monitor.ReadBands(levels, 1, Stopwatch.GetTimestamp(), out long staleGeneration);
        Check(staleGeneration == 0 && levels.All(level => level == 0) && !monitor.Capturing &&
            monitor.ReadDiagnostics()?.SampleGeneration != originalGeneration && fixture.Created == 1,
            "A replaced session must clear unread FFT frames while retaining the recorder.");

        recorder.CaptureCallback()!(Tone(115, SpectrumAnalyzer.Size), false, false, oldPacketAt);
        Check(monitor.PacketCount == packets && monitor.FftCount == windows,
            "Packets captured before the replacement was verified must be ignored.");
        recorder.Emit(Tone(4500, SpectrumAnalyzer.Size - 1));
        Check(monitor.FftCount == windows, "Fresh samples cannot use any of the previous partial FFT window.");
        recorder.Emit(Tone(4500, 1));
        monitor.ReadBands(levels, 1, Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10, out long generation);
        Check(monitor.FftCount == windows + 1 && generation != 0 && fixture.Created == 1 &&
            levels.Skip(AudioMonitor.BandCount / 2).Max() > levels.Take(AudioMonitor.BandCount / 2).Max(),
            "A complete fresh window restores the spectrum after a session replacement on the same output.");

        async Task ObserveInspection(AudioMatch match, string observedAs)
        {
            fixture.Match = _ => match with { RegistrationTarget = observedAs };
            await WaitFor(() => monitor.ReadDiagnostics() is { Approved: true, RegistrationTarget: var marker } && marker == observedAs);
        }
    }

    private static async Task CoalescedRevocationClearsBufferedAudio(string? sessionId)
    {
        var selected = First with { AppId = "First" };
        var processes = new Dictionary<uint, ProcessIdentity> { [selected.Id] = selected, [Other.Id] = Other };
        var matched = AudioSourceMatcher.Match("First", processes,
            [new(selected.Id, false, "output", SessionId: "selected-session"),
             new(Other.Id, false, "output", SessionId: "unrelated-session")]);
        var fixture = new Fixture { Match = _ => matched };
        await using var monitor = fixture.CreateMonitor(timing: Timing with { PacketGrace = 2500, IdentityInterval = 15_000 });
        var playing = new TrackState("First", "Playing track", "", PlayState.Playing) { SessionId = 1 };
        var recorder = await Play(fixture, monitor, playing, Tone(115, SpectrumAnalyzer.Size + 1000));
        var originalGeneration = monitor.ReadDiagnostics()?.SampleGeneration;

        fixture.LastSource.SamplesInvalidated("output", "unrelated-session");
        fixture.LastSource.SamplesInvalidated("unrelated-output");
        await WaitFor(() => monitor.ReadDiagnostics()?.Approved == true);
        Check(monitor.ReadDiagnostics()?.SampleGeneration == originalGeneration && fixture.Created == 1,
            "An unrelated audio session or output does not clear the selected recorder's analyzer.");

        var inspectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finishInspection = new ManualResetEventSlim();
        fixture.Match = _ =>
        {
            inspectEntered.TrySetResult();
            finishInspection.Wait(TimeSpan.FromSeconds(5));
            return matched;
        };

        var oldPacketAt = Stopwatch.GetTimestamp();
        var packets = monitor.PacketCount;
        var windows = monitor.FftCount;
        var queuedCallback = recorder.CaptureCallback()!;
        try
        {
            fixture.LastSource.SamplesInvalidated("output", sessionId);
            await inspectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            fixture.LastSource.Changed();
            finishInspection.Set();
            await WaitFor(() => monitor.ReadDiagnostics()?.Approved == true);
        }
        finally { finishInspection.Set(); }

        var levels = new float[AudioMonitor.BandCount];
        monitor.ReadBands(levels, 1, Stopwatch.GetTimestamp(), out long readGeneration);
        Check(monitor.ReadDiagnostics()?.SampleGeneration != originalGeneration && readGeneration == 0 &&
            levels.All(level => level == 0) && !monitor.Capturing && fixture.Created == 1,
            "Coalesced session or endpoint changes discard unread bands without replacing the recorder.");

        queuedCallback(Tone(115, SpectrumAnalyzer.Size), false, false, oldPacketAt);
        Check(monitor.PacketCount == packets && monitor.FftCount == windows,
            "A callback from before the invalidation must not reach the reapproved recorder.");
        recorder.Emit(Tone(4500, SpectrumAnalyzer.Size - 1));
        Check(monitor.FftCount == windows, "Fresh partial audio cannot complete the old analyzer window.");
        recorder.Emit(Tone(4500, 1));
        monitor.ReadBands(levels, 1, Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10, out readGeneration);
        Check(monitor.FftCount == windows + 1 && readGeneration != 0 &&
            levels.Skip(AudioMonitor.BandCount / 2).Max() > levels.Take(AudioMonitor.BandCount / 2).Max(),
            "A complete window of fresh audio restores the live spectrum on the same recorder.");
    }

    public static async Task SameSessionTransition()
    {
        var fixture = new Fixture();
        await using var monitor = fixture.CreateMonitor();
        var events = new ConcurrentQueue<AudioCaptureEvent>();
        monitor.Trace += events.Enqueue;
        var playing = new TrackState("First", "Old track", "", PlayState.Playing) { SessionId = 1 };
        var recorder = await Play(fixture, monitor, playing, Tone(115, SpectrumAnalyzer.Size + 1000));
        var levels = new float[AudioMonitor.BandCount];
        monitor.ReadBands(levels, 1, Stopwatch.GetTimestamp(), out var sampleGeneration);
        monitor.BandsSubmitted(sampleGeneration);
        var peakBefore = levels.Max();
        Check(peakBefore > 0.5f, "The original low tone has a visible spectrum.");
        var opened = events.Single(evt => evt.Kind == "AudioNativeOpened");
        var low = events.Single(evt => evt.Kind == "AudioFirstFft");
        var queuedCallback = recorder.CaptureCallback()!;
        var packets = monitor.PacketCount;
        var windows = monitor.FftCount;

        var next = playing with { Title = "New track" };
        var at = Stopwatch.GetTimestamp();
        var stopped = next with { IsTransition = true, State = PlayState.Stopped, ObservedAt = at };
        monitor.ObserveMediaSelection(stopped);
        await monitor.SelectAsync(playing.Source, CancellationToken.None);
        recorder.Emit(Tone(115, SpectrumAnalyzer.Size));
        Check(!monitor.Capturing && monitor.CaptureStatus is { State: AudioCaptureState.Live, Recording: true } &&
            !recorder.Disposed.Task.IsCompleted && monitor.PacketCount == packets && monitor.FftCount == windows,
            "The media worker closes the sample gate but retains the healthy native recorder.");

        monitor.ReadBands(levels, 1, at + Stopwatch.Frequency / 30, out sampleGeneration);
        var afterOneFrame = levels.Max();
        monitor.ReadBands(levels, 1, at + Stopwatch.Frequency / 15, out sampleGeneration);
        Check(sampleGeneration == 0 && afterOneFrame < peakBefore && levels.Max() < afterOneFrame && levels.Max() > 0,
            "During the gate all visual levels only decay as time advances, without old FFT history.");

        using var entered = new ManualResetEventSlim();
        using var unblock = new ManualResetEventSlim();
        fixture.Match = _ =>
        {
            entered.Set();
            unblock.Wait(TimeSpan.FromSeconds(2));
            return Matched(First);
        };
        try
        {
            var playingAt = Stopwatch.GetTimestamp();
            monitor.ObserveMediaSelection(next with { ObservedAt = playingAt });
            await WaitFor(() => entered.IsSet);
            recorder.Emit(Tone(4500, SpectrumAnalyzer.Size));
            Check(monitor.PacketCount == packets, "A pending resume match cannot admit packets.");
            unblock.Set();
            await WaitFor(() => events.Any(evt => evt.Kind == "AudioResumeVerified"));

            queuedCallback(Tone(115, SpectrumAnalyzer.Size), false, false, at - 1);
            queuedCallback(Tone(115, SpectrumAnalyzer.Size), false, false, 0);
            Check(monitor.PacketCount == packets && monitor.FftCount == windows,
                "Callbacks delivered after resume can't apply queued pre-resume or untimestamped packets.");
            recorder.Emit(Tone(4500, SpectrumAnalyzer.Size - 1));
            Check(monitor.FftCount == windows, "No old partial FFT window is left to complete.");
            recorder.Emit(Tone(4500, 1));
            Check(monitor.FftCount == windows + 1, "A full new FFT window is usable as soon as it arrives.");
            monitor.ReadBands(levels, 1, Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10, out sampleGeneration);
            monitor.BandsSubmitted(sampleGeneration);

            var firstNewFft = events.Last(evt => evt.Kind == "AudioFirstFft");
            var newBars = events.Last(evt => evt.Kind == "AudioFirstBands");
            Check(fixture.Created == 1 && events.Count(evt => evt.Kind == "AudioNativeOpened") == 1 &&
                firstNewFft.ConnectionId == opened.ConnectionId && firstNewFft.SampleGeneration != opened.SampleGeneration &&
                firstNewFft.PeakBand > low.PeakBand + 35 && newBars.SampleGeneration == firstNewFft.SampleGeneration &&
                levels.Skip(AudioMonitor.BandCount / 2).Max() > levels.Take(AudioMonitor.BandCount / 2).Max(),
                "The same connection delivers a new high-frequency spectrum and corresponding bars in a fresh sample generation.");

            monitor.ObserveMediaSelection(stopped with { ObservedAt = Stopwatch.GetTimestamp() });
            await WaitFor(() => events.Count(evt => evt.Kind == "AudioSuspended") == 2);
            monitor.ObserveMediaSelection(next with { ObservedAt = Stopwatch.GetTimestamp() });
            await WaitFor(() => events.Count(evt => evt.Kind == "AudioResumeVerified") == 2);
            recorder.Emit(Tone(115, SpectrumAnalyzer.Size), silent: true);
            monitor.ReadBands(levels, 1, Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2, out _);
            Check(levels.All(level => level == 0) && fixture.Created == 1,
                "A silent second transition retains the recorder and naturally settles to zero.");
        }
        finally { unblock.Set(); }
    }

    public static async Task TransitionRevocation()
    {
        await Revoked(async (_, monitor, _, stopped) =>
        {
            var startedAt = stopped.ObservedAt;
            for (int repeat = 0; repeat < 5; repeat++)
            {
                await Task.Delay(85);
                monitor.ObserveMediaSelection(stopped with { ObservedAt = Stopwatch.GetTimestamp() });
            }
            Check(!monitor.CaptureStatus.Recording && Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds >= 300,
                "Repeated temporary events cannot extend the recorder deadline.");
        });
        await Revoked((_, monitor, playing, _) =>
        {
            monitor.ObserveMediaSelection(playing with { State = PlayState.Paused });
            Check(!monitor.CaptureStatus.Recording, "Explicit pause releases the capture synchronously.");
            return Task.CompletedTask;
        });
        await Revoked((_, monitor, _, _) =>
        {
            monitor.ObserveMediaSelection(TrackState.Empty);
            Check(!monitor.CaptureStatus.Recording, "Explicit session removal releases the capture synchronously.");
            return Task.CompletedTask;
        });
        await Revoked(async (_, monitor, playing, _) =>
        {
            monitor.ObserveMediaSelection(playing with { SessionId = 2 });
            Check(!monitor.CaptureStatus.Recording, "Another session cannot inherit a recorder even under the same source name.");
            var matches = monitor.MatchAttemptCount;
            await monitor.SelectAsync(playing.Source, playing.AudioCompetition, CancellationToken.None, playing.SessionId);
            Check(monitor.CaptureStatus.State == AudioCaptureState.Idle && monitor.MatchAttemptCount == matches,
                "An outdated UI request cannot start a newer session's recorder under the old session ID.");
        });
        await Revoked((_, monitor, playing, stopped) =>
        {
            monitor.ObserveMediaSelection(stopped with { AudioCompetition = AudioCompetition.FromSources(["Competitor"]) });
            Check(!monitor.CaptureStatus.Recording, "Changed media competition immediately invalidates the retained ownership.");
            monitor.ObserveMediaSelection(playing);
            return Task.CompletedTask;
        });
        await Revoked((fixture, monitor, _, _) =>
        {
            fixture.LastSource.TopologyChanged();
            Check(!monitor.CaptureStatus.Recording, "An endpoint notification immediately releases the retained recorder.");
            return Task.CompletedTask;
        });
        await Revoked((fixture, monitor, _, _) =>
        {
            fixture.LastRecorder.Fail();
            Check(!monitor.CaptureStatus.Recording, "Native recorder termination immediately releases the retained recorder.");
            return Task.CompletedTask;
        });
        await Revoked((_, monitor, playing, _) =>
        {
            monitor.Stop();
            monitor.ObserveMediaSelection(playing);
            return Task.CompletedTask;
        });
        await Revoked((_, monitor, _, _) => monitor.DisposeAsync().AsTask());
        await Revoked((fixture, monitor, playing, _) =>
        {
            fixture.Match = _ => new(MatchState.Ambiguous, MatchBasis.ExactIdentity, MatchReason.MultipleInstances);
            monitor.ObserveMediaSelection(playing with { ObservedAt = Stopwatch.GetTimestamp() });
            return Task.CompletedTask;
        });
        await Revoked((fixture, monitor, playing, _) =>
        {
            fixture.Match = _ => Matched(First with { CreatedAt = First.CreatedAt + 1 });
            monitor.ObserveMediaSelection(playing with { ObservedAt = Stopwatch.GetTimestamp() });
            return Task.CompletedTask;
        });
        await Revoked((fixture, monitor, playing, _) =>
        {
            fixture.Match = _ => Matched(First) with { EndpointIds = ["different-output"] };
            monitor.ObserveMediaSelection(playing with { ObservedAt = Stopwatch.GetTimestamp() });
            return Task.CompletedTask;
        });

        static async Task Revoked(Func<Fixture, AudioMonitor, TrackState, TrackState, Task> revoke)
        {
            var fixture = new Fixture();
            await using var monitor = fixture.CreateMonitor();
            var playing = new TrackState("First", "Track", "", PlayState.Playing) { SessionId = 1 };
            var recorder = await Play(fixture, monitor, playing, Tone(115, SpectrumAnalyzer.Size));
            var stopped = playing with { IsTransition = true, State = PlayState.Stopped, ObservedAt = Stopwatch.GetTimestamp() };
            monitor.ObserveMediaSelection(stopped);
            var packets = monitor.PacketCount;
            var lateCallback = recorder.CaptureCallback()!;
            await revoke(fixture, monitor, playing, stopped);
            await recorder.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            lateCallback(Tone(115, SpectrumAnalyzer.Size), false, false, Stopwatch.GetTimestamp());
            Check(monitor.PacketCount == packets && fixture.Created == 1 && monitor.CaptureStatus.State == AudioCaptureState.Idle,
                "No late packet or observation can revive a retired transition request.");
        }
    }

    public static async Task ResumeRestartsPacketGrace()
    {
        var fixture = new Fixture();
        var timing = Timing with { FirstPacketGrace = 600, PacketGrace = 90, IdentityInterval = 15_000 };
        await using var monitor = fixture.CreateMonitor(timing: timing);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.Trace += trace =>
        {
            if (trace.Kind == "AudioResumeVerified")
                resumed.TrySetResult();
        };
        var playing = new TrackState("First", "Previous track", "", PlayState.Playing) { SessionId = 1 };
        var recorder = await Play(fixture, monitor, playing, Tone(115, SpectrumAnalyzer.Size));
        var next = playing with { Title = "Next track" };
        var at = Stopwatch.GetTimestamp();
        monitor.ObserveMediaSelection(next with { IsTransition = true, State = PlayState.Stopped, ObservedAt = at });

        // Let the last packet from the previous track expire while the sample gate is closed.
        await Task.Delay(timing.PacketGrace + 25);
        monitor.ObserveMediaSelection(next with { ObservedAt = Stopwatch.GetTimestamp() });
        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(timing.CheckInterval * 4);
        Check(!recorder.Disposed.Task.IsCompleted && monitor.CaptureStatus is { State: AudioCaptureState.Live, Recording: true },
            "After verifying the resumed track, the retained recorder gets a fresh grace period for its first new packet.");

        var accepted = monitor.PacketCount;
        recorder.Emit(Tone(4500, SpectrumAnalyzer.Size));
        Check(monitor.PacketCount == accepted + 1 && fixture.Created == 1 && monitor.Capturing,
            "The new audio reaches the same recorder after the old track's packet deadline has passed.");
    }

    private static async Task<FakeRecorder> Play(Fixture fixture, AudioMonitor monitor, TrackState track, byte[] initialSamples)
    {
        monitor.ObserveMediaSelection(track);
        var ready = monitor.SelectAsync(track.Source, CancellationToken.None);
        await WaitFor(() => monitor.CaptureStatus.Recording);
        var recorder = fixture.LastRecorder;
        recorder.Emit(initialSamples);
        await ready.WaitAsync(TimeSpan.FromSeconds(5));
        return recorder;
    }

    private static byte[] Tone(int frequency, int frames)
    {
        var bytes = new byte[frames * 4];
        var samples = MemoryMarshal.Cast<byte, short>(bytes.AsSpan());
        for (int frame = 0; frame < frames; frame++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * frequency * frame / SpectrumAnalyzer.SampleRate) * 12000);
            samples[frame * 2] = samples[frame * 2 + 1] = value;
        }
        return bytes;
    }

    private static AudioMatch Matched(ProcessIdentity target) => new(MatchState.Matched, MatchBasis.ExactIdentity,
        MatchReason.Matched, target, EndpointIds: ["output"], Sessions: [new(target.Id, false, "output", SessionId: "selected-session")]);

    private static async Task WaitFor(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string? description = null)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(5);
        Check(condition(), $"The expected monitor state did not arrive within five seconds: {description}");
    }

    private static void Check(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }

    private sealed class Fixture
    {
        private int created;
        private FakeRecorder? recorder;
        private FakeSource? activeSource;
        private int renderTopologyChanged;
        public Func<string, AudioMatch> Match { get; set; } = _ => Matched(First);
        public Func<AudioCompetition, AudioMatch>? MatchCompetition { get; set; }
        public Func<string, BrowserMediaOwner?, AudioMatch>? MatchBrowserOwner { get; set; }
        public Func<ProcessIdentity, CancellationToken, Task<IAudioRecorder?>>? Open { get; set; }
        public AudioOwnershipEvidence? OwnershipEvidence { get; init; }
        public int Created => Volatile.Read(ref created);
        public FakeRecorder LastRecorder => Volatile.Read(ref recorder)!;
        public FakeSource LastSource => Volatile.Read(ref activeSource)!;
        public void RenderTopologyChanged() => Volatile.Write(ref renderTopologyChanged, 1);
        public bool TakeRenderTopologyChange() => Interlocked.Exchange(ref renderTopologyChanged, 0) != 0;

        public AudioMonitor CreateMonitor(bool collectDiagnostics = false, bool collectOwnershipEvidence = false,
            AudioTiming? timing = null) => new(changed =>
        {
            var source = new FakeSource(this, changed);
            Volatile.Write(ref activeSource, source);
            return source;
        }, (target, token) =>
        {
            if (Open is { } open)
                return open(target, token);
            var opened = new FakeRecorder(target);
            Volatile.Write(ref recorder, opened);
            Interlocked.Increment(ref created);
            return Task.FromResult<IAudioRecorder?>(opened);
        }, timing ?? Timing, collectDiagnostics, collectOwnershipEvidence);
    }

    private sealed class FakeSource(Fixture owner, Action<AudioSourceChange> changed) : IAudioSource
    {
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AudioObservation Inspect(string source, AudioCompetition competition, int topology, bool includeLevels,
            bool includeOwnershipEvidence, BrowserMediaOwner? browserOwner, CancellationToken token)
        {
            if (owner.TakeRenderTopologyChange())
            {
                Changed();
                return new(default, [], TopologyChanged: true);
            }
            return new(owner.MatchBrowserOwner?.Invoke(source, browserOwner) ?? owner.MatchCompetition?.Invoke(competition) ?? owner.Match(source), [],
                includeOwnershipEvidence ? owner.OwnershipEvidence : null);
        }
        public void Changed() => changed(AudioSourceChange.Session);
        public void SamplesInvalidated(string endpointId, string? sessionId = null) =>
            changed(AudioSourceChange.InvalidateSamples(endpointId, sessionId));
        public void DeviceListChanged() => changed(AudioSourceChange.EndpointList);
        public void TopologyChanged() => changed(AudioSourceChange.OutputTopology);
        public void Dispose() => Disposed.TrySetResult();
    }

    private sealed class FakeRecorder(ProcessIdentity target) : IAudioRecorder
    {
        public event AudioPacket? Packet;
        public event Action? Stopped;
        public ProcessIdentity Target { get; } = target;
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long StartedAt { get; private set; }
        public bool IsAlive => !Disposed.Task.IsCompleted;
        public void Start() => StartedAt = Environment.TickCount64;
        public void Emit(ReadOnlySpan<byte> data, bool silent = false) => Packet?.Invoke(data, silent, false, Stopwatch.GetTimestamp());
        public AudioPacket? CaptureCallback() => Packet;
        public void Fail() => Stopped?.Invoke();
        public ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
