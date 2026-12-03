using System.Collections.Concurrent;
using System.Diagnostics;
using Rifflo.Media;
using Windows.Foundation;
using Properties = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

internal static class SessionRecoveryChecks
{
    internal static async Task RecoverSubscriptionWithoutSessionChange(bool missedPlayback)
    {
        var session = new Session("Original track");
        int registrationAvailable = 0;
        void Register()
        {
            if (Volatile.Read(ref registrationAvailable) == 0)
                throw new InvalidOperationException("Registration unavailable");
        }

        if (missedPlayback)
            session.BeforeSubscribePlayback = Register;
        else
            session.BeforeSubscribeMetadata = Register;

        await using var fixture = new Fixture(session);
        await fixture.Start();
        await fixture.WaitFor(state => state.Title == "Original track" && state.IsPlaying);
        Require(session.SubscriptionCount == 1, "The first attempt should attach only the healthy callback.");

        if (missedPlayback)
            session.Status = PlaybackStatus.Paused;
        else
            session.SetMetadata(Operation<Properties>.Ready(new("Missed track")));
        Volatile.Write(ref registrationAvailable, 1);

        if (missedPlayback)
            await fixture.WaitFor(state => state is { State: PlayState.Paused, IsTransition: false });
        else
            await fixture.WaitFor(state => state.Title == "Missed track");
        Require(session.SubscriptionCount == 2, "Recovery should restore one callback without duplicating the healthy one.");
    }

    internal static async Task RecoverSourceWithoutSessionChange()
    {
        var session = new Session("Original track", "Recovered.Player") { FailSourceRead = true };
        await using var fixture = new Fixture(session);
        await fixture.Start();
        await fixture.WaitFor(state => state is { Title: "Original track", Source: "", AudioEligible: false });
        long sessionId = fixture.State.SessionId;
        Require(!fixture.Monitor.Sources.Contains("Recovered.Player"), "An unavailable app ID should not appear in the source list.");

        session.FailSourceRead = false;
        await fixture.WaitFor(state => state is { Source: "Recovered.Player", AudioEligible: true });
        Require(fixture.State.SessionId == sessionId && fixture.Monitor.Sources.Contains("Recovered.Player"),
            "Recover the same session's source and make it available for selection without a provider notification.");
    }

    internal static async Task PollPlaybackWhileSubscriptionUnavailable()
    {
        var session = new Session("Original track");
        int registrationAvailable = 0;
        session.BeforeSubscribePlayback = () =>
        {
            if (Volatile.Read(ref registrationAvailable) == 0)
                throw new InvalidOperationException("Playback notifications unavailable");
        };

        await using var fixture = new Fixture(session);
        await fixture.Start();
        await fixture.WaitFor(state => state.IsPlaying && state.AudioEligible);

        session.Status = PlaybackStatus.Paused;
        await fixture.WaitFor(state => state is { State: PlayState.Paused, IsTransition: false, AudioEligible: false });
        Require(session.SubscriptionCount == 1, "The pause must be observed while the playback subscription is still unavailable.");

        session.Status = PlaybackStatus.Playing;
        await fixture.WaitFor(state => state.IsPlaying && state.AudioEligible);

        session.Status = PlaybackStatus.Paused;
        Volatile.Write(ref registrationAvailable, 1);
        await fixture.WaitFor(state => state is { State: PlayState.Paused, IsTransition: false, AudioEligible: false });
        Require(session.SubscriptionCount == 2, "The retry must restore playback notifications once registration succeeds.");

        session.Status = PlaybackStatus.Playing;
        session.NotifyPlayback();
        await fixture.WaitFor(state => state.IsPlaying && state.AudioEligible);
    }

