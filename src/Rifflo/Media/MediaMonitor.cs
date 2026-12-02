using System.Diagnostics;
using System.Threading.Channels;
using Rifflo.Audio;
using Windows.Foundation;
using Windows.Media.Control;
using MediaSession = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using SessionManager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Rifflo.Media;

public sealed class MediaMonitor : IDisposable, IAsyncDisposable
{
    private const int BrowserProbeInterval = 750;
    private const int InitialConnectionRetryDelay = 500;
    private const int MaximumConnectionRetryDelay = 5000;
    private const int MaximumPendingActivations = 2;
    private const int MaximumMetadataCancellations = 4;
    private static readonly long BrowserProbeLifetime = Stopwatch.Frequency * 2;
    private static readonly TimeSpan ActivationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MetadataDisplayTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MetadataReadTimeout = TimeSpan.FromSeconds(5);

    // Projected WinRT events can arrive on different threads. Only the reader mutates session state.
    private readonly Channel<Action> updates = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions
    {
        SingleReader = true,
        AllowSynchronousContinuations = false
    });
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<MediaSession, Session> sessions = [];
    private readonly PlaybackTransition transition = new();
    private SessionManager? manager;
    private Task? worker;
    private Timer? transitionTimer;
    private Timer? browserProbeTimer;
    private WindowsNowPlayingEdge? browserProbe;
    private Session? browserSession;
    private MediaSession? browserHandle;
    private BrowserMediaOwner? browserOwner;
    private EdgeNowPlaying? browserPlayback;
    private long browserProbeVersion;
    private long nextBrowserProbeAt;
    private bool browserProbePending;
    private int ordinaryEdgeSessionCount;
    private int activeMetadataCancellations;
    private string? browserOwnerProbeStatus;
    private long nextId;
    private long? currentId;
    private long? selectedId;
    private TrackState published = TrackState.Empty;
    private IReadOnlyList<string> sources = Array.Empty<string>();
    private string preferredSource = "";
    private int disposed;

    public event Action<TrackState>? Changed;
    public event Action? SourcesChanged;
    internal event Action<bool>? StartupFailureChanged;

    public IReadOnlyList<string> Sources => Volatile.Read(ref sources);
    internal string? TestSourcePrefix { private get; init; }

    public string PreferredSource
    {
        get => Volatile.Read(ref preferredSource);
        set
        {
            var source = value?.Trim() ?? "";
            if (!MediaSelection.SourceEquals(Interlocked.Exchange(ref preferredSource, source), source))
                PostTimed(PublishSelection);
        }
    }

    public Task StartAsync()
    {
        lock (started)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            worker ??= Task.Run(RunAsync);
            return started.Task;
        }
    }

    private async Task RunAsync()
    {
        try
        {
            var retiringActivations = new List<Task>(MaximumPendingActivations);
            await InitializeSessionsAsync(retiringActivations).ConfigureAwait(false);
            if (Volatile.Read(ref disposed) != 0)
                return;

            started.TrySetResult();

            await foreach (var update in updates.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (Volatile.Read(ref disposed) != 0)
                    break;

                try { update(); }
                catch (SessionManagerReadException error)
                {
                    Debug.WriteLine(error);
                    DetachSessions();
                    PublishSelection(Stopwatch.GetTimestamp());
                    PublishSources();
                    await InitializeSessionsAsync(retiringActivations, reconnecting: true).ConfigureAwait(false);
                }
                catch (Exception error) { Debug.WriteLine(error); }
            }
        }
        catch (OperationCanceledException) when (Volatile.Read(ref disposed) != 0) { }
        catch (Exception error)
        {
            if (!started.TrySetException(error))
                Debug.WriteLine(error);
        }
        finally
        {
            transitionTimer?.Dispose();
            browserProbeTimer?.Dispose();
            InvalidateBrowserOwner();
            DetachSessions();
            updates.Writer.TryComplete();
            started.TrySetCanceled();
        }
    }

    private async Task InitializeSessionsAsync(List<Task> retiringActivations, bool reconnecting = false)
    {
        var token = lifetime.Token;
        int retryDelay = InitialConnectionRetryDelay;
        bool failed = reconnecting;
        if (reconnecting)
        {
            StartupFailureChanged?.Invoke(true);
            await Task.Delay(retryDelay, token).ConfigureAwait(false);
            retryDelay *= 2;
        }

        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                manager = await RequestSessionManagerAsync(retiringActivations, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                manager.SessionsChanged += SessionsChanged;
                manager.CurrentSessionChanged += CurrentSessionChanged;
                RefreshSessions(Stopwatch.GetTimestamp());
                break;
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                Debug.WriteLine(error);
                DetachSessions();
                PublishSources();
                if (!failed)
                {
                    failed = true;
                    StartupFailureChanged?.Invoke(true);
                }
            }

            await Task.Delay(retryDelay, token).ConfigureAwait(false);
            retryDelay = Math.Min(retryDelay * 2, MaximumConnectionRetryDelay);
        }

        if (failed)
            StartupFailureChanged?.Invoke(false);
    }

    private static async Task<SessionManager> RequestSessionManagerAsync(List<Task> retiring, CancellationToken token)
    {
        retiring.RemoveAll(static activation => activation.IsCompleted);
        if (retiring.Count >= MaximumPendingActivations)
            throw new TimeoutException("Previous media manager activations have not finished.");

        var pending = SessionManager.RequestAsync();
        var response = pending.AsTask();
        try { return await response.WaitAsync(ActivationTimeout, token).ConfigureAwait(false); }
        catch (Exception error) when (error is TimeoutException ||
            (error is OperationCanceledException && token.IsCancellationRequested))
        {
            if (!response.IsCompleted)
                retiring.Add(FinishActivationAsync(response, CancelOperation(pending)));
            throw;
        }
    }

    private static async Task FinishActivationAsync(Task response, Task cancellation)
    {
        // Do not release capacity until both the read and its cancellation have finished.
        try { await Task.WhenAll(response, cancellation).ConfigureAwait(false); }
        catch (Exception error) { Debug.WriteLine(error); }
    }

    private void DetachSessions()
    {
        if (manager is { } previous)
        {
            manager = null;
            IgnoreWinRtFailure(() => previous.SessionsChanged -= SessionsChanged);
            IgnoreWinRtFailure(() => previous.CurrentSessionChanged -= CurrentSessionChanged);
        }

        foreach (var session in sessions.Values)
            Unsubscribe(session);
        sessions.Clear();
        currentId = selectedId = null;
        ordinaryEdgeSessionCount = 0;
    }

    private void SessionsChanged(SessionManager sender, SessionsChangedEventArgs args) => PostTimed(observedAt =>
    {
        if (Equals(manager, sender))
            RefreshSessions(observedAt);
    });

    private void CurrentSessionChanged(SessionManager sender, CurrentSessionChangedEventArgs args) => PostTimed(observedAt =>
    {
        if (!Equals(manager, sender))
            return;

        // Windows can return a different wrapper for the current session. Recover tracked
        // identities before trying to correlate it by source.
        bool sourcesRecovered = false;
        foreach (var session in sessions.Values)
            sourcesRecovered |= TryRecoverSource(session);
        if (sourcesRecovered)
            PublishSources();

        RefreshCurrent();
        PublishSelection(observedAt);
    });

    private void RefreshSessions(long observedAt)
    {
        var all = ReadSessionManager(static manager => manager.GetSessions().ToHashSet())
            .Select(handle => (Handle: handle, Source: sessions.TryGetValue(handle, out var existing) && existing.Source.Length != 0
                ? existing.Source : ReadSource(handle)))
            .ToArray();
        ordinaryEdgeSessionCount = all.Count(session => AudioSourceMatcher.IsGenericEdgeSource(session.Source));
        var available = all
            .Where(session => TestSourcePrefix is not { Length: > 0 } prefix || session.Source.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(session => session.Handle, session => session.Source);
        var previous = sessions.Values.Select(session => session.Candidate).ToArray();
        var incoming = available.Values.ToLookup(source => source, StringComparer.OrdinalIgnoreCase);
        var removed = sessions.Values.Where(session => !available.ContainsKey(session.Handle)).ToDictionary(session => session.Id);
        foreach (var session in removed.Values)
        {
            Unsubscribe(session);
            sessions.Remove(session.Handle);
        }

        foreach (var (handle, source) in available)
        {
            if (sessions.TryGetValue(handle, out var tracked))
            {
                tracked.Source = source;
                continue;
            }

            var previousPlayback = PlayState.None;
            // Windows can recreate all wrappers when one app joins or leaves. Preserve the stable
            // selection when the old wrapper still reports an open session for the unique source.
            Session? session = null;
            if (incoming[source].Count() == 1 && MediaSelection.FindUniqueSource(previous, source) is { } previousId &&
                removed.TryGetValue(previousId, out var continuing))
            {
                previousPlayback = ReadPlayback(continuing.Handle);
                if (previousPlayback is not (PlayState.Closed or PlayState.None))
                {
                    session = continuing;
                    session.Handle = handle;
                }
            }
            session ??= new Session(handle, ++nextId, source);

            sessions.Add(handle, session);
            IgnoreWinRtFailure(() => handle.PlaybackInfoChanged += PlaybackInfoChanged);
            IgnoreWinRtFailure(() => handle.MediaPropertiesChanged += MediaPropertiesChanged);
            session.State = ReadPlayback(handle);

            // A previously closed wrapper gives no evidence that the old title still applies.
            bool retainingMetadata = session.State is PlayState.Playing or PlayState.Paused && session.State == previousPlayback;
            if (!retainingMetadata)
                session.Title = session.Artist = "";
            ReadMetadata(session);
        }

        PublishSources();
        RefreshCurrent();
        PublishSelection(observedAt);
    }

    private void PublishSources()
    {
        var nextSources = sessions.Values.Select(session => session.Source)
            .Where(source => source.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!sources.SequenceEqual(nextSources, StringComparer.OrdinalIgnoreCase))
        {
            Volatile.Write(ref sources, Array.AsReadOnly(nextSources));
            SourcesChanged?.Invoke();
        }
    }

    private bool RecoverSource(Session session)
    {
        if (!TryRecoverSource(session))
            return false;

        PublishSources();
        RefreshCurrent();
        return true;
    }

    private bool TryRecoverSource(Session session)
    {
        if (session.Source.Length != 0 || ReadSource(session.Handle) is not { Length: > 0 } source)
            return false;

        // This tracked wrapper contributed no Edge identity to the full session count yet.
        session.Source = source;
        if (AudioSourceMatcher.IsGenericEdgeSource(source))
            ordinaryEdgeSessionCount++;
        return true;
    }

    private void RefreshCurrent()
    {
        var current = ReadSessionManager(static manager => manager.GetCurrentSession());
        if (current is null)
        {
            currentId = null;
            return;
        }

        // GSMTC can return a different WinRT object for the system-current session. Its app
        // identity only tells us which tracked session is current when the app has exactly one.
        currentId = sessions.TryGetValue(current, out var tracked) ? tracked.Id :
            MediaSelection.FindUniqueSource(sessions.Values.Select(session => session.Candidate), ReadSource(current));
    }

    private T ReadSessionManager<T>(Func<SessionManager, T> read)
    {
        try { return read(manager!); }
        catch (Exception error) { throw new SessionManagerReadException(error); }
    }

    private void PlaybackInfoChanged(MediaSession sender, PlaybackInfoChangedEventArgs args) => PostTimed(observedAt =>
    {
        if (!sessions.TryGetValue(sender, out var session))
            return;

        session.State = ReadPlayback(sender);
        RecoverSource(session);
        PublishSelection(observedAt);
    });

    private void MediaPropertiesChanged(MediaSession sender, MediaPropertiesChangedEventArgs args) => PostTimed(observedAt =>
    {
        if (sessions.TryGetValue(sender, out var session))
        {
            bool recoveredSource = RecoverSource(session);
            ReadMetadata(session);
            if (recoveredSource || ReferenceEquals(session, browserSession))
                PublishSelection(observedAt);
        }
    });

    private void ReadMetadata(Session session)
    {
        if (ReferenceEquals(session, browserSession))
            InvalidateBrowserOwner();

        var generation = session.Generation.Begin();
        CancelMetadata(session);
        try
        {
            session.Pending = session.Handle.TryGetMediaPropertiesAsync();
            var startedAt = Stopwatch.GetTimestamp();
            var pendingSince = session.MetadataPendingSince ??= startedAt;
            _ = ReadMetadataAsync(session, generation, session.Pending, startedAt, pendingSince);
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            PostTimed(observedAt => CompleteMetadata(session, generation, "", "", "", 0, observedAt));
        }
    }

    private async Task ReadMetadataAsync(Session session, long generation,
        IAsyncOperation<GlobalSystemMediaTransportControlsSessionMediaProperties> pending, long startedAt, long pendingSince)
    {
        var title = "";
        var artist = "";
        var album = "";
        var number = 0;
        var outcome = MetadataReadOutcome.Finished;
        try
        {
            // Even an unchanged session can stop answering property requests while reporting Playing.
            var read = pending.AsTask();
            var displayBudget = MetadataDisplayTimeout - Stopwatch.GetElapsedTime(pendingSince);
            GlobalSystemMediaTransportControlsSessionMediaProperties properties;
            try { properties = await read.WaitAsync(displayBudget > TimeSpan.Zero ? displayBudget : TimeSpan.Zero).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                // New notifications share the stale title's deadline. This read still has its
                // own deadline for recovering without another notification.
                PostTimed(observedAt => ExpireMetadataDisplay(session, pendingSince, observedAt));
                var remaining = MetadataReadTimeout - Stopwatch.GetElapsedTime(startedAt);
                properties = await read.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero).ConfigureAwait(false);
            }
            title = properties?.Title?.Trim() ?? "";
            artist = properties?.Artist?.Trim() ?? "";
            album = properties?.AlbumTitle?.Trim() ?? "";
            number = properties?.TrackNumber ?? 0;
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException) { outcome = MetadataReadOutcome.TimedOut; }
        catch (Exception error) { Debug.WriteLine(error); }

        PostTimed(observedAt => CompleteMetadata(session, generation, title, artist, album, number, observedAt, outcome));
    }

    private void ExpireMetadataDisplay(Session session, long pendingSince, long observedAt)
    {
        if (session.MetadataPendingSince != pendingSince ||
            !sessions.TryGetValue(session.Handle, out var tracked) || !ReferenceEquals(tracked, session) ||
            (session.Title.Length == 0 && session.Artist.Length == 0))
            return;

        session.Title = session.Artist = "";
        PublishSelection(observedAt);
    }

    private void CompleteMetadata(Session session, long generation, string title, string artist, string album, int number,
        long observedAt, MetadataReadOutcome outcome = MetadataReadOutcome.Finished)
    {
        if (sessions.TryGetValue(session.Handle, out var tracked) && ReferenceEquals(tracked, session) &&
            session.Generation.IsCurrent(generation))
        {
            session.MetadataPendingSince = null;
            if (outcome == MetadataReadOutcome.TimedOut)
                CancelMetadata(session);
            else
                session.Pending = null;
            session.Title = title;
            session.Artist = artist;
            if (title.Length != 0)
            {
                session.CaptionIdentity.Observe(session.LastCaption == (title, artist), album, number);
                session.LastCaption = (title, artist);
                RecoverSource(session);
            }
            PublishSelection(observedAt);
        }
    }

    private void PublishSelection(long observedAt)
    {
        if (transition.Expire(observedAt) is { } expired)
        {
            StopTransitionTimer();
            Publish(expired);
        }

        var candidates = sessions.Values.Select(session => session.Candidate).ToArray();
        var held = candidates.FirstOrDefault(transition.CanHold);
        var selected = MediaSelection.Pick(candidates, PreferredSource, currentId, selectedId, held.Id);
        selectedId = selected?.Id;

        var next = TrackState.Empty;
        var session = selected is { } currentSelection ? sessions.Values.First(entry => entry.Id == currentSelection.Id) : null;
        UpdateBrowserOwner(session);
        if (selected is { } candidate && session is not null)
        {
            var owned = browserOwner?.IsCurrent == true ? browserPlayback : null;
            next = new TrackState(session.Source, owned?.Title ?? session.Title, owned?.Artist ?? session.Artist, session.State)
            {
                SessionId = session.Id,
                AudioEligible = MediaSelection.CanIdentifyAudio(candidate with { State = PlayState.Playing }, candidates) &&
                    (!AudioSourceMatcher.IsGenericEdgeSource(session.Source) || ordinaryEdgeSessionCount == 1),
                AudioCompetition = MediaSelection.FindAudioCompetition(candidate, candidates),
                CaptionRevision = session.CaptionIdentity.Revision,
                BrowserOwner = owned is not null ? browserOwner : null,
                BrowserOwnerProbeStatus = browserOwnerProbeStatus
            };
        }

        var previous = transition.Current;
        next = transition.Observe(next, observedAt);
        if (next.IsTransition && !previous.IsTransition)
            ScheduleTransition(transition.Generation);
        else if (previous.IsTransition && !next.IsTransition)
            StopTransitionTimer();
        Publish(next);
    }

    private void UpdateBrowserOwner(Session? session)
    {
        var unavailable = session is null || !AudioSourceMatcher.IsGenericEdgeSource(session.Source) ? null
            : ordinaryEdgeSessionCount != 1 ? "MultiplePublicEdgeSessions"
            : session.Id != currentId ? "PublicEdgeSessionNotCurrent"
            : session.State != PlayState.Playing || session.Pending is not null || session.Title.Length == 0
                ? "PublicEdgeMetadataNotCurrent"
            : !WindowsNowPlayingEdge.IsAvailable ? "UnsupportedNowPlayingVersion"
            : null;
        if (session is null || !AudioSourceMatcher.IsGenericEdgeSource(session.Source) || unavailable is not null)
        {
            browserOwnerProbeStatus = unavailable;
            browserProbeTimer?.Dispose();
            browserProbeTimer = null;
            if (browserSession is not null)
            {
                InvalidateBrowserOwner();
                browserSession = null;
                browserHandle = null;
            }
            return;
        }

        if (!ReferenceEquals(browserSession, session) || !Equals(browserHandle, session.Handle))
        {
            InvalidateBrowserOwner();
            browserSession = session;
            browserHandle = session.Handle;
        }

        browserProbeTimer ??= new Timer(_ => PostTimed(PublishSelection), null, BrowserProbeInterval, BrowserProbeInterval);
        if (browserOwner is { IsCurrent: false })
        {
            InvalidateBrowserOwner();
            browserOwnerProbeStatus = "NowPlayingEvidenceExpired";
        }
        if (browserProbePending || Environment.TickCount64 < nextBrowserProbeAt)
            return;

        nextBrowserProbeAt = Environment.TickCount64 + BrowserProbeInterval;
        if (!PublicBrowserSelectionIsCurrent(session, session.Handle))
        {
            InvalidateBrowserOwner();
            browserOwnerProbeStatus = "PublicEdgeSelectionChanged";
            return;
        }

        browserProbePending = true;
        browserOwnerProbeStatus ??= "NowPlayingProbePending";
        browserProbe ??= new WindowsNowPlayingEdge();
        _ = ProbeBrowserOwnerAsync(browserProbe, session, session.Handle, browserProbeVersion, Stopwatch.GetTimestamp());
    }

    private async Task ProbeBrowserOwnerAsync(WindowsNowPlayingEdge probe, Session session, MediaSession handle,
        long version, long startedAt)
    {
        EdgeNowPlaying? result = null;
        string? failure = null;
        try { result = await Task.Run(() => probe.Read(session.Source), lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            failure = "NowPlayingProbeFailed";
        }

        PostTimed(observedAt =>
        {
            browserProbePending = false;
            if (browserProbeVersion != version || !ReferenceEquals(browserSession, session) ||
                !Equals(browserHandle, handle))
            {
                PublishSelection(observedAt);
                return;
            }

            long expiresAt = startedAt + BrowserProbeLifetime;
            failure ??= result is null ? probe.LastProbeStatus
                : Stopwatch.GetTimestamp() >= expiresAt ? "NowPlayingEvidenceExpired"
                : !PublicBrowserSelectionIsCurrent(session, handle) ? "PublicEdgeSelectionChanged"
                : result.Title != session.Title || result.Artist != session.Artist ? "PublicEdgeMetadataDiffers"
                : null;
            if (failure is not null || result is not { } playback)
            {
                InvalidateBrowserOwner();
                browserOwnerProbeStatus = failure;
                nextBrowserProbeAt = Environment.TickCount64 + BrowserProbeInterval;
            }
            else
            {
                // The caption and process come from this one native media row.
                // Agreement with the public caption only checks consistency.
                if (browserOwner is not { IsCurrent: true } owner || owner.ProcessId != playback.ProcessId ||
                    owner.CreatedAt != playback.CreatedAt || owner.WindowHandle != playback.WindowHandle ||
                    !string.Equals(owner.ImagePath, playback.ImagePath, StringComparison.OrdinalIgnoreCase))
                {
                    InvalidateBrowserOwner();
                    browserOwner = new(playback.ProcessId, playback.CreatedAt, playback.WindowHandle, playback.ImagePath);
                    nextBrowserProbeAt = Environment.TickCount64 + BrowserProbeInterval;
                }

                browserOwner.Renew(expiresAt);
                browserPlayback = playback;
                browserOwnerProbeStatus = probe.LastProbeStatus;
            }
            PublishSelection(observedAt);
        });
    }

    private bool PublicBrowserSelectionIsCurrent(Session session, MediaSession handle)
    {
        if (manager is null || !Equals(session.Handle, handle) ||
            selectedId != session.Id || currentId != session.Id || session.Pending is not null ||
            session.State != PlayState.Playing)
            return false;

        try
        {
            // Use the complete system list, including paused sessions and
            // sessions outside any verification filter.
            int matching = 0;
            foreach (var available in manager.GetSessions().Distinct())
            {
                var source = ReadSource(available);
                if (source.Length == 0)
                    return false;
                if (!MediaSelection.SourceEquals(source, session.Source))
                    continue;
                if (!Equals(available, handle) || ++matching > 1)
                    return false;
            }

            return matching == 1 && ReadPlayback(handle) == PlayState.Playing &&
                manager.GetCurrentSession() is { } current &&
                MediaSelection.SourceEquals(ReadSource(current), session.Source);
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            return false;
        }
    }

    private void InvalidateBrowserOwner()
    {
        browserProbeVersion++;
        browserOwner?.Revoke();
        browserOwner = null;
        browserPlayback = null;
        nextBrowserProbeAt = 0;
    }

    private void ScheduleTransition(long generation)
    {
        StopTransitionTimer();
        var remaining = transition.Remaining(Stopwatch.GetTimestamp());
        var due = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(remaining.TotalMilliseconds)));
        transitionTimer = new Timer(_ => PostTimed(observedAt => CheckTransition(generation, observedAt)), null, due, Timeout.InfiniteTimeSpan);
    }

    private void StopTransitionTimer()
    {
        transitionTimer?.Dispose();
        transitionTimer = null;
    }

    private void CheckTransition(long generation, long observedAt)
    {
        if (!transition.Current.IsTransition || transition.Generation != generation)
            return;

        if (transition.Expire(observedAt, generation) is { } expired)
        {
            StopTransitionTimer();
            Publish(expired);
        }
        else
            ScheduleTransition(generation);
    }

    private void Publish(TrackState next)
    {
        if (ReferenceEquals(next, published) || Volatile.Read(ref disposed) != 0)
            return;

        published = next;
        Changed?.Invoke(next);
    }

    private void Unsubscribe(Session session)
    {
        IgnoreWinRtFailure(() => session.Handle.PlaybackInfoChanged -= PlaybackInfoChanged);
        IgnoreWinRtFailure(() => session.Handle.MediaPropertiesChanged -= MediaPropertiesChanged);
        CancelMetadata(session);
    }

    private void CancelMetadata(Session session)
    {
        var pending = session.Pending;
        session.Pending = null;
        // The reader owns all starts. A blocked provider can occupy one slot, and
        // retired generations are ignored even when their cancellation is skipped.
        if (pending is null || Volatile.Read(ref session.MetadataCancellationRunning) ||
            Volatile.Read(ref activeMetadataCancellations) >= MaximumMetadataCancellations)
            return;

        Volatile.Write(ref session.MetadataCancellationRunning, true);
        Interlocked.Increment(ref activeMetadataCancellations);
        _ = CancelMetadataAsync(session, pending);
    }

    private async Task CancelMetadataAsync(Session session,
        IAsyncOperation<GlobalSystemMediaTransportControlsSessionMediaProperties> pending)
    {
        try { await CancelOperation(pending).ConfigureAwait(false); }
        finally
        {
            Interlocked.Decrement(ref activeMetadataCancellations);
            Volatile.Write(ref session.MetadataCancellationRunning, false);
        }
    }

    // A WinRT cancellation can block in the provider.
    private static Task CancelOperation<T>(IAsyncOperation<T> pending) => Task.Run(() => IgnoreWinRtFailure(pending.Cancel));

    private static PlayState ReadPlayback(MediaSession session)
    {
        try
        {
            return session.GetPlaybackInfo()?.PlaybackStatus switch
            {
                PlaybackStatus.Playing => PlayState.Playing,
                PlaybackStatus.Paused => PlayState.Paused,
                PlaybackStatus.Stopped => PlayState.Stopped,
                PlaybackStatus.Changing => PlayState.Changing,
                PlaybackStatus.Closed => PlayState.Closed,
                _ => PlayState.None
            };
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            return PlayState.None;
        }
    }

    private static string ReadSource(MediaSession session)
    {
        try { return session.SourceAppUserModelId?.Trim() ?? ""; }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            return "";
        }
    }

    private static void IgnoreWinRtFailure(Action action)
    {
        try { action(); }
        catch (Exception error) { Debug.WriteLine(error); }
    }

    private void Post(Action update)
    {
        if (Volatile.Read(ref disposed) == 0)
            updates.Writer.TryWrite(update);
    }

    private void PostTimed(Action<long> update)
    {
        var observedAt = Stopwatch.GetTimestamp();
        Post(() => update(observedAt));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        updates.Writer.TryComplete();
        started.TrySetCanceled();
        lifetime.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        Task? active;
        lock (started)
            active = worker;
        if (active is not null)
            await active.ConfigureAwait(false);
    }

    private enum MetadataReadOutcome { Finished, TimedOut }

    private sealed class SessionManagerReadException(Exception inner) : Exception("Could not read the media session manager.", inner);

    private sealed class Session(MediaSession handle, long id, string source)
    {
        public MediaSession Handle { get; set; } = handle;
        public long Id { get; } = id;
        public string Source { get; set; } = source;
        public PlayState State { get; set; }
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public (string Title, string Artist) LastCaption { get; set; } = ("", "");
        public IAsyncOperation<GlobalSystemMediaTransportControlsSessionMediaProperties>? Pending { get; set; }
        public long? MetadataPendingSince { get; set; }
        public MetadataGeneration Generation;
        public CaptionTrackIdentity CaptionIdentity;
        public bool MetadataCancellationRunning;

        public MediaCandidate Candidate => new(Id, Source, State, Title.Length != 0);
    }
}
