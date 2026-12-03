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
    private const int MaximumPendingPublicBrowserReads = 2;
    private const int InitialConnectionRetryDelay = 500;
    private const int MaximumConnectionRetryDelay = 5000;
    private const int MaximumPendingActivations = 2;
    private const int MaximumMetadataCancellations = 4;
    private const int MaximumPendingMetadataReads = 2;
    private const int MaximumDetachedMetadataCancellations = MaximumMetadataCancellations * MaximumPendingMetadataReads;
    private const int InitialMetadataRetryDelay = 500;
    private const int MaximumMetadataRetryDelay = 5000;
    private const int InitialPlaybackRetryDelay = 250;
    private const int MaximumPlaybackRetryDelay = 5000;
    private static readonly TimeSpan PlaybackReadGrace = TimeSpan.FromMilliseconds(TrackState.TransitionMilliseconds);
    private static readonly long BrowserProbeLifetime = Stopwatch.Frequency * 2;
    private static readonly long BrowserProbeTimeout = Stopwatch.Frequency * 5;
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
    private readonly BrowserProbeSlot[] browserProbeSlots = [new(), new()];
    private readonly List<(MediaSession Handle, MetadataRead Read)> deferredMetadataCancellations = [];
    private readonly HashSet<MediaSession> metadataCancellationsInProgress = [];
    private SessionManager? manager;
    private Task? worker;
    private Timer? transitionTimer;
    private Timer? pauseHandoffTimer;
    private Timer? browserProbeTimer;
    private BrowserProbeAttempt? browserProbeAttempt;
    private BrowserProbeEvidence? browserProbeEvidence;
    private BrowserPublicCheck? browserPublicCheck;
    private readonly List<BrowserCurrentProjection> browserCurrentProjectionReads = new(MaximumPendingPublicBrowserReads);
    private BrowserCurrentProjection? browserCurrentProjection;
    private bool browserCurrentProjectionPending;
    private long browserPublicGeneration;
    private Session? browserSession;
    private MediaSession? browserHandle;
    private BrowserMediaOwner? browserOwner;
    private EdgeNowPlaying? browserPlayback;
    private long nextBrowserProbeAt;
    private int ordinaryEdgeSessionCount;
    private bool browserProbeFoundListConflict;
    private bool browserCurrentPlaybackConflict;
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
            StopPauseHandoffTimer();
            browserProbeTimer?.Dispose();
            InvalidateBrowserOwner();
            DetachSessions();
            deferredMetadataCancellations.Clear();
            metadataCancellationsInProgress.Clear();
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

        var detached = sessions.Values.ToArray();
        sessions.Clear();
        foreach (var session in detached)
            Unsubscribe(session);
        currentId = selectedId = null;
        ordinaryEdgeSessionCount = 0;
        browserProbeFoundListConflict = false;
        browserCurrentPlaybackConflict = false;
        browserCurrentProjection = null;
        browserCurrentProjectionPending = false;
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

        browserPublicGeneration++;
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
        browserPublicGeneration++;
        var all = ReadSessionManager(static manager => manager.GetSessions().ToHashSet())
            .Select(handle => (Handle: handle, Source: sessions.TryGetValue(handle, out var existing) && existing.Source.Length != 0
                ? existing.Source : ReadSource(handle)))
            .ToArray();
        ordinaryEdgeSessionCount = all.Count(session => AudioSourceMatcher.IsGenericEdgeSource(session.Source));
        if (all.All(session => session.Source.Length != 0))
            browserProbeFoundListConflict = false;
        var available = all
            .Where(session => TestSourcePrefix is not { Length: > 0 } prefix || session.Source.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(session => session.Handle, session => session.Source);
        var previous = sessions.Values.ToLookup(session => session.Source, StringComparer.OrdinalIgnoreCase);
        var incoming = available.Values.ToLookup(source => source, StringComparer.OrdinalIgnoreCase);
        var removed = sessions.Values.Where(session => !available.ContainsKey(session.Handle)).ToDictionary(session => session.Id);
        foreach (var session in removed.Values)
        {
            sessions.Remove(session.Handle);
            Unsubscribe(session);
        }

        foreach (var (handle, source) in available)
        {
            if (sessions.TryGetValue(handle, out var tracked))
            {
                tracked.Source = source;
                RecoverSubscriptions(tracked, observedAt);
                ScheduleSessionRecovery(tracked);
                continue;
            }

            var previousPlayback = PlayState.None;
            // Windows can recreate all wrappers when one app joins or leaves. Preserve the stable
            // selection when the old wrapper still reports an open session for the unique source.
            Session? session = null;
            var previousSameSource = previous[source];
            var previousOpen = previousSameSource.Where(entry => entry.State != PlayState.Closed).Select(entry => entry.Candidate);
            if (incoming[source].Count() == 1 && MediaSelection.FindUniqueSource(previousOpen, source) is { } previousId &&
                removed.TryGetValue(previousId, out var continuing) &&
                !previousSameSource.Any(entry => entry.State == PlayState.Closed &&
                    (!TryReadPlayback(entry.Handle, out var sample) || sample.State != PlayState.Closed)))
            {
                if (TryReadPlayback(continuing.Handle, out var sample))
                {
                    previousPlayback = sample.State;
                    // Opened is continuity evidence only while this same session is holding its previous track.
                    bool holdingOpened = sample.MediaOpened &&
                        transition.CanHold(continuing.Candidate with { State = sample.State, MediaOpened = true }) &&
                        (!transition.Current.IsTransition || transition.Remaining(observedAt) > TimeSpan.Zero);
                    if (previousPlayback is not (PlayState.Closed or PlayState.None) || holdingOpened)
                    {
                        session = continuing;
                        session.Handle = handle;
                    }
                }
            }
            session ??= new Session(handle, ++nextId, source);

            sessions.Add(handle, session);
            SubscribePlayback(session);
            SubscribeMetadata(session);
            RefreshPlayback(session, observedAt);

            // A previously closed wrapper gives no evidence that the old title still applies.
            bool retainingMetadata = session.State is PlayState.Playing or PlayState.Paused && session.State == previousPlayback;
            if (!retainingMetadata)
                session.Title = session.Artist = "";
            ReadMetadata(session);
            ScheduleSessionRecovery(session);
        }

        PublishSources();
        RefreshCurrent();
        PublishSelection(observedAt);
    }

    private bool SubscribePlayback(Session session)
    {
        TypedEventHandler<MediaSession, PlaybackInfoChangedEventArgs>? handler = null;
        handler = (_, _) => PostTimed(observedAt =>
        {
            if (ReferenceEquals(session.PlaybackHandler, handler))
                RefreshPlaybackSelection(session, observedAt);
        });
        if (!TryWinRtAction(() => session.Handle.PlaybackInfoChanged += handler))
            return false;

        session.PlaybackHandler = handler;
        return true;
    }

    private bool SubscribeMetadata(Session session)
    {
        TypedEventHandler<MediaSession, MediaPropertiesChangedEventArgs>? handler = null;
        handler = (_, _) => PostTimed(observedAt =>
        {
            if (ReferenceEquals(session.MetadataHandler, handler))
                RefreshMetadataSelection(session, observedAt);
        });
        if (!TryWinRtAction(() => session.Handle.MediaPropertiesChanged += handler))
            return false;

        session.MetadataHandler = handler;
        return true;
    }

    private bool RecoverSubscriptions(Session session, long observedAt)
    {
        bool refreshPlayback = !session.PlaybackSubscribed;
        bool reopened = false;
        if (refreshPlayback)
        {
            SubscribePlayback(session);
            // A readable session can still reject its change notification registration.
            reopened = RefreshPlayback(session, observedAt);
        }

        bool recoveredMetadata = !session.MetadataSubscribed && SubscribeMetadata(session);
        if (reopened || recoveredMetadata)
            ReadMetadata(session);

        return refreshPlayback || recoveredMetadata;
    }

    private void ScheduleSessionRecovery(Session session)
    {
        if (session.PlaybackSubscribed && session.MetadataSubscribed && session.Source.Length != 0)
        {
            StopSessionRecovery(session);
            session.SessionRecoveryDelay = InitialConnectionRetryDelay;
            return;
        }
        if (session.SessionRecoveryTimer is not null)
            return;

        Timer? retry = null;
        retry = new Timer(_ => PostTimed(observedAt =>
        {
            if (!ReferenceEquals(session.SessionRecoveryTimer, retry))
                return;

            StopSessionRecovery(session);
            bool shouldPublish = RecoverSource(session);
            bool wasClosed = session.State == PlayState.Closed;
            shouldPublish |= RecoverSubscriptions(session, observedAt);
            if (wasClosed != (session.State == PlayState.Closed))
                RefreshCurrent();
            if (!session.MetadataSubscribed && !session.NeedsMetadataOnReopen && session.Pending is null &&
                session.MetadataRetryTimer is null && session.MetadataReads.Count < MaximumPendingMetadataReads)
            {
                // Periodic reads can follow track changes while the properties event is unavailable.
                ReadMetadata(session, polling: true);
                shouldPublish = true;
            }
            ScheduleSessionRecovery(session);
            if (shouldPublish)
                PublishSelection(observedAt);
        }), null, session.SessionRecoveryDelay, Timeout.Infinite);
        session.SessionRecoveryTimer = retry;
        session.SessionRecoveryDelay = Math.Min(session.SessionRecoveryDelay * 2, MaximumConnectionRetryDelay);
    }

    private static void StopSessionRecovery(Session session)
    {
        session.SessionRecoveryTimer?.Dispose();
        session.SessionRecoveryTimer = null;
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
        var previousProjection = browserCurrentProjection;
        browserCurrentProjection = null;
        browserCurrentProjectionPending = false;
        if (current is null)
        {
            currentId = null;
            browserCurrentPlaybackConflict = false;
            return;
        }

        if (sessions.TryGetValue(current, out var tracked))
        {
            currentId = tracked.State == PlayState.Closed ? null : tracked.Id;
            browserCurrentPlaybackConflict = false;
            return;
        }

        // A separate WinRT wrapper can identify an open session by app ID when only one is open.
        var source = ReadSource(current);
        var projected = MediaSelection.FindUniqueSource(sessions.Values.Where(session => session.State != PlayState.Closed)
            .Select(session => session.Candidate), source);
        bool isOrdinaryEdge = AudioSourceMatcher.IsGenericEdgeSource(source);
        if (isOrdinaryEdge && projected is { } id)
        {
            var session = sessions.Values.First(entry => entry.Id == id);
            var projection = new BrowserCurrentProjection(session, session.Handle, current);
            if (previousProjection != projection)
                currentId = null;
            browserCurrentProjection = projection;
            browserCurrentProjectionPending = true;
            return;
        }

        currentId = projected;
        if (!isOrdinaryEdge)
            browserCurrentPlaybackConflict = false;
        if (projected.HasValue && TryReadPlayback(current, out var playback) && playback.State == PlayState.Closed)
            currentId = null;
    }

    private void CheckBrowserCurrentProjection()
    {
        if (!browserCurrentProjectionPending || browserCurrentProjection is not { } projection ||
            browserCurrentProjectionReads.Count + (browserPublicCheck is null ? 0 : 1) >= MaximumPendingPublicBrowserReads ||
            Equals(browserPublicCheck?.ProjectedCurrentHandle, projection.CurrentHandle) || IsReadingBrowserCurrentProjection(projection))
            return;

        // Leave one spare public slot when an earlier projected wrapper is still blocked.
        browserCurrentProjectionReads.Add(projection);
        browserCurrentProjectionPending = false;
        _ = ReadBrowserCurrentProjectionAsync(projection);
    }

    private bool IsReadingBrowserCurrentProjection(BrowserCurrentProjection projection) =>
        browserCurrentProjectionReads.Any(read => Equals(read.CurrentHandle, projection.CurrentHandle));

    private async Task ReadBrowserCurrentProjectionAsync(BrowserCurrentProjection projection)
    {
        var token = lifetime.Token;
        var startedAt = Stopwatch.GetTimestamp();
        PlaybackSample? playback;
        try
        {
            playback = await Task.Run<PlaybackSample?>(() => TryReadPlayback(projection.CurrentHandle, out var sample) ? sample : null, token)
                .WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }

        PostTimed(observedAt =>
        {
            browserCurrentProjectionReads.Remove(projection);
            if (ReferenceEquals(browserCurrentProjection, projection))
            {
                if (Stopwatch.GetTimestamp() - startedAt >= BrowserProbeLifetime)
                    browserCurrentProjectionPending = true;
                else if (playback is { } observed)
                {
                    currentId = observed.State == PlayState.Closed ? null : projection.Session.Id;
                    browserCurrentPlaybackConflict = observed.State != PlayState.Playing;
                }
                else if (!browserCurrentPlaybackConflict)
                    currentId = projection.Session.Id;
            }
            PublishSelection(observedAt);
        });
    }

    private T ReadSessionManager<T>(Func<SessionManager, T> read)
    {
        try { return read(manager!); }
        catch (Exception error) { throw new SessionManagerReadException(error); }
    }

    private void RefreshPlaybackSelection(Session session, long observedAt)
    {
        if (selectedId == session.Id)
            browserPublicGeneration++;

        bool wasClosed = session.State == PlayState.Closed;
        if (RefreshPlayback(session, observedAt))
            ReadMetadata(session);
        if (!RecoverSource(session) && wasClosed != (session.State == PlayState.Closed))
            RefreshCurrent();
        PublishSelection(observedAt);
    }

    private bool RefreshPlayback(Session session, long observedAt) =>
        ApplyPlayback(session, TryReadPlayback(session.Handle, out var sample) ? sample : null, observedAt);

    private bool ApplyPlayback(Session session, PlaybackSample? playback, long observedAt)
    {
        bool reopened = false;
        if (playback is { } sample)
        {
            ResetPlaybackRetry(session);
            var state = sample.State;
            session.State = state;
            session.MediaOpened = sample.MediaOpened;
            if (state == PlayState.Closed && !session.NeedsMetadataOnReopen)
            {
                // A reused registration must not inherit the captions or reads from before it closed.
                session.NeedsMetadataOnReopen = true;
                session.Generation.Begin();
                CancelMetadata(session);
                StopMetadataDisplayExpiry(session);
                session.MetadataRefreshPending = session.MetadataReadFailed = false;
                session.Title = session.Artist = "";
                session.LastCaption = ("", "");
            }
            else if (session.NeedsMetadataOnReopen && state is PlayState.Playing or PlayState.Paused)
            {
                session.NeedsMetadataOnReopen = false;
                reopened = true;
            }
        }
        else
        {
            long failedSince = session.PlaybackFailureSince ??= observedAt;
            var grace = PlaybackReadGrace - Stopwatch.GetElapsedTime(failedSince, observedAt);
            if (grace <= TimeSpan.Zero && session.State != PlayState.Closed)
            {
                session.State = PlayState.None;
                session.MediaOpened = false;
            }
            SchedulePlaybackRetry(session, grace);
        }

        if (session.State == PlayState.Playing)
            ScheduleMetadataRetry(session);
        else
            StopMetadataRetry(session);
        return reopened;
    }

    private void SchedulePlaybackRetry(Session session, TimeSpan grace)
    {
        if (session.PlaybackRetryTimer is not null)
            return;

        int delay = session.PlaybackRetryDelay;
        if (session.State is not (PlayState.None or PlayState.Closed))
            delay = Math.Min(delay, Math.Max(1, (int)Math.Ceiling(grace.TotalMilliseconds)));

        Timer? retry = null;
        retry = new Timer(_ => PostTimed(observedAt =>
        {
            if (!ReferenceEquals(session.PlaybackRetryTimer, retry))
                return;

            StopPlaybackRetry(session);
            RefreshPlaybackSelection(session, observedAt);
        }), null, delay, Timeout.Infinite);
        session.PlaybackRetryTimer = retry;
        session.PlaybackRetryDelay = Math.Min(session.PlaybackRetryDelay * 2, MaximumPlaybackRetryDelay);
    }

    private static void StopPlaybackRetry(Session session)
    {
        session.PlaybackRetryTimer?.Dispose();
        session.PlaybackRetryTimer = null;
    }

    private static void ResetPlaybackRetry(Session session)
    {
        StopPlaybackRetry(session);
        session.PlaybackFailureSince = null;
        session.PlaybackRetryDelay = InitialPlaybackRetryDelay;
    }

    private void RefreshMetadataSelection(Session session, long observedAt)
    {
        bool recoveredSource = RecoverSource(session);
        ReadMetadata(session);
        if (recoveredSource || ReferenceEquals(session, browserSession))
            PublishSelection(observedAt);
    }

    private void ReadMetadata(Session session, bool retry = false, bool polling = false)
    {
        if (session.NeedsMetadataOnReopen)
            return;

        if (!polling && ReferenceEquals(session, browserSession))
            InvalidateBrowserOwner();

        session.IsPollingMetadata = polling;
        StopMetadataRetry(session);
        if (!retry)
            session.MetadataRetryDelay = InitialMetadataRetryDelay;
        if (session.MetadataPendingSince is null)
        {
            var pendingSince = Stopwatch.GetTimestamp();
            session.MetadataPendingSince = pendingSince;
            if (session.Title.Length > 0 || session.Artist.Length > 0)
                session.MetadataDisplayTimer = new Timer(_ => PostTimed(observedAt => ExpireMetadataDisplay(session, pendingSince, observedAt)),
                    null, MetadataDisplayTimeout, Timeout.InfiniteTimeSpan);
        }

        var generation = session.Generation.Begin();
        CancelMetadata(session);
        session.MetadataReads.RemoveAll(static read => read.IsCompleted);
        if (session.MetadataReads.Count >= MaximumPendingMetadataReads)
        {
            // Multiple notifications while the provider is busy need only one read of the latest properties.
            session.MetadataRefreshPending |= !retry;
            return;
        }

        session.MetadataRefreshPending = false;
        try
        {
            var pending = new MetadataRead(session.Handle.TryGetMediaPropertiesAsync());
            session.Pending = pending;
            var response = pending.Operation.AsTask();
            pending.Response = response;
            session.MetadataReads.Add(pending);
            session.MetadataReadsLifetime ??= CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            _ = ReadMetadataAsync(session, generation, pending, response, session.MetadataReadsLifetime.Token);
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            PostTimed(observedAt => FailMetadata(session, generation, observedAt, cancelPending: true));
        }
    }

    private async Task ReadMetadataAsync(Session session, long generation, MetadataRead pending,
        Task<GlobalSystemMediaTransportControlsSessionMediaProperties> response, CancellationToken token)
    {
        try
        {
            var properties = await response.WaitAsync(MetadataReadTimeout, token).ConfigureAwait(false);
            var title = properties?.Title?.Trim() ?? "";
            var artist = properties?.Artist?.Trim() ?? "";
            var album = properties?.AlbumTitle?.Trim() ?? "";
            var number = properties?.TrackNumber ?? 0;
            PostTimed(observedAt => CompleteMetadata(session, generation, title, artist, album, number, observedAt));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (TimeoutException) when (!response.IsCompleted)
        {
            PostTimed(observedAt => FailMetadata(session, generation, observedAt, cancelPending: true));
            // Keep the slot occupied until the provider returns, even when its result no longer applies.
            try { await response.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { Debug.WriteLine(error); }
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            PostTimed(observedAt => FailMetadata(session, generation, observedAt));
        }
        finally
        {
            Post(() =>
            {
                if (token.IsCancellationRequested || !session.MetadataReads.Remove(pending))
                    return;

                if (session.MetadataRefreshPending)
                    ReadMetadata(session);
                else
                    ScheduleMetadataRetry(session);
            });
        }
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

    private bool IsCurrentMetadata(Session session, long generation) => session.Generation.IsCurrent(generation) &&
        sessions.TryGetValue(session.Handle, out var tracked) && ReferenceEquals(tracked, session);

    private void CompleteMetadata(Session session, long generation, string title, string artist, string album, int number, long observedAt)
    {
        if (!IsCurrentMetadata(session, generation))
            return;

        bool verifyOwner = session.IsPollingMetadata && ReferenceEquals(session, browserSession);
        var previousCaption = (session.Title, session.Artist);
        long previousRevision = session.CaptionIdentity.Revision;
        StopMetadataDisplayExpiry(session);
        session.Pending = null;
        session.MetadataReadFailed = false;
        session.Title = title;
        session.Artist = artist;
        if (title.Length != 0)
        {
            session.CaptionIdentity.Observe(session.LastCaption == (title, artist), album, number);
            session.LastCaption = (title, artist);
        }
        if (verifyOwner && (previousCaption != (title, artist) || previousRevision != session.CaptionIdentity.Revision))
            InvalidateBrowserOwner();
        if (title.Length != 0)
            RecoverSource(session);
        PublishSelection(observedAt);
    }

    private void FailMetadata(Session session, long generation, long observedAt, bool cancelPending = false)
    {
        if (!IsCurrentMetadata(session, generation))
            return;

        if (cancelPending)
            CancelMetadata(session);
        else
            session.Pending = null;

        session.MetadataReadFailed = true;
        ScheduleMetadataRetry(session);
        PublishSelection(observedAt);
    }

    private void ScheduleMetadataRetry(Session session)
    {
        if (!session.MetadataReadFailed || session.State != PlayState.Playing || session.Pending is not null ||
            session.MetadataRetryTimer is not null || session.MetadataReads.Count >= MaximumPendingMetadataReads)
            return;

        Timer? retry = null;
        retry = new Timer(_ => Post(() =>
        {
            if (ReferenceEquals(session.MetadataRetryTimer, retry))
                ReadMetadata(session, retry: true);
        }), null, session.MetadataRetryDelay, Timeout.Infinite);
        session.MetadataRetryTimer = retry;
        session.MetadataRetryDelay = Math.Min(session.MetadataRetryDelay * 2, MaximumMetadataRetryDelay);
    }

    private static void StopMetadataRetry(Session session)
    {
        session.MetadataRetryTimer?.Dispose();
        session.MetadataRetryTimer = null;
    }

    private static void StopMetadataDisplayExpiry(Session session)
    {
        session.MetadataDisplayTimer?.Dispose();
        session.MetadataDisplayTimer = null;
        session.MetadataPendingSince = null;
        session.IsPollingMetadata = false;
    }

    private void PublishSelection(long observedAt)
    {
        if (transition.Expire(observedAt) is { } expired)
        {
            StopTransitionTimer();
            if (expired.State != PlayState.Paused)
                Publish(expired);
        }

        CheckBrowserCurrentProjection();
        var candidates = sessions.Values.Select(entry => entry.Candidate).ToArray();
        // An inactive Windows current session must not cut short the displayed player's pause tail.
        var held = candidates.FirstOrDefault(candidate => transition.CanHold(candidate) ||
            transition.CanKeepPaused(candidate, observedAt));
        var selected = MediaSelection.Pick(candidates, PreferredSource, currentId, selectedId, held.Id);
        if (selectedId != selected?.Id)
            browserPublicGeneration++;
        selectedId = selected?.Id;
        var session = selected is { } currentSelection ? sessions.Values.First(entry => entry.Id == currentSelection.Id) : null;
        UpdateBrowserOwner(session);

        var next = TrackState.Empty;
        if (selected is { } candidate && session is not null)
        {
            var owned = browserOwner?.IsCurrent == true ? browserPlayback : null;
            next = new TrackState(session.Source, owned?.Title ?? session.Title, owned?.Artist ?? session.Artist, session.State)
            {
                SessionId = session.Id,
                AudioEligible = MediaSelection.CanIdentifyAudio(candidate with { State = PlayState.Playing }, candidates) &&
                    (!AudioSourceMatcher.IsGenericEdgeSource(session.Source) ||
                        (ordinaryEdgeSessionCount == 1 && !browserProbeFoundListConflict && !browserCurrentPlaybackConflict &&
                            session.PlaybackFailureSince is null)),
                AudioCompetition = MediaSelection.FindAudioCompetition(candidate, candidates),
                CaptionRevision = session.CaptionIdentity.Revision,
                BrowserOwner = owned is not null ? browserOwner : null,
                BrowserOwnerProbeStatus = browserOwnerProbeStatus
            };
        }

        var previous = transition.Current;
        next = transition.Observe(next, observedAt, selected?.MediaOpened == true);
        if (next.IsTransition && !previous.IsTransition)
            ScheduleTransition(transition.Generation);
        else if (previous.IsTransition && !next.IsTransition)
            StopTransitionTimer();
        if (transition.PauseTailRemaining(observedAt) > TimeSpan.Zero)
            SchedulePauseHandoff();
        else
            StopPauseHandoffTimer();
        Publish(next);
    }

    private void UpdateBrowserOwner(Session? session)
    {
        var unavailable = session is null || !AudioSourceMatcher.IsGenericEdgeSource(session.Source) ? null
            : ordinaryEdgeSessionCount != 1 ? "MultiplePublicEdgeSessions"
            : session.Id != currentId ? "PublicEdgeSessionNotCurrent"
            : session.PlaybackFailureSince is not null ? "PublicEdgePlaybackUnavailable"
            : session.State != PlayState.Playing || session.MetadataBlocksBrowserOwnership || session.Title.Length == 0
                ? "PublicEdgeMetadataNotCurrent"
            : !WindowsNowPlayingEdge.IsAvailable ? "UnsupportedNowPlayingVersion"
            : null;
        if (session is null || !AudioSourceMatcher.IsGenericEdgeSource(session.Source) || unavailable is not null)
        {
            if (browserSession is not null)
            {
                InvalidateBrowserOwner();
                browserSession = null;
                browserHandle = null;
            }
            browserOwnerProbeStatus = unavailable;
            if (session is { State: PlayState.Playing } && AudioSourceMatcher.IsGenericEdgeSource(session.Source) &&
                ordinaryEdgeSessionCount == 1 && (browserProbeFoundListConflict || browserCurrentPlaybackConflict))
            {
                // The current projection can reopen while the subscribed list wrapper stays Playing.
                // Use the bounded public slot even when private ownership no longer applies.
                ScheduleBrowserCheck();
                CheckPublicBrowser(session, verifyOwner: false, recheckCurrent: browserCurrentPlaybackConflict);
            }
            else
            {
                browserProbeTimer?.Dispose();
                browserProbeTimer = null;
            }
            return;
        }

        if (!ReferenceEquals(browserSession, session) || !Equals(browserHandle, session.Handle))
        {
            InvalidateBrowserOwner();
            browserSession = session;
            browserHandle = session.Handle;
        }

        ScheduleBrowserCheck();
        if (browserOwner is { IsCurrent: false })
        {
            RevokeBrowserOwner();
            browserOwnerProbeStatus = "NowPlayingEvidenceExpired";
        }
        if (browserProbeAttempt is { } pending && Stopwatch.GetTimestamp() - pending.StartedAt >= BrowserProbeTimeout)
        {
            browserProbeAttempt = null;
            browserOwnerProbeStatus = "NowPlayingProbeTimedOut";
        }
        CheckPublicBrowser(session, verifyOwner: true);
    }

    private void StartBrowserProbe(string source)
    {
        var slot = browserProbeSlots.FirstOrDefault(static slot => slot.IsAvailable);
        if (slot is null)
        {
            browserOwnerProbeStatus ??= "NowPlayingProbesBusy";
            return;
        }

        browserOwnerProbeStatus ??= "NowPlayingProbePending";
        var startedAt = Stopwatch.GetTimestamp();
        var attempt = new BrowserProbeAttempt(slot.Start(source, lifetime.Token), startedAt);
        browserProbeAttempt = attempt;
        _ = ObserveBrowserProbeAsync(attempt);
    }

    private void ScheduleBrowserCheck()
    {
        if (browserProbeTimer is not null)
            return;

        Timer? timer = null;
        timer = new Timer(_ => PostTimed(observedAt =>
        {
            if (ReferenceEquals(browserProbeTimer, timer))
                PublishSelection(observedAt);
        }), null, BrowserProbeInterval, BrowserProbeInterval);
        browserProbeTimer = timer;
    }

    private async Task ObserveBrowserProbeAsync(BrowserProbeAttempt attempt)
    {
        BrowserProbeResult result;
        try { result = await attempt.Read.WaitAsync(lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }

        PostTimed(observedAt =>
        {
            if (!ReferenceEquals(browserProbeAttempt, attempt))
                return;

            browserProbeAttempt = null;
            browserProbeEvidence = new(result, attempt.StartedAt);
            PublishSelection(observedAt);
        });
    }

    private void CheckPublicBrowser(Session session, bool verifyOwner, bool recheckCurrent = false)
    {
        if (browserPublicCheck is { } pending)
        {
            // A timed-out call still occupies the slot until the provider returns.
            if (Stopwatch.GetTimestamp() - pending.StartedAt >= BrowserProbeLifetime)
                ExpirePublicBrowserCheck();
            return;
        }
        if (browserCurrentProjectionReads.Count >= MaximumPendingPublicBrowserReads ||
            (browserCurrentProjection is { } projection && IsReadingBrowserCurrentProjection(projection)))
            return;

        // Validate ready private evidence immediately with a new snapshot. It cannot reuse a periodic read already in flight.
        var evidence = verifyOwner ? browserProbeEvidence : null;
        long now = Environment.TickCount64;
        if (manager is not { } publicManager || (evidence is null && now < nextBrowserProbeAt))
            return;

        if (evidence is null)
            nextBrowserProbeAt = now + BrowserProbeInterval;
        var check = new BrowserPublicCheck(session, session.Handle, browserPublicGeneration,
            Stopwatch.GetTimestamp(), verifyOwner, recheckCurrent, evidence, browserCurrentProjection?.CurrentHandle);
        browserPublicCheck = check;
        _ = ObservePublicBrowserCheckAsync(check, publicManager, session.Source);
    }

    private async Task ObservePublicBrowserCheckAsync(BrowserPublicCheck check, SessionManager publicManager, string source)
    {
        var token = lifetime.Token;
        var handle = check.Handle;
        bool readPlayback = check.VerifyOwner || check.RecheckCurrent;
        BrowserPublicSnapshot snapshot;
        try
        {
            snapshot = await Task.Run(() => ReadPublicBrowserSnapshot(publicManager, handle, source, readPlayback), token)
                .WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }

        PostTimed(observedAt => CompletePublicBrowserCheck(check, publicManager, snapshot, observedAt));
    }

    private void CompletePublicBrowserCheck(BrowserPublicCheck check, SessionManager publicManager,
        BrowserPublicSnapshot snapshot, long observedAt)
    {
        browserPublicCheck = null;
        var session = check.Session;
        if (browserPublicGeneration == check.Generation && ReferenceEquals(manager, publicManager) &&
            selectedId == session.Id && Equals(session.Handle, check.Handle))
        {
            if (Stopwatch.GetTimestamp() - check.StartedAt >= BrowserProbeLifetime)
                ExpirePublicBrowserCheck();
            else if (snapshot.Error is { } error)
                throw new SessionManagerReadException(error);
            else
                ApplyPublicBrowserSnapshot(check, snapshot, observedAt);
        }

        PublishSelection(observedAt);
    }

    private void ApplyPublicBrowserSnapshot(BrowserPublicCheck check, BrowserPublicSnapshot snapshot, long observedAt)
    {
        if (snapshot.List != BrowserPublicList.Unknown)
            browserProbeFoundListConflict = snapshot.List == BrowserPublicList.Conflicting;
        if (!check.VerifyOwner)
        {
            if (check.RecheckCurrent && snapshot.List == BrowserPublicList.Unique &&
                snapshot.CurrentPlaybackConflict is { } currentConflict)
            {
                if (snapshot.Current)
                    currentId = check.Session.Id;
                browserCurrentPlaybackConflict = currentConflict;
            }
            return;
        }

        var session = check.Session;
        if (snapshot.List == BrowserPublicList.Unique && snapshot.Playback?.State != PlayState.Playing)
        {
            ApplyPlayback(session, snapshot.Playback, observedAt);
            if (snapshot.Playback?.State == PlayState.Closed)
            {
                currentId = null;
                browserCurrentPlaybackConflict = false;
            }
        }
        if (snapshot.CurrentPlaybackConflict is { } conflict)
            browserCurrentPlaybackConflict = conflict;

        bool valid = snapshot.List == BrowserPublicList.Unique && snapshot.Current &&
            snapshot.Playback?.State == PlayState.Playing && currentId == session.Id && session.State == PlayState.Playing &&
            !session.MetadataBlocksBrowserOwnership;
        if (check.Evidence is { } evidence && ReferenceEquals(browserProbeEvidence, evidence))
        {
            browserProbeEvidence = null;
            ApplyBrowserProbeEvidence(evidence, session, valid);
        }
        else if (!valid)
            RejectBrowserProbe("PublicEdgeSelectionChanged");
        else if (browserProbeAttempt is null && browserProbeEvidence is null)
            StartBrowserProbe(session.Source);
    }

    private void ApplyBrowserProbeEvidence(BrowserProbeEvidence evidence, Session session, bool publicSelectionIsCurrent)
    {
        long now = Stopwatch.GetTimestamp();
        long expiresAt = evidence.StartedAt + BrowserProbeLifetime;
        var (playback, status) = evidence.Result;
        var failure = now - evidence.StartedAt >= BrowserProbeTimeout ? "NowPlayingProbeTimedOut"
            : playback is null ? status
            : now >= expiresAt ? "NowPlayingEvidenceExpired"
            : !publicSelectionIsCurrent ? "PublicEdgeSelectionChanged"
            : playback.Title != session.Title || playback.Artist != session.Artist ? "PublicEdgeMetadataDiffers"
            : null;
        if (failure is not null || playback is null)
        {
            RevokeBrowserOwner();
            browserOwnerProbeStatus = failure;
            nextBrowserProbeAt = Environment.TickCount64 + BrowserProbeInterval;
            return;
        }

        // The caption and process come from this one native media row. Public captions check consistency.
        if (browserOwner is not { IsCurrent: true } owner || owner.ProcessId != playback.ProcessId ||
            owner.CreatedAt != playback.CreatedAt || owner.Generation != playback.Generation || owner.WindowHandle != playback.WindowHandle ||
            !string.Equals(owner.ImagePath, playback.ImagePath, StringComparison.OrdinalIgnoreCase))
        {
            RevokeBrowserOwner();
            browserOwner = new(playback.ProcessId, playback.CreatedAt, playback.WindowHandle, playback.ImagePath, playback.Generation);
            nextBrowserProbeAt = Environment.TickCount64 + BrowserProbeInterval;
        }

        browserOwner.Renew(expiresAt);
        browserPlayback = playback;
        browserOwnerProbeStatus = status;
    }

    private void ExpirePublicBrowserCheck()
    {
        browserProbeFoundListConflict = true;
        RejectBrowserProbe("PublicEdgeCheckTimedOut");
    }

    private void RejectBrowserProbe(string status)
    {
        browserProbeAttempt = null;
        browserProbeEvidence = null;
        RevokeBrowserOwner();
        browserOwnerProbeStatus = status;
    }

    private static BrowserPublicSnapshot ReadPublicBrowserSnapshot(SessionManager publicManager, MediaSession handle,
        string source, bool readPlayback)
    {
        try
        {
            var list = ReadBrowserPublicList(publicManager, handle, source);
            if (!readPlayback || list != BrowserPublicList.Unique)
                return new(list);

            PlaybackSample? playback = TryReadPlayback(handle, out var selectedPlayback) ? selectedPlayback : null;
            if (playback?.State != PlayState.Playing)
                return new(list, playback);

            var current = publicManager.GetCurrentSession();
            if (current is null)
                return new(list, playback, CurrentPlaybackConflict: false);

            var currentSource = ReadSource(current);
            if (currentSource.Length == 0)
                return new(list, playback);

            bool sameSource = MediaSelection.SourceEquals(currentSource, source);
            if (!sameSource || Equals(current, handle))
                return new(list, playback, sameSource, false);
            if (!TryReadPlayback(current, out var currentPlayback))
                return new(list, playback);
            return new(list, playback, currentPlayback.State == PlayState.Playing, currentPlayback.State != PlayState.Playing);
        }
        catch (Exception error) { return new(BrowserPublicList.Unknown, Error: error); }
    }

    private static BrowserPublicList ReadBrowserPublicList(SessionManager publicManager, MediaSession handle, string source)
    {
        // Use the complete system list, including paused sessions and
        // sessions outside any verification filter.
        bool foundHandle = false;
        bool foundMatchingSource = false;
        bool allSourcesKnown = true;
        foreach (var available in publicManager.GetSessions().ToHashSet())
        {
            bool isSelectedHandle = Equals(available, handle);
            foundHandle |= isSelectedHandle;
            var availableSource = ReadSource(available);
            allSourcesKnown &= availableSource.Length != 0;
            if (!MediaSelection.SourceEquals(availableSource, source))
                continue;
            if (!isSelectedHandle)
                return BrowserPublicList.Conflicting;

            foundMatchingSource = true;
        }

        if (!foundHandle || allSourcesKnown && !foundMatchingSource)
            return BrowserPublicList.Conflicting;
        return allSourcesKnown ? BrowserPublicList.Unique : BrowserPublicList.Unknown;
    }

    private void InvalidateBrowserOwner()
    {
        // Leave the native slot occupied until its synchronous call returns.
        browserProbeAttempt = null;
        browserProbeEvidence = null;
        browserPublicGeneration++;
        RevokeBrowserOwner();
        browserOwnerProbeStatus = null;
        nextBrowserProbeAt = 0;
    }

    private void RevokeBrowserOwner()
    {
        browserOwner?.Revoke();
        browserOwner = null;
        browserPlayback = null;
    }

    private sealed record BrowserProbeAttempt(Task<BrowserProbeResult> Read, long StartedAt);
    private readonly record struct BrowserProbeResult(EdgeNowPlaying? Playback, string Status);
    private sealed record BrowserProbeEvidence(BrowserProbeResult Result, long StartedAt);
    private sealed record BrowserCurrentProjection(Session Session, MediaSession ListedHandle, MediaSession CurrentHandle);
    private sealed record BrowserPublicCheck(Session Session, MediaSession Handle, long Generation, long StartedAt,
        bool VerifyOwner, bool RecheckCurrent, BrowserProbeEvidence? Evidence, MediaSession? ProjectedCurrentHandle);
    private readonly record struct BrowserPublicSnapshot(BrowserPublicList List, PlaybackSample? Playback = null, bool Current = false,
        bool? CurrentPlaybackConflict = null, Exception? Error = null);
    private enum BrowserPublicList { Unknown, Unique, Conflicting }

    private sealed class BrowserProbeSlot
    {
        private readonly WindowsNowPlayingEdge probe = new();
        private Task<BrowserProbeResult>? read;

        public bool IsAvailable => read is not { IsCompleted: false };

        public Task<BrowserProbeResult> Start(string source, CancellationToken token) =>
            read = Task.Run(() => Read(source), token);

        private BrowserProbeResult Read(string source)
        {
            try { return new(probe.Read(source), probe.LastProbeStatus); }
            catch (Exception error)
            {
                Debug.WriteLine(error);
                return new(null, "NowPlayingProbeFailed");
            }
        }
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

        if (transition.Expire(observedAt, generation) is not null)
        {
            StopTransitionTimer();
            PublishSelection(observedAt);
        }
        else
            ScheduleTransition(generation);
    }

    private void SchedulePauseHandoff()
    {
        if (pauseHandoffTimer is not null)
            return;

        var remaining = transition.PauseTailRemaining(Stopwatch.GetTimestamp());
        var due = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(remaining.TotalMilliseconds)));
        Timer? handoff = null;
        handoff = new Timer(_ => PostTimed(observedAt =>
        {
            if (!ReferenceEquals(pauseHandoffTimer, handoff))
                return;

            StopPauseHandoffTimer();
            PublishSelection(observedAt);
        }), null, due, Timeout.InfiniteTimeSpan);
        pauseHandoffTimer = handoff;
    }

    private void StopPauseHandoffTimer()
    {
        pauseHandoffTimer?.Dispose();
        pauseHandoffTimer = null;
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
        // A callback captured before removal can arrive after the same wrapper has been reattached.
        var playback = session.PlaybackHandler;
        var metadata = session.MetadataHandler;
        session.PlaybackHandler = null;
        session.MetadataHandler = null;
        if (playback is not null)
            IgnoreWinRtFailure(() => session.Handle.PlaybackInfoChanged -= playback);
        if (metadata is not null)
            IgnoreWinRtFailure(() => session.Handle.MediaPropertiesChanged -= metadata);
        StopSessionRecovery(session);
        session.SessionRecoveryDelay = InitialConnectionRetryDelay;
        ResetPlaybackRetry(session);
        CancelMetadata(session);
        TrimDetachedMetadataCancellations();
        StopMetadataRetry(session);
        StopMetadataDisplayExpiry(session);
        session.MetadataReadsLifetime?.Cancel();
        session.MetadataReadsLifetime?.Dispose();
        session.MetadataReadsLifetime = null;
        session.MetadataReads.Clear();
        session.MetadataRefreshPending = false;
        session.MetadataReadFailed = false;
    }

    private void CancelMetadata(Session session)
    {
        var pending = session.Pending;
        session.Pending = null;
        if (pending is null || pending.IsCompleted)
            return;

        // The same native handle can reappear under a new logical session while its earlier Cancel is still running.
        deferredMetadataCancellations.Add((session.Handle, pending));
        StartDeferredMetadataCancellations();
    }

    private void TrimDetachedMetadataCancellations()
    {
        deferredMetadataCancellations.RemoveAll(static entry => entry.Read.IsCompleted);
        int detachedCount = deferredMetadataCancellations.Count(entry => !sessions.ContainsKey(entry.Handle));
        for (int index = 0; detachedCount > MaximumDetachedMetadataCancellations;)
        {
            if (sessions.ContainsKey(deferredMetadataCancellations[index].Handle))
            {
                index++;
                continue;
            }

            // Retain the most recent detached requests when a provider blocks all cancellation workers.
            deferredMetadataCancellations.RemoveAt(index);
            detachedCount--;
        }
    }

    private void StartDeferredMetadataCancellations()
    {
        deferredMetadataCancellations.RemoveAll(static entry => entry.Read.IsCompleted);
        StartDeferredMetadataCancellations(registered: true);
        StartDeferredMetadataCancellations(registered: false);
    }

    private void StartDeferredMetadataCancellations(bool registered)
    {
        for (int index = 0; index < deferredMetadataCancellations.Count &&
            metadataCancellationsInProgress.Count < MaximumMetadataCancellations;)
        {
            var (handle, pending) = deferredMetadataCancellations[index];
            if (sessions.ContainsKey(handle) != registered || !metadataCancellationsInProgress.Add(handle))
            {
                index++;
                continue;
            }

            deferredMetadataCancellations.RemoveAt(index);
            _ = CancelMetadataAsync(handle, pending);
        }
    }

    private async Task CancelMetadataAsync(MediaSession handle, MetadataRead pending)
    {
        try { await CancelOperation(pending.Operation).ConfigureAwait(false); }
        finally
        {
            Post(() =>
            {
                metadataCancellationsInProgress.Remove(handle);
                StartDeferredMetadataCancellations();
            });
        }
    }

    // A WinRT cancellation can block in the provider.
    private static Task CancelOperation<T>(IAsyncOperation<T> pending) => Task.Run(() => IgnoreWinRtFailure(pending.Cancel));

    private readonly record struct PlaybackSample(PlayState State, bool MediaOpened = false);

    private static bool TryReadPlayback(MediaSession session, out PlaybackSample sample)
    {
        try
        {
            sample = session.GetPlaybackInfo()?.PlaybackStatus switch
            {
                PlaybackStatus.Playing => new(PlayState.Playing),
                PlaybackStatus.Paused => new(PlayState.Paused),
                PlaybackStatus.Stopped => new(PlayState.Stopped),
                PlaybackStatus.Changing => new(PlayState.Changing),
                PlaybackStatus.Closed => new(PlayState.Closed),
                // Opened does not mean playing or changing, but it can be part of a short track change.
                PlaybackStatus.Opened => new(PlayState.None, MediaOpened: true),
                _ => new(PlayState.None)
            };
            return true;
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            sample = default;
            return false;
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

    private static void IgnoreWinRtFailure(Action action) => TryWinRtAction(action);

    private static bool TryWinRtAction(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            return false;
        }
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

    private sealed class SessionManagerReadException(Exception inner) : Exception("Could not read the media session manager.", inner);

    private sealed class MetadataRead(IAsyncOperation<GlobalSystemMediaTransportControlsSessionMediaProperties> operation)
    {
        public IAsyncOperation<GlobalSystemMediaTransportControlsSessionMediaProperties> Operation { get; } = operation;
        public Task? Response { get; set; }
        public bool IsCompleted => Response?.IsCompleted == true;
    }

    private sealed class Session(MediaSession handle, long id, string source)
    {
        public MediaSession Handle { get; set; } = handle;
        public long Id { get; } = id;
        public string Source { get; set; } = source;
        public TypedEventHandler<MediaSession, PlaybackInfoChangedEventArgs>? PlaybackHandler { get; set; }
        public TypedEventHandler<MediaSession, MediaPropertiesChangedEventArgs>? MetadataHandler { get; set; }
        public bool PlaybackSubscribed => PlaybackHandler is not null;
        public bool MetadataSubscribed => MetadataHandler is not null;
        public Timer? SessionRecoveryTimer { get; set; }
        public int SessionRecoveryDelay { get; set; } = InitialConnectionRetryDelay;
        public PlayState State { get; set; }
        public bool MediaOpened { get; set; }
        public long? PlaybackFailureSince { get; set; }
        public Timer? PlaybackRetryTimer { get; set; }
        public int PlaybackRetryDelay { get; set; } = InitialPlaybackRetryDelay;
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public (string Title, string Artist) LastCaption { get; set; } = ("", "");
        public MetadataRead? Pending { get; set; }
        public bool NeedsMetadataOnReopen { get; set; }
        public long? MetadataPendingSince { get; set; }
        public bool IsPollingMetadata { get; set; }
        public bool MetadataBlocksBrowserOwnership => MetadataPendingSince is not null && (!IsPollingMetadata || MetadataReadFailed);
        public Timer? MetadataDisplayTimer { get; set; }
        public Timer? MetadataRetryTimer { get; set; }
        public int MetadataRetryDelay { get; set; } = InitialMetadataRetryDelay;
        public List<MetadataRead> MetadataReads { get; } = [];
        public CancellationTokenSource? MetadataReadsLifetime { get; set; }
        public bool MetadataRefreshPending { get; set; }
        public bool MetadataReadFailed { get; set; }
        public MetadataGeneration Generation;
        public CaptionTrackIdentity CaptionIdentity;

        public MediaCandidate Candidate => new(Id, Source, State, Title.Length != 0, MediaOpened);
    }
}