    internal static async Task PollMetadataWhileSubscriptionUnavailable()
    {
        var session = new Session("Original track");
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int registrationAvailable = 0;
        int attempts = 0;
        session.BeforeSubscribeMetadata = () =>
        {
            if (Volatile.Read(ref registrationAvailable) != 0)
                return;

            if (Interlocked.Increment(ref attempts) == 3)
                retried.TrySetResult();
            throw new InvalidOperationException("Media properties notifications unavailable");
        };

        await using var fixture = new Fixture(session);
        await fixture.Start();
        await fixture.WaitFor(state => state.IsPlaying && state.Title == "Original track");

        var pending = new Operation<Properties>();
        session.SetMetadata(pending);
        await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await retried.Task.WaitAsync(TimeSpan.FromSeconds(3));
        pending.Complete(new("Missed track"));
        await fixture.WaitFor(state => state.IsPlaying && state.Title == "Missed track");
        Require(pending.CancelCalls == 0 && session.SubscriptionCount == 1,
            "A retry must not supersede its in-flight read while properties registration remains unavailable.");

        session.SetMetadata(Operation<Properties>.Ready(new("Recovered track")));
        Volatile.Write(ref registrationAvailable, 1);
        await fixture.WaitFor(state => state.Title == "Recovered track");
        Require(session.SubscriptionCount == 2, "The retry must restore properties notifications once registration succeeds.");

        session.ChangeMetadata(Operation<Properties>.Ready(new("Notified track")));
        await fixture.WaitFor(state => state.Title == "Notified track");
    }

    internal static async Task RemovedSessionStopsRecovery()
    {
        var removed = new Session("Original track", "Removed.Player");
        int attempts = 0;
        removed.BeforeSubscribePlayback = () =>
        {
            Interlocked.Increment(ref attempts);
            throw new InvalidOperationException("Registration unavailable");
        };

        await using var fixture = new Fixture(removed);
        await fixture.Start();
        await fixture.WaitFor(state => state.IsPlaying && state.Title == "Original track");

        fixture.SessionManager.GetSessionList = () => [];
        fixture.SessionManager.NotifySessions();
        await fixture.WaitFor(state => state is { SessionId: 0, State: PlayState.None, Title: "", AudioEligible: false });
        int attemptsAtRemoval = Volatile.Read(ref attempts);
        await Task.Delay(700);
        Require(attempts == attemptsAtRemoval && removed.SubscriptionCount == 0 && fixture.Monitor.Sources.Count == 0,
            "A removed session should release its callback and stop registration retries.");

        var replacement = new Session("Replacement track", "Replacement.Player");
        fixture.SessionManager.Current = replacement;
        fixture.SessionManager.GetSessionList = () => [replacement];
        fixture.SessionManager.NotifySessions();
        await fixture.WaitFor(state => state.Title == "Replacement track");
    }

    internal static async Task IgnoreCallbacksFromPreviousAttachment()
    {
        var session = new Session("First attachment");
        await using var fixture = new Fixture(session);
        await fixture.Start();
        await fixture.WaitFor(state => state is { IsPlaying: true, Title: "First attachment" });
        var oldPlayback = session.CapturePlaybackEvent();
        var oldMetadata = session.CaptureMetadataEvent();

        fixture.SessionManager.GetSessionList = () => [];
        fixture.SessionManager.NotifySessions();
        await fixture.WaitFor(state => state.SessionId == 0);
        session.SetMetadata(Operation<Properties>.Ready(new("Second attachment")));
        fixture.SessionManager.GetSessionList = () => [session];
        fixture.SessionManager.NotifySessions();
        await fixture.WaitFor(state => state is { IsPlaying: true, Title: "Second attachment" });

        int playbackReads = 0, metadataReads = 0;
        session.ReadPlayback = () =>
        {
            Interlocked.Increment(ref playbackReads);
            return new(PlaybackStatus.Playing);
        };
        session.BeforeReadMetadata = () => Interlocked.Increment(ref metadataReads);
        var current = new Operation<Properties>();
        try
        {
            session.ChangeMetadata(current);
            await current.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            oldPlayback();
            oldMetadata();
            var callbacksProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.SessionManager.GetCurrent = () =>
            {
                callbacksProcessed.TrySetResult();
                return session;
            };
            fixture.SessionManager.ChangeCurrent(session);
            await callbacksProcessed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Require(playbackReads == 0 && metadataReads == 1 && current.CancelCalls == 0,
                "Previous attachments cannot read playback again or supersede the valid properties request.");

            current.Complete(new("Current track"));
            await fixture.WaitFor(state => state is { IsPlaying: true, Title: "Current track" });
            session.NotifyPlayback();
            await fixture.WaitFor(_ => Volatile.Read(ref playbackReads) == 1);
        }
        finally { current.TryComplete(new("Obsolete track")); }
    }

    internal static async Task ProjectCurrentAcrossClosedSessions()
    {
        var original = new Session("Original track", "Original.Player");
        var open = new Session("Open track", "Next.Player");
        var closed = new Session("Closed track", "Next.Player") { Status = PlaybackStatus.Closed };
        var projected = new Session("Projected track", "Next.Player");
        await using var fixture = new Fixture(original, open, closed);
        await fixture.Start();
        await fixture.WaitFor(state => state is { Title: "Original track", State: PlayState.Playing });

        fixture.SessionManager.ChangeCurrent(projected);
        await fixture.WaitFor(state => state is { Title: "Open track", State: PlayState.Playing });

        fixture.SessionManager.ChangeCurrent(original);
        await fixture.WaitFor(state => state.Title == "Original track");
        projected.Status = PlaybackStatus.Closed;
        fixture.SessionManager.ChangeCurrent(projected);
        original.ChangeMetadata(Operation<Properties>.Ready(new("After closed current")));
        await fixture.WaitFor(state => state.Title == "After closed current");

        projected.Status = PlaybackStatus.Playing;
        closed.Status = PlaybackStatus.Playing;
        closed.NotifyPlayback();
        fixture.SessionManager.ChangeCurrent(projected);
        original.ChangeMetadata(Operation<Properties>.Ready(new("After ambiguous current")));
        await fixture.WaitFor(state => state.Title == "After ambiguous current");

        closed.Status = PlaybackStatus.Closed;
        closed.NotifyPlayback();
        await fixture.WaitFor(state => state is { Title: "Open track", State: PlayState.Playing });
    }

    internal static async Task ReopenWithFreshMetadata()
    {
        var session = new Session("Previous track");
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRead = new Operation<Properties> { OnCancel = () => canceled.TrySetResult() };
        await using var fixture = new Fixture(session);
        await fixture.Start();
        await fixture.WaitFor(state => state.IsPlaying && state.Title == "Previous track");

        session.ChangeMetadata(oldRead);
        await oldRead.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.Status = PlaybackStatus.Closed;
        session.NotifyPlayback();
        await fixture.WaitFor(state => state.State == PlayState.None);
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var closedRead = new Operation<Properties>();
        var processedWhileClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.SessionManager.GetCurrent = () =>
        {
            processedWhileClosed.TrySetResult();
            return session;
        };
        session.ChangeMetadata(closedRead);
        fixture.SessionManager.ChangeCurrent(session);
        await processedWhileClosed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Require(!closedRead.Started.Task.IsCompleted, "A closed registration must not query its media properties.");

        int publishedPreviousTrack = 0;
        fixture.Monitor.Changed += state =>
        {
            if (state.IsPlaying && state.Title == "Previous track")
                Interlocked.Exchange(ref publishedPreviousTrack, 1);
        };
        var currentRead = new Operation<Properties>();
        session.SetMetadata(currentRead);
        session.Status = PlaybackStatus.Playing;
        session.NotifyPlayback();
        await currentRead.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        currentRead.Complete(new("Current track"));
        await fixture.WaitFor(state => state.IsPlaying && state.Title == "Current track");

        oldRead.Complete(new("Obsolete track"));
        await Task.Delay(100);
        Require(Volatile.Read(ref publishedPreviousTrack) == 0 && !fixture.ObservedObsoleteTrack && fixture.State.Title == "Current track",
            "The reopened registration must use only its current metadata, including after the retiring read returns.");
    }

    internal static async Task KeepClosedSessionOutOfAudioCompetition()
    {
        var playing = new Session("Playing track");
        var closed = new Session("Closed track") { Status = PlaybackStatus.Closed };
        await using var fixture = new Fixture(playing, closed);
        await fixture.Start();
        await fixture.WaitFor(state => state is { IsPlaying: true, AudioEligible: true });

        int reads = 0;
        int reopened = 0;
        closed.ReadPlayback = () =>
        {
            Interlocked.Increment(ref reads);
            if (Volatile.Read(ref reopened) == 0)
                throw new InvalidOperationException("Closed playback temporarily unavailable");
            return new(PlaybackStatus.Playing);
        };
        var updates = new ConcurrentQueue<TrackState>();
        fixture.Monitor.Changed += updates.Enqueue;
        closed.NotifyPlayback();
        await fixture.WaitFor(_ => Volatile.Read(ref reads) >= 3);
        playing.ChangeMetadata(Operation<Properties>.Ready(new("Still playing")));
        await fixture.WaitFor(state => state.Title == "Still playing");
        Require(fixture.State.AudioEligible && updates.All(state => state.AudioEligible),
            "A known closed registration must stay out of audio competition while its provider cannot read playback.");

        closed.SetMetadata(Operation<Properties>.Ready(new("Reopened track")));
        Volatile.Write(ref reopened, 1);
        await fixture.WaitFor(state => state is { Title: "Still playing", IsPlaying: true, AudioEligible: false });
        fixture.SessionManager.ChangeCurrent(closed);
        await fixture.WaitFor(state => state is { Title: "Reopened track", IsPlaying: true, AudioEligible: false });
    }

    internal static async Task ClearInvalidatedPausedCaption(bool waitForDeadline)
    {
        var player = new Session("") { InitialMetadata = Operation<Properties>.Ready(new("Original track", "Original artist")) };
        var pending = new Operation<Properties>();
        await using var fixture = new Fixture(player);
        try
        {
            await fixture.Start();
            await fixture.WaitFor(state => state is { IsPlaying: true, Title: "Original track" });
            player.Status = PlaybackStatus.Paused;
            player.NotifyPlayback();
            await fixture.WaitFor(state => state is { State: PlayState.Paused, IsTransition: false, Title: "Original track" });
            long pausedAt = fixture.State.ObservedAt;

            player.ChangeMetadata(waitForDeadline ? pending : Operation<Properties>.Ready(new("")));
            if (waitForDeadline)
            {
                await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Require(fixture.State.Title == "Original track", "Keep the title within the normal properties display deadline.");
            }
            await fixture.WaitFor(state => state is { State: PlayState.Paused, HasCurrentTitle: false, AudioEligible: false });
            if (waitForDeadline)
                Require(!fixture.State.HasTitle && fixture.State.Artist.Length == 0, "The pending read's deadline also clears the finished desktop tail.");

            player.ChangeMetadata(Operation<Properties>.Ready(new("Current track", "Current artist")));
            await fixture.WaitFor(state => state is { State: PlayState.Paused, HasCurrentTitle: true, Title: "Current track", Artist: "Current artist" });
            Require(fixture.State.ObservedAt == pausedAt, "Changing a paused caption must preserve the first pause timestamp.");
        }
        finally { pending.TryComplete(new("Obsolete track")); }
    }

    internal static async Task PreserveDesktopTailWhenPauseClearsTitle()
    {
        var player = new Session("") { InitialMetadata = Operation<Properties>.Ready(new("Original track", "Original artist")) };
        await using var fixture = new Fixture(player);
        await fixture.Start();
        await fixture.WaitFor(state => state is { IsPlaying: true, HasCurrentTitle: true });

        player.Status = PlaybackStatus.Paused;
        player.NotifyPlayback();
        player.ChangeMetadata(Operation<Properties>.Ready(new("")));
        await fixture.WaitFor(state => state is { State: PlayState.Paused, IsTransition: false, AudioEligible: false });
        var paused = fixture.State;
        Require(paused is { Title: "Original track", Artist: "Original artist", HasCurrentTitle: false, IsPauseTailCaption: true },
            "After confirmation, only the desktop can use the previously visible caption for its pause tail.");

        await fixture.WaitFor(state => !state.HasTitle);
        Require(fixture.State is { State: PlayState.Paused, IsPauseTailCaption: false } && fixture.State.ObservedAt == paused.ObservedAt &&
            Stopwatch.GetElapsedTime(paused.ObservedAt) >= TrackState.PauseTailDuration,
            "The same pause clears its remaining desktop caption at the original deadline without another provider event.");
    }

    internal static async Task ReplaceWrapperAcrossClosedSessions()
    {
        var original = new Session("Original track");
        var closed = new Session("Closed track") { Status = PlaybackStatus.Closed };
        var pending = new Operation<Properties>();
        var replacement = new Session("") { InitialMetadata = pending };
        await using var fixture = new Fixture(original, closed);
        await fixture.Start();
        await fixture.WaitFor(state => state is { IsPlaying: true, Title: "Original track" });
        var originalId = fixture.State.SessionId;

        try
        {
            var replacementProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int currentReads = 0;
            fixture.SessionManager.GetCurrent = () =>
            {
                if (++currentReads == 2)
                    replacementProcessed.TrySetResult();
                return replacement;
            };
            fixture.SessionManager.GetSessionList = () => [replacement];
            fixture.SessionManager.NotifySessions();
            fixture.SessionManager.ChangeCurrent(replacement);
            await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await replacementProcessed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Require(fixture.State is { IsPlaying: true, Title: "Original track", AudioEligible: true } &&
                fixture.State.SessionId == originalId,
                "A replacement for the sole open registration should keep its session and current caption while reading metadata.");

            pending.Complete(new("New track"));
            await fixture.WaitFor(state => state is { IsPlaying: true, Title: "New track" });
            Require(fixture.State.SessionId == originalId, "The next track should still belong to the same session.");
        }
        finally { pending.TryComplete(new("New track")); }
    }

    internal static async Task ReplaceWrapperAfterUnannouncedReopen()
    {
        var original = new Session("Original track");
        var closed = new Session("Closed track") { Status = PlaybackStatus.Closed };
        var pending = new Operation<Properties>();
        var replacement = new Session("") { InitialMetadata = pending };
        await using var fixture = new Fixture(original, closed);
        await fixture.Start();
        await fixture.WaitFor(state => state is { IsPlaying: true, Title: "Original track" });
        var originalId = fixture.State.SessionId;

        try
        {
            // The list notification arrives before any playback notification for the reopened wrapper.
            closed.Status = PlaybackStatus.Playing;
            fixture.SessionManager.Current = replacement;
            fixture.SessionManager.GetSessionList = () => [replacement];
            fixture.SessionManager.NotifySessions();
            await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            pending.Complete(new("Reopened track"));
            await fixture.WaitFor(state => state is { IsPlaying: true, Title: "Reopened track" });
            Require(fixture.State.SessionId != originalId,
                "Both old same-source handles now report Playing, so the replacement cannot reuse the first identity.");
        }
        finally { pending.TryComplete(new("Reopened track")); }
    }

    internal static async Task ReclassifyUnidentifiedEdgeCompetitor()
    {
        const string edge = "MSEdge";
        var selected = new Session("Selected Edge track", edge);
        var other = new Session("Competing Edge track", edge) { FailSourceRead = true };
        await using var fixture = new Fixture(selected, other);
        await fixture.Start();
        await fixture.WaitFor(state => state is { Title: "Selected Edge track", Source: edge });

        var activeCompetition = fixture.State.AudioCompetition;
        Require(activeCompetition.Sources.Count == 0 && activeCompetition.HasUnidentifiedSource &&
            !activeCompetition.Equals(AudioCompetition.Empty),
            "A playing second session whose app ID is unavailable must participate in audio ownership checks.");

        other.Status = PlaybackStatus.Paused;
        other.NotifyPlayback();
        await fixture.WaitFor(state => state.AudioCompetition.Equals(AudioCompetition.Empty));
        other.Status = PlaybackStatus.Playing;
        other.NotifyPlayback();
        await fixture.WaitFor(state => state.AudioCompetition.Equals(activeCompetition));

        other.FailSourceRead = false;
        await fixture.WaitFor(state => state is { Source: edge, AudioEligible: false, BrowserOwnerProbeStatus: "MultiplePublicEdgeSessions" });
        Require(fixture.State.AudioCompetition.Equals(AudioCompetition.Empty),
            "Recovery should replace the anonymous competitor with the explicit same-source restriction.");
    }

    internal static async Task HoldCaptionThroughOpenedSample()
    {
        var original = new Session("Original track");
        await using (var fixture = new Fixture(original))
        {
            await fixture.Start();
            await fixture.WaitFor(state => state.IsPlaying);
            var sessionId = fixture.State.SessionId;
            var observed = new ConcurrentQueue<TrackState>();
            fixture.Monitor.Changed += observed.Enqueue;
            int samples = 0;
            original.ReadPlayback = () => new(++samples switch
            {
                1 => PlaybackStatus.Stopped,
                2 => PlaybackStatus.Opened,
                _ => PlaybackStatus.Playing
            });

            original.NotifyPlayback();
            original.NotifyPlayback();
            original.NotifyPlayback();
            await fixture.WaitFor(_ => observed.Count >= 3);
            var shortChange = observed.ToArray();
            Require(shortChange.Length == 3 && shortChange[0] is { State: PlayState.Stopped, IsTransition: true } &&
                shortChange[1] is { State: PlayState.None, IsTransition: true } && shortChange[2].IsPlaying &&
                shortChange.All(state => state.SessionId == sessionId && state.Title == "Original track" && state.AudioEligible) &&
                shortChange[0].ObservedAt == shortChange[1].ObservedAt,
                "Stopped then Opened must not clear the caption, displace the session or extend the transition before Playing returns.");

            original.Status = PlaybackStatus.Opened;
            original.ReadPlayback = null;
            original.NotifyPlayback();
            await fixture.WaitFor(state => state is { State: PlayState.None, IsTransition: false, Title: "", AudioEligible: false });
            var opening = observed.ElementAt(3);
            Require(opening is { State: PlayState.None, IsTransition: true, Title: "Original track" } &&
                Stopwatch.GetElapsedTime(opening.ObservedAt, fixture.State.ObservedAt) >= TimeSpan.FromMilliseconds(TrackState.TransitionMilliseconds),
                "A persistent Opened state clears the caption and audio at the usual deadline.");
        }

        var idle = new Session("Title before playback") { Status = PlaybackStatus.Opened };
        await using var idleFixture = new Fixture(idle);
        var idleUpdates = new ConcurrentQueue<TrackState>();
        idleFixture.Monitor.Changed += idleUpdates.Enqueue;
        await idleFixture.Start();
        await idleFixture.WaitFor(state => state.SessionId != 0);
        Require(idleFixture.State is { State: PlayState.None, IsTransition: false, Title: "", AudioEligible: false } &&
            idleUpdates.All(state => !state.IsTransition && !state.HasTitle && !state.AudioEligible),
            "An idle, newly observed Opened session is not a transition even if metadata supplies a title.");
        idle.Status = PlaybackStatus.Playing;
        idle.NotifyPlayback();
        await idleFixture.WaitFor(state => state.IsPlaying && state.Title == "Title before playback");
    }

    internal static async Task ReplaceOpenedWrapperDuringTransition()
    {
        foreach (bool ambiguous in new[] { false, true })
        {
            var original = new Session("Original track");
            var competitor = new Session("Ambiguous registration") { Status = PlaybackStatus.Paused };
            var pending = new Operation<Properties>();
            var replacement = new Session("") { Status = PlaybackStatus.Opened, InitialMetadata = pending };
            await using var fixture = new Fixture(original, ambiguous ? [competitor] : []);
            await fixture.Start();
            await fixture.WaitFor(state => state.IsPlaying && state.Title == "Original track");
            var originalId = fixture.State.SessionId;
            var observed = new ConcurrentQueue<TrackState>();
            fixture.Monitor.Changed += observed.Enqueue;

            int reads = 0;
            original.ReadPlayback = () =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    // Queue the wrapper replacement while the worker is sampling Opened, within the hold.
                    fixture.SessionManager.Current = replacement;
                    fixture.SessionManager.GetSessionList = () => [replacement];
                    fixture.SessionManager.NotifySessions();
                }
                return new(PlaybackStatus.Opened);
            };

            try
            {
                original.NotifyPlayback();
                await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                replacement.Status = PlaybackStatus.Playing;
                replacement.NotifyPlayback();
                pending.Complete(new("Replacement track"));
                await fixture.WaitFor(state => state.IsPlaying && state.Title == "Replacement track");

                var states = observed.ToArray();
                Require(states[0] is { State: PlayState.None, Title: "Original track", IsTransition: true },
                    "The sample from the old wrapper starts the usual timed hold.");
                Require(ambiguous
                    ? fixture.State.SessionId != originalId && states.Skip(1).All(state => state.Title != "Original track")
                    : fixture.State.SessionId == originalId && states.All(state => state.HasTitle && state.SessionId == originalId),
                    "The hold survives a unique wrapper replacement, but a second open same-source registration prevents reusing the previous identity.");
            }
            finally { pending.TryComplete(new("Replacement track")); }
        }
    }

    internal static async Task PreservePauseTailAcrossCurrentChanges()
    {
        var playing = new Session("Playing track", "Playing.Player");
        var paused = new Session("Paused track", "Paused.Player") { Status = PlaybackStatus.Paused };
        await using var fixture = new Fixture(playing, paused);
        await fixture.Start();
        await fixture.WaitFor(state => state.IsPlaying && state.Source == "Playing.Player");

        fixture.SessionManager.ChangeCurrent(paused);
        playing.Status = PlaybackStatus.Paused;
        playing.NotifyPlayback();
        await fixture.WaitFor(state => state.IsTransition && state.Source == "Playing.Player");
        var firstPausedAt = fixture.State.ObservedAt;
        await fixture.WaitFor(state => !state.IsTransition);
        Require(fixture.State is { Source: "Playing.Player", Title: "Playing track", State: PlayState.Paused, AudioEligible: false } &&
            fixture.State.ObservedAt == firstPausedAt, "Confirm the pause on the displayed source and keep its first timestamp.");

        fixture.Monitor.PreferredSource = "Paused.Player";
        var preferenceApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.SessionManager.GetCurrent = () =>
        {
            preferenceApplied.TrySetResult();
            return paused;
        };
        fixture.SessionManager.ChangeCurrent(paused);
        await preferenceApplied.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Require(fixture.State.Source == "Playing.Player", "Preferring an inactive source cannot cut the pause tail short.");

        await fixture.WaitFor(state => state is { Source: "Paused.Player", State: PlayState.Paused });
        var handoffElapsed = Stopwatch.GetElapsedTime(firstPausedAt, fixture.State.ObservedAt);
        Require(handoffElapsed >= TrackState.PauseTailDuration && handoffElapsed < TimeSpan.FromSeconds(3),
            "Restore the normal selection after the original pause tail without starting a second tail.");

        playing.Status = PlaybackStatus.Playing;
        playing.NotifyPlayback();
        await fixture.WaitFor(state => state.IsPlaying && state.Source == "Playing.Player");
        playing.Status = PlaybackStatus.Paused;
        playing.NotifyPlayback();
        await fixture.WaitFor(state => state is { Source: "Playing.Player", State: PlayState.Paused, IsTransition: false });

        var confirmedPauseAt = fixture.State.ObservedAt;
        paused.Status = PlaybackStatus.Playing;
        paused.NotifyPlayback();
        await fixture.WaitFor(state => state.IsPlaying && state.Source == "Paused.Player");
        Require(Stopwatch.GetElapsedTime(confirmedPauseAt, fixture.State.ObservedAt) < TrackState.PauseTailDuration,
            "A different titled player takes over before the old pause tail expires.");

        fixture.SessionManager.GetSessionList = () => [paused];
        fixture.SessionManager.NotifySessions();
        await fixture.WaitFor(_ => fixture.Monitor.Sources.SequenceEqual(["Paused.Player"]));
        paused.Status = PlaybackStatus.Paused;
        paused.NotifyPlayback();
        await fixture.WaitFor(state => state is { Source: "Paused.Player", State: PlayState.Paused, IsTransition: false });
        Require(fixture.State.Title == "Paused track", "A pause with no other candidates keeps the usual caption.");
    }

    internal static Task RecoveringSourcePreservesPause()
    {
        long began = Stopwatch.Frequency;
        long pausedAt = began + Stopwatch.Frequency / 10;
        long recoveredAt = pausedAt + Stopwatch.Frequency / 10;
        long expiredAt = pausedAt + Stopwatch.Frequency / 3;
        var playing = new TrackState("", "Original track", "", PlayState.Playing) { SessionId = 1 };
        var paused = playing with { State = PlayState.Paused };
        var recovered = paused with { Source = "Recovered.Player" };

        var playback = new PlaybackTransition();
        playback.Observe(playing, began);
        var beforeRecovery = playback.Observe(paused, pausedAt);
        Require(beforeRecovery.IsTransition, "The pause should start a playback transition.");
        var afterRecovery = playback.Observe(recovered, recoveredAt);
        Require(afterRecovery.IsTransition && afterRecovery.Source == recovered.Source && afterRecovery.ObservedAt == pausedAt,
            "Learning the app ID during a pause should preserve the transition and its deadline.");
        Require(playback.Expire(expiredAt) is { IsTransition: false, State: PlayState.Paused } confirmed &&
            confirmed.ObservedAt == pausedAt, "The confirmed pause should retain the original start of the overlay's pause tail.");

        playback = new();
        playback.Observe(playing, began);
        playback.Observe(paused, pausedAt);
        var alreadyPaused = playback.Expire(expiredAt)!;
        var lateRecovery = playback.Observe(recovered, expiredAt + Stopwatch.Frequency / 3);
        Require(lateRecovery.IsSameSession(alreadyPaused) && lateRecovery.ObservedAt == pausedAt,
            "Learning the app ID after a confirmed pause should preserve its running pause tail.");
        Require(!lateRecovery.IsSameSession(recovered with { SessionId = 2 }),
            "A new logical session with the same app ID should still replace the old one.");
        return Task.CompletedTask;
    }

    private static void Require(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }
}
