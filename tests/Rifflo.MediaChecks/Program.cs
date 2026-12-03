using System.Collections.Concurrent;
using System.Diagnostics;
using Rifflo.Media;
using Windows.Foundation;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Properties = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using PlaybackInfo = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackInfo;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

var tests = new (string Name, Func<Task> Check)[]
{
    ("A replacement wrapper can cancel metadata while the old wrapper is blocked", CheckReplacementMetadataCancellation),
    ("A detached wrapper's deferred metadata cancellation runs when its earlier cancellation returns", CheckDetachedMetadataCancellation),
    ("The same native wrapper serializes metadata cancellation after reattachment", MetadataCancellationChecks.SerializeAfterReattachment),
    ("Detached metadata cancellation backlog is bounded and yields to current registrations", MetadataCancellationChecks.BoundDetachedBacklog),
    ("Edge ownership revalidation reconnects after the public session list read fails", () => EdgeProbeChecks.ReconnectAfterPublicManagerReadFails(readSessions: true)),
    ("Edge ownership revalidation reconnects after the public current session read fails", () => EdgeProbeChecks.ReconnectAfterPublicManagerReadFails(readSessions: false)),
    ("Edge ownership checks playback on a separately projected current session", EdgeProbeChecks.VerifyProjectedPublicCurrentPlayback),
    ("An Edge playback notification can recover a reopened projected current wrapper", EdgeProbeChecks.RecoverProjectedCurrentOnPlaybackNotification),
    ("Rechecking a closed Edge projection cannot block another player or apply after switching", EdgeProbeChecks.SwitchWhileProjectedCurrentReadIsBlocked),
    ("The first Edge projection read cannot block player switching", () => EdgeProbeChecks.SwitchOrDisposeWhileFirstProjectionIsBlocked(dispose: false)),
    ("The first Edge projection read cannot block disposal", () => EdgeProbeChecks.SwitchOrDisposeWhileFirstProjectionIsBlocked(dispose: true)),
    ("An expired Edge projection is ignored and its read slot can recover", EdgeProbeChecks.RecoverFromExpiredFirstProjection),
    ("An abandoned Edge projection leaves capacity for a newer wrapper", EdgeProbeChecks.RecoverOwnershipWhileRetiredProjectionIsBlocked),
    ("Edge ownership revalidation recovers a failed playback read without a playback notification", EdgeProbeChecks.RecoverPlaybackReadWithoutNotification),
    ("An Edge list conflict can clear while a different app is current", EdgeProbeChecks.RecoverUniquePublicListWhenNotCurrent),
    ("A missing Edge wrapper blocks process fallback even with an unidentified session in the fresh list", EdgeProbeChecks.RejectMissingPublicWrapperInIncompleteList),
    ("A missing Edge wrapper blocks fallback while both private probe slots are busy", EdgeProbeChecks.RejectMissingPublicWrapperWhileBothPrivateSlotsBlocked),
    ("A blocked public Edge read revokes fallback and does not stall switching players", EdgeProbeChecks.SwitchWhilePublicAndPrivateReadsAreBlocked),
    ("A private Edge result waiting on a public read cannot block disposal", EdgeProbeChecks.DisposeWhilePrivateResultAwaitsPublicCheck),
    ("A session list change restores a missed playback subscription and state", () => CheckSessionSubscriptionRecovery(missedPlayback: true)),
    ("A session list change restores a missed properties subscription and caption", () => CheckSessionSubscriptionRecovery(missedPlayback: false)),
    ("An unchanged session list can recover a missed playback subscription", () => SessionRecoveryChecks.RecoverSubscriptionWithoutSessionChange(missedPlayback: true)),
    ("A player can pause and resume while playback notifications are unavailable", SessionRecoveryChecks.PollPlaybackWhileSubscriptionUnavailable),
    ("An unchanged session list can recover a missed properties subscription", () => SessionRecoveryChecks.RecoverSubscriptionWithoutSessionChange(missedPlayback: false)),
    ("A new track can be read while properties notifications are unavailable", SessionRecoveryChecks.PollMetadataWhileSubscriptionUnavailable),
    ("Periodic Edge metadata reads preserve a matching owner until the properties change", EdgeProbeChecks.KeepOwnerWhilePollingUnchangedMetadata),
    ("A media source ID can recover without another provider notification", SessionRecoveryChecks.RecoverSourceWithoutSessionChange),
    ("Automatic current selection distinguishes a closed registration from an open session", SessionRecoveryChecks.ProjectCurrentAcrossClosedSessions),
    ("A closed registration does not interrupt the only open session across wrapper replacement", SessionRecoveryChecks.ReplaceWrapperAcrossClosedSessions),
    ("A registration that reopened before its playback event makes wrapper replacement ambiguous", SessionRecoveryChecks.ReplaceWrapperAfterUnannouncedReopen),
    ("A reopened session reads fresh properties and ignores metadata from before closing", SessionRecoveryChecks.ReopenWithFreshMetadata),
    ("Temporary read failures do not resurrect a closed same-source registration", SessionRecoveryChecks.KeepClosedSessionOutOfAudioCompetition),
    ("Learning a media source ID preserves its ongoing pause", SessionRecoveryChecks.RecoveringSourcePreservesPause),
    ("An unnamed Edge competitor is reevaluated after pause or source recovery", SessionRecoveryChecks.ReclassifyUnidentifiedEdgeCompetitor),
    ("Removing a media session stops its recovery attempts", SessionRecoveryChecks.RemovedSessionStopsRecovery),
    ("A reattached media wrapper ignores callbacks captured before removal", SessionRecoveryChecks.IgnoreCallbacksFromPreviousAttachment),
    ("Playback retention expiry selects an already paused current session", CheckTransitionExpiryReselects),
    ("An Opened playback sample preserves only an existing short same-session transition", SessionRecoveryChecks.HoldCaptionThroughOpenedSample),
    ("Only a unique Opened registration can preserve a short transition across wrapper replacement", SessionRecoveryChecks.ReplaceOpenedWrapperDuringTransition),
    ("A different inactive player cannot truncate the original player's pause tail", SessionRecoveryChecks.PreservePauseTailAcrossCurrentChanges),
    ("A paused caption clears when the provider supplies no title", () => SessionRecoveryChecks.ClearInvalidatedPausedCaption(waitForDeadline: false)),
    ("A paused caption clears when a media properties read misses its display deadline", () => SessionRecoveryChecks.ClearInvalidatedPausedCaption(waitForDeadline: true)),
    ("A title cleared during the pause transition survives only for the desktop tail", SessionRecoveryChecks.PreserveDesktopTailWhenPauseClearsTitle),
    ("Metadata notifications share a read limit and recover the latest caption", () => CheckMetadataNotificationCapacity(MetadataNotificationEnd.Recover)),
    ("Deferred metadata notifications cannot restart a disconnected session", () => CheckMetadataNotificationCapacity(MetadataNotificationEnd.Disconnect)),
    ("Deferred metadata notifications cannot restart after disposal", () => CheckMetadataNotificationCapacity(MetadataNotificationEnd.Dispose)),
    ("A failed playback status read recovers without another Windows media event", CheckPlaybackReadRecovery),
    ("A prolonged playback status fault expires the old state and recovers", CheckPlaybackReadExpiry),
    ("Playback retries stop when the media session is replaced or the monitor is disposed", CheckPlaybackReadRemoval),
    ("A scheduled metadata retry stops on pause and restarts once playback resumes", CheckPausedMetadataRetry),
    ("Failed media properties reads recover without any new provider event", CheckMetadataRetry),
    ("A failed refresh keeps a current caption briefly and then expires it", CheckMetadataRetryDisplayDeadline),
    ("Automatic media properties retries cannot publish after session replacement or disposal", CheckMetadataRetryRemoval),
    ("Hung properties requests limit automatic retries until a request finishes", CheckMetadataRetryCapacity),
    ("Queued metadata events cannot supersede an expired display deadline", CheckQueuedMetadataDeadline),
    ("A previous display deadline cannot erase successfully recovered metadata", CheckRetiredMetadataDeadline),
    ("A blocked cancellation is followed by the retired read that still needs cancellation", CheckDeferredMetadataCancellation),
    ("Blocked metadata cancellation is bounded while each player can publish new titles", CheckMetadataCancellationLimit),
    ("A pending media manager request times out and a new manager can start", CheckPendingStartupRecovery),
    ("Hung media activations and their cancellations share a bounded retry budget", CheckStartupActivationLimit),
    ("Transient media manager startup errors recover without leaving old subscriptions", CheckStartupRecovery),
    ("A failed session-list notification clears the old selection and reconnects", CheckSessionListReadRecovery),
    ("A failed current-session notification still applies the new selection after reconnecting", CheckCurrentReadRecovery),
    ("Media manager requests that outlive startup count toward the reconnect limit", CheckReconnectActivationLimit),
    ("Repeated media startup errors back off and disposal cancels the wait", CheckStartupDisposal),
    ("Disposal abandons a pending media manager request without waiting for WinRT cancellation", CheckStartupRequestDisposal),
    ("Slow and late current metadata can recover, but obsolete results cannot overwrite it", CheckMetadata),
    ("Repeated pending metadata notifications cannot keep the previous title indefinitely", CheckContinuousPendingMetadata),
    ("Pending metadata for different sessions gets independent display deadlines", CheckIndependentMetadataDeadlines),
    ("A hung metadata read is canceled at a hard deadline without blocking media updates", CheckHardTimeout),
    ("Canceling superseded metadata does not stall new tracks or other players", CheckSupersededCancellation),
    ("Canceling pending metadata does not stall media monitor disposal", CheckDisposalCancellation),
    ("Playback and session events restore a missing AUMID on the same wrapper", CheckSourceRecovery),
    ("The first completed title can restore the session AUMID without a further event", CheckFirstTitleRecoversSource),
    ("A current-session change alone can restore a missing AUMID and select its wrapper", CheckCurrentChangeRecoversSource),
    ("Superseded metadata cannot read or publish a newly available AUMID", CheckObsoleteMetadataDoesNotRecoverSource),
    ("A recovered Edge identity is counted with other Edge sessions and gates audio", CheckEdgeSourceRecovery),
    ("A blocked Edge probe times out and a separate probe recovers ownership", EdgeProbeChecks.RecoverWithSpareSlot),
    ("Two blocked Edge probes share capacity across selections and release it only on return", EdgeProbeChecks.BoundCallsAcrossSelections),
    ("A slow Edge probe can warm its slot without publishing expired ownership", EdgeProbeChecks.RetryAfterExpiredEvidence),
    ("An expired Edge owner cannot cancel its fresh renewal or survive a public playback failure", EdgeProbeChecks.RenewAndRevokeOwnership),
    ("Public ambiguity and caption mismatches revoke Edge ownership until consistent evidence returns", () => EdgeProbeChecks.RejectInconsistentEvidence(privateReadDeclined: false)),
    ("A declined private Edge result still checks for public ambiguity", () => EdgeProbeChecks.RejectInconsistentEvidence(privateReadDeclined: true))
};
int failed = 0;
foreach (var (name, check) in tests)
{
    try
    {
        await check();
        Console.WriteLine($"PASS  {name}");
    }
    catch (Exception error)
    {
        failed++;
        Console.Error.WriteLine($"FAIL  {name} — {error.Message}");
    }
}
return failed == 0 ? 0 : 1;

static async Task CheckSessionSubscriptionRecovery(bool missedPlayback)
{
    var session = new Session("Original track");
    var marker = new Session("Marker track", "") { Status = PlaybackStatus.Paused };
    int playbackSubscriptions = 0;
    int metadataSubscriptions = 0;
    int playbackReads = 0;
    int metadataReads = 0;
    session.BeforeSubscribePlayback = () =>
    {
        if (Interlocked.Increment(ref playbackSubscriptions) == 1 && missedPlayback)
            throw new InvalidOperationException("Playback registration temporarily unavailable");
    };
    session.BeforeSubscribeMetadata = () =>
    {
        if (Interlocked.Increment(ref metadataSubscriptions) == 1 && !missedPlayback)
            throw new InvalidOperationException("Properties registration temporarily unavailable");
    };
    session.ReadPlayback = () =>
    {
        Interlocked.Increment(ref playbackReads);
        return new(session.Status);
    };
    session.BeforeReadMetadata = () => Interlocked.Increment(ref metadataReads);
    await using var fixture = new Fixture(session, marker);
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Original track");
    Require(session.SubscriptionCount == 1, "A failed event registration leaves exactly one callback attached.");

    if (missedPlayback)
    {
        session.Status = PlaybackStatus.Paused;
        session.NotifyPlayback();
    }
    else
        session.ChangeMetadata(Ready("Missed track"));

    marker.AppId = "Marker.Player";
    marker.NotifyPlayback();
    await fixture.WaitFor(_ => fixture.Monitor.Sources.Contains("Marker.Player"));
    Require(fixture.State is { State: PlayState.Playing, Title: "Original track" },
        "The callback could not deliver the provider update while its registration was unavailable.");

    fixture.SessionManager.NotifySessions();
    if (missedPlayback)
        await fixture.WaitFor(state => state is { State: PlayState.Paused, IsTransition: false });
    else
        await fixture.WaitFor(state => state.Title == "Missed track");

    var newPlayer = new Session("New player", "New.Player") { Status = PlaybackStatus.Paused };
    fixture.SessionManager.GetSessionList = () => [session, marker, newPlayer];
    fixture.SessionManager.NotifySessions();
    await fixture.WaitFor(_ => fixture.Monitor.Sources.Contains("New.Player"));
    int expectedPlayback = missedPlayback ? 2 : 1;
    int expectedMetadata = missedPlayback ? 1 : 2;
    Require(session.SubscriptionCount == 2 && playbackSubscriptions == expectedPlayback && metadataSubscriptions == expectedMetadata &&
        playbackReads == expectedPlayback && metadataReads == expectedMetadata,
        "Recover only the missed callback and its snapshot; subsequent list changes leave healthy registrations alone.");

    if (missedPlayback)
    {
        session.Status = PlaybackStatus.Playing;
        session.NotifyPlayback();
        await fixture.WaitFor(state => state.IsPlaying && state.Source == "Fixture.Player");
        Require(playbackReads == expectedPlayback + 1, "The restored playback callback delivers exactly one update.");
    }
    else
    {
        session.ChangeMetadata(Ready("Later track"));
        await fixture.WaitFor(state => state.Title == "Later track");
        Require(metadataReads == expectedMetadata + 1, "The restored properties callback delivers exactly one update.");
    }

    await fixture.DisposeAsync();
    Require(session.SubscriptionCount == 0, "Detaching removes both healthy callbacks.");
}

static async Task CheckTransitionExpiryReselects()
{
    var playing = new Session("Playing track", "Playing.Player");
    var paused = new Session("Paused track", "Paused.Player") { Status = PlaybackStatus.Paused };
    await using var fixture = new Fixture(playing, paused);
    var held = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Monitor.Changed += state =>
    {
        if (state is { IsTransition: true, Source: "Playing.Player", Title: "Playing track" })
            held.TrySetResult(state.ObservedAt);
    };
    await fixture.Start();
    await fixture.WaitFor(state => state.IsPlaying && state.Source == "Playing.Player");

    fixture.SessionManager.ChangeCurrent(paused);
    playing.Status = PlaybackStatus.Stopped;
    playing.NotifyPlayback();
    var heldAt = await held.Task.WaitAsync(TimeSpan.FromSeconds(4));

    await fixture.WaitFor(state => state is { IsTransition: false, Source: "Paused.Player", Title: "Paused track" });
    Require(fixture.State is { State: PlayState.Paused, AudioEligible: false } &&
        Stopwatch.GetElapsedTime(heldAt, fixture.State.ObservedAt) >= TimeSpan.FromMilliseconds(TrackState.TransitionMilliseconds),
        "The time limit restores the normal selection even when Windows raises no further media events.");
}

static async Task CheckPendingStartupRecovery()
{
    var first = new Operation<Manager>();
    var obsolete = new Session("Obsolete track", "Obsolete.Player");
    var obsoleteManager = new Manager { Current = obsolete, Sessions = [obsolete] };
    await using var fixture = new Fixture(new Session("Recovered track"));
    var failures = new ConcurrentQueue<bool>();
    fixture.Monitor.StartupFailureChanged += failures.Enqueue;
    int attempts = 0;
    fixture.SessionManager.Request = () => Interlocked.Increment(ref attempts) == 1
        ? first : Operation<Manager>.Ready(fixture.SessionManager);

    var startup = fixture.Monitor.StartAsync();
    await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
    try
    {
        await startup.WaitAsync(TimeSpan.FromSeconds(8));
        await fixture.WaitFor(state => state.Title == "Recovered track");
        Require(attempts == 2 && first.CancelCalls == 1 && failures.SequenceEqual([true, false]),
            "Report the activation timeout, cancel the first request once, and recover on the second attempt.");
    }
    finally { first.Complete(obsoleteManager); }
    fixture.Session.ChangeMetadata(Ready("Updated track"));
    await fixture.WaitFor(state => state.Title == "Updated track");
    Require(obsoleteManager.SubscriptionCount == 0 && obsolete.SubscriptionCount == 0 && !fixture.ObservedObsoleteTrack,
        "An old activation that finishes after timeout cannot attach its sessions or take over.");
}

static async Task CheckStartupActivationLimit()
{
    var releaseFirstCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var secondCancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var first = new Operation<Manager> { OnCancel = () => releaseFirstCancellation.Task.GetAwaiter().GetResult() };
    var second = new Operation<Manager> { OnCancel = () => secondCancellationEntered.TrySetResult() };
    var abandoned = new Session("Obsolete track", "Obsolete.Player");
    var abandonedManager = new Manager { Current = abandoned, Sessions = [abandoned] };
    await using var fixture = new Fixture(new Session("Recovered track"));
    int attempts = 0;
    fixture.SessionManager.Request = () => Interlocked.Increment(ref attempts) switch
    {
        1 => first,
        2 => second,
        _ => Operation<Manager>.Ready(fixture.SessionManager)
    };

    var startup = fixture.Monitor.StartAsync();
    bool firstCompleted = false;
    try
    {
        await secondCancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(13));
        first.Complete(abandonedManager);
        firstCompleted = true;
        await Task.Delay(1500);
        Require(attempts == 2 && first.CancelCalls == 1 && second.CancelCalls == 1 && !startup.IsCompleted,
            "A still-pending read and a still-pending cancellation each occupy a slot, with no third activation yet.");

        releaseFirstCancellation.TrySetResult();
        await startup.WaitAsync(TimeSpan.FromSeconds(7));
        await fixture.WaitFor(state => state.Title == "Recovered track");
        Require(attempts == 3 && abandonedManager.SubscriptionCount == 0,
            "When one slot is fully released, startup retries without accepting the stale result.");
        await fixture.Monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
    }
    finally
    {
        if (!firstCompleted)
            first.Complete(abandonedManager);
        second.Complete(abandonedManager);
        releaseFirstCancellation.TrySetResult();
    }
}

static async Task CheckStartupRecovery()
{
    var pending = new Operation<Properties>();
    var unavailable = new Session("Old track", "Unavailable.Player") { InitialMetadata = pending };
    var recovered = new Session("Recovered track", "Available.Player");
    var healthyManager = new Manager { Current = recovered, Sessions = [recovered] };
    await using var fixture = new Fixture(unavailable);
    var failures = new ConcurrentQueue<bool>();
    fixture.Monitor.StartupFailureChanged += failures.Enqueue;
    var initialManager = fixture.SessionManager;
    int attempts = 0;
    initialManager.Request = () => ++attempts switch
    {
        1 => throw new InvalidOperationException("Media manager unavailable"),
        2 => Operation<Manager>.Ready(initialManager),
        _ => Operation<Manager>.Ready(healthyManager)
    };
    initialManager.GetCurrent = () => throw new InvalidOperationException("Media session snapshot unavailable");

    await fixture.Start();
    await fixture.WaitFor(state => state is { Title: "Recovered track", AudioEligible: true });
    pending.Complete(new("Obsolete track"));
    initialManager.NotifySessions();
    Require(attempts == 3 && initialManager.SubscriptionCount == 0 && unavailable.SubscriptionCount == 0 &&
        healthyManager.SubscriptionCount == 2 && recovered.SubscriptionCount == 2 &&
        fixture.Monitor.Sources.SequenceEqual(["Available.Player"]) && !fixture.ObservedObsoleteTrack &&
        failures.SequenceEqual([true, false]),
        "Detach the partial initialization and publish a single failure and recovery.");
    recovered.ChangeMetadata(Ready("Updated track"));
    await fixture.WaitFor(state => state.Title == "Updated track");
}

static async Task CheckStartupDisposal()
{
    await using var fixture = new Fixture(new Session(""));
    var failures = new ConcurrentQueue<bool>();
    fixture.Monitor.StartupFailureChanged += failures.Enqueue;
    var attempts = new ConcurrentQueue<long>();
    var thirdAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.SessionManager.Request = () =>
    {
        attempts.Enqueue(Stopwatch.GetTimestamp());
        if (attempts.Count == 3)
            thirdAttempt.TrySetResult();
        throw new InvalidOperationException("Media manager unavailable");
    };

    var startup = fixture.Monitor.StartAsync();
    await thirdAttempt.Task.WaitAsync(TimeSpan.FromSeconds(4));
    var times = attempts.ToArray();
    Require(Stopwatch.GetElapsedTime(times[0], times[1]) >= TimeSpan.FromMilliseconds(400) &&
        Stopwatch.GetElapsedTime(times[1], times[2]) >= TimeSpan.FromMilliseconds(850) && !startup.IsCompleted,
        "Use increasing retry delays while initialization is unavailable.");

    await fixture.Monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
    Require(startup.IsCanceled && attempts.Count == 3 && failures.SequenceEqual([true]),
        "Cancel startup and its retry delay on exit without reporting recovery.");
}

static async Task CheckSessionListReadRecovery()
{
    var original = new Session("Original track", "Original.Player");
    var replacement = new Session("Replacement track", "Replacement.Player");
    var replacementManager = new Manager { Current = replacement, Sessions = [replacement] };
    var reconnect = new Operation<Manager>();
    await using var fixture = new Fixture(original);
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Original track" && state.AudioEligible);

    fixture.SessionManager.GetSessionList = () => throw new InvalidOperationException("Media session list unavailable");
    fixture.SessionManager.Request = () => reconnect;
    fixture.SessionManager.NotifySessions();
    try
    {
        await reconnect.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Require(fixture.State is { State: PlayState.None, Title.Length: 0, AudioEligible: false } &&
            fixture.Monitor.Sources.Count == 0 && original.SubscriptionCount == 0 && fixture.SessionManager.SubscriptionCount == 0,
            "Clear the unavailable track, its audio eligibility, source list and old subscriptions before reconnecting.");
    }
    finally { reconnect.Complete(replacementManager); }

    await fixture.WaitFor(state => state.Title == "Replacement track" && state.AudioEligible);
    Require(fixture.Monitor.Sources.SequenceEqual(["Replacement.Player"]) && replacement.SubscriptionCount == 2,
        "Restore the new track and sources without another notification.");
}

static async Task CheckCurrentReadRecovery()
{
    var original = new Session("Original track", "Original.Player");
    var replacement = new Session("Replacement track", "Replacement.Player");
    await using var fixture = new Fixture(original, replacement);
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Original track");

    int reads = 0;
    fixture.SessionManager.GetCurrent = () => Interlocked.Increment(ref reads) == 1
        ? throw new InvalidOperationException("The current session is temporarily unavailable") : replacement;
    fixture.SessionManager.ChangeCurrent(replacement);

    await fixture.WaitFor(state => state.Title == "Replacement track" && state.AudioEligible);
    Require(reads == 2 && original.SubscriptionCount == 2 && replacement.SubscriptionCount == 2 &&
        fixture.SessionManager.SubscriptionCount == 2,
        "Recover the current selection and subscribe once even when the same manager is returned again.");
}

static async Task CheckReconnectActivationLimit()
{
    var first = new Operation<Manager>();
    var secondCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var second = new Operation<Manager> { OnCancel = () => secondCancellation.TrySetResult() };
    var original = new Session("Original track");
    var replacement = new Session("Replacement track");
    var replacementManager = new Manager { Current = replacement, Sessions = [replacement] };
    await using var fixture = new Fixture(original);
    int attempts = 0;
    fixture.SessionManager.Request = () => Interlocked.Increment(ref attempts) switch
    {
        1 => first,
        2 => Operation<Manager>.Ready(fixture.SessionManager),
        3 => second,
        _ => Operation<Manager>.Ready(replacementManager)
    };

    try
    {
        await fixture.Monitor.StartAsync().WaitAsync(TimeSpan.FromSeconds(8));
        await fixture.WaitFor(state => state.Title == "Original track");
        fixture.SessionManager.GetSessionList = () => throw new InvalidOperationException("The media manager disconnected");
        fixture.SessionManager.NotifySessions();
        await secondCancellation.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await Task.Delay(1350);
        Require(attempts == 3 && first.CancelCalls == 1 && second.CancelCalls == 1 && fixture.State.Title.Length == 0,
            "The stuck startup request and reconnect request occupy both slots even after a manager connected successfully.");

        first.Complete(fixture.SessionManager);
        await fixture.WaitFor(state => state.Title == "Replacement track");
        Require(attempts == 4 && fixture.SessionManager.SubscriptionCount == 0,
            "A released slot allows a new activation without reattaching the outdated manager.");
    }
    finally
    {
        if (!first.AsTask().IsCompleted)
            first.Complete(fixture.SessionManager);
        second.Complete(replacementManager);
    }
}

static async Task CheckStartupRequestDisposal()
{
    var cancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var unblockCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = new Operation<Manager> { OnCancel = () =>
    {
        cancellationEntered.TrySetResult();
        unblockCancellation.Task.GetAwaiter().GetResult();
    } };
    await using var fixture = new Fixture(new Session(""));
    fixture.SessionManager.Request = () => pending;
    try
    {
        var startup = fixture.Monitor.StartAsync();
        await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var disposal = fixture.Monitor.DisposeAsync().AsTask();
        await cancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await disposal.WaitAsync(TimeSpan.FromSeconds(4));
        Require(startup.IsCanceled && pending.CancelCalls == 1 && fixture.SessionManager.SubscriptionCount == 0,
            "A pending manager is canceled once and cannot publish after disposal.");
    }
    finally
    {
        pending.Complete(fixture.SessionManager);
        unblockCancellation.TrySetResult();
    }
}

static async Task CheckMetadata()
{
    await using var fixture = new Fixture(new("Original track"));
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Original track");

    var slow = new Operation<Properties>();
    fixture.Session.ChangeMetadata(slow);
    await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
    await Task.Delay(350);
    Require(fixture.State.Title == "Original track" && slow.CancelCalls == 0, "Keep the current title during an ordinary slow read.");
    slow.Complete(new("Slow track"));
    await fixture.WaitFor(state => state is { Title: "Slow track", AudioEligible: true });

    var late = new Operation<Properties>();
    fixture.Session.ChangeMetadata(late);
    await fixture.WaitFor(state => state is { Title: "", IsTransition: false, AudioEligible: false });
    Require(late.CancelCalls == 0, "Blank stale metadata before canceling, so a current read can recover on its own.");
    late.Complete(new("Still-current late track"));
    await fixture.WaitFor(state => state is { Title: "Still-current late track", AudioEligible: true });

    var canceledObsolete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var obsolete = new Operation<Properties> { OnCancel = () => canceledObsolete.TrySetResult() };
    fixture.Session.ChangeMetadata(obsolete);
    await fixture.WaitFor(state => state is { Title: "", IsTransition: false, AudioEligible: false });
    fixture.Session.ChangeMetadata(Ready("Newer track"));
    await fixture.WaitFor(state => state.Title == "Newer track");
    await canceledObsolete.Task.WaitAsync(TimeSpan.FromSeconds(4));
    Require(obsolete.CancelCalls == 1, "A superseded operation is canceled once.");
    obsolete.Complete(new("Obsolete track"));
    await Task.Delay(350);
    Require(fixture.State.Title == "Newer track" && !fixture.ObservedObsoleteTrack, "Discard the late result from the previous generation.");

    var replaced = new Operation<Properties>();
    fixture.Session.ChangeMetadata(replaced);
    await replaced.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
    fixture.Session.NotifyPlayback();
    fixture.Session.ChangeMetadata(Ready("Rapid update"));
    await fixture.WaitFor(state => state.Title == "Rapid update");
    replaced.Complete(new("Obsolete track"));
    await Task.Delay(150);
    Require(fixture.State.Title == "Rapid update" && !fixture.ObservedObsoleteTrack,
        "Interleaved playback and title notifications cannot reapply an older result before a timeout.");
}

static async Task CheckMetadataRetry()
{
    foreach (bool synchronous in new[] { true, false })
    {
        var initial = new Operation<Properties>();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new Session("") { InitialMetadata = initial };
        int reads = 0;
        session.BeforeReadMetadata = () =>
        {
            if (Interlocked.Increment(ref reads) != 1)
                return;
            requested.TrySetResult();
            if (synchronous)
                throw new InvalidOperationException("Properties unavailable");
        };
        await using var fixture = new Fixture(session);
        await fixture.Start();
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var began = Stopwatch.GetTimestamp();
        session.SetMetadata(Ready("Recovered track"));
        if (!synchronous)
            initial.Fail(new InvalidOperationException("Properties unavailable"));

        await fixture.WaitFor(state => state is { Title: "Recovered track", AudioEligible: true });
        Require(reads == 2 && Stopwatch.GetElapsedTime(began) >= TimeSpan.FromMilliseconds(200),
            "Retry the same playing session with a delay and without waiting for a media event.");
    }

    var empty = new Session("");
    int emptyReads = 0;
    empty.BeforeReadMetadata = () => Interlocked.Increment(ref emptyReads);
    await using var emptyFixture = new Fixture(empty);
    await emptyFixture.Start();
    await Task.Delay(900);
    Require(emptyReads == 1 && !emptyFixture.State.AudioEligible,
        "A successful empty title requires a provider update and does not schedule retries.");
}

static async Task CheckPlaybackReadRecovery()
{
    var session = new Session("Original track");
    int failNext = 1;
    int reads = 0;
    session.ReadPlayback = () =>
    {
        Interlocked.Increment(ref reads);
        if (Interlocked.Exchange(ref failNext, 0) != 0)
            throw new InvalidOperationException("Playback state unavailable");
        return new(PlaybackStatus.Playing);
    };
    await using var fixture = new Fixture(session);
    await fixture.Start();
    await fixture.WaitFor(state => state is { Title: "Original track", State: PlayState.Playing, AudioEligible: true });
    Require(reads == 2, "Recover on the same session after its initial playback status read fails.");

    var changes = new ConcurrentQueue<TrackState>();
    fixture.Monitor.Changed += changes.Enqueue;
    Volatile.Write(ref failNext, 1);
    session.NotifyPlayback();
    await fixture.WaitFor(_ => Volatile.Read(ref reads) >= 4);
    Require(fixture.State is { Title: "Original track", State: PlayState.Playing, AudioEligible: true } &&
        changes.All(state => state.IsPlaying && state.AudioEligible),
        "A brief fault should not clear a confirmed playback state before a retry succeeds.");
}

static async Task CheckPlaybackReadExpiry()
{
    var session = new Session("Original track");
    int playbackReadMode = 0;
    int reads = 0;
    session.ReadPlayback = () =>
    {
        Interlocked.Increment(ref reads);
        return Volatile.Read(ref playbackReadMode) switch
        {
            1 => throw new InvalidOperationException("Playback state unavailable"),
            2 => null,
            _ => new PlaybackInfo(PlaybackStatus.Playing)
        };
    };
    await using var fixture = new Fixture(session);
    await fixture.Start();
    await fixture.WaitFor(state => state.IsPlaying);

    Volatile.Write(ref playbackReadMode, 1);
    var failedAt = Stopwatch.GetTimestamp();
    session.NotifyPlayback();
    await fixture.WaitFor(state => state is { Title: "", State: PlayState.None, AudioEligible: false });
    Require(Stopwatch.GetElapsedTime(failedAt) >= TimeSpan.FromMilliseconds(180),
        "Keep the old state only during a short retry grace period.");
    Volatile.Write(ref playbackReadMode, 0);
    await fixture.WaitFor(state => state is { Title: "Original track", State: PlayState.Playing, AudioEligible: true });

    Volatile.Write(ref playbackReadMode, 2);
    session.NotifyPlayback();
    await fixture.WaitFor(state => state is { Title: "", State: PlayState.None, AudioEligible: false });
    int readsAtEmptyState = Volatile.Read(ref reads);
    await Task.Delay(750);
    Require(reads == readsAtEmptyState, "A successful read without playback info is not a retryable fault.");
}

static async Task CheckPlaybackReadRemoval()
{
    foreach (bool replace in new[] { true, false })
    {
        int reads = 0;
        var original = new Session("Obsolete track");
        original.ReadPlayback = () =>
        {
            Interlocked.Increment(ref reads);
            throw new InvalidOperationException("Playback state unavailable");
        };
        await using var fixture = new Fixture(original);
        await fixture.Start();
        if (replace)
        {
            var replacement = new Session("Replacement track", "Other.Player");
            fixture.SessionManager.GetSessionList = () => [replacement];
            fixture.SessionManager.NotifySessions();
            await fixture.WaitFor(state => state.Title == "Replacement track");
        }
        else
        {
            await fixture.DisposeAsync();
        }

        await Task.Delay(750);
        Require(reads == 1 && !fixture.ObservedObsoleteTrack,
            "A scheduled retry must release the retired wrapper without reading or publishing it again.");
    }
}

static async Task CheckPausedMetadataRetry()
{
    var session = new Session("Original track", "MSEdge");
    int reads = 0;
    session.BeforeReadMetadata = () => Interlocked.Increment(ref reads);
    await using var fixture = new Fixture(session);
    await fixture.Start();
    await fixture.WaitFor(state => state is { Title: "Original track", BrowserOwnerProbeStatus: "UnsupportedNowPlayingVersion" });

    var failed = new Operation<Properties>();
    failed.Fail(new InvalidOperationException("Properties unavailable"));
    session.ChangeMetadata(failed);
    // The freshness status is published by the failed read after scheduling its retry.
    await fixture.WaitFor(state => state.BrowserOwnerProbeStatus == "PublicEdgeMetadataNotCurrent");
    session.Status = PlaybackStatus.Paused;
    session.NotifyPlayback();
    await fixture.WaitFor(state => state is { State: PlayState.Paused, IsTransition: false });
    await Task.Delay(650);
    Require(reads == 2, "Pausing must cancel the scheduled properties retry without issuing another read.");

    session.SetMetadata(Ready("Recovered track"));
    session.Status = PlaybackStatus.Playing;
    session.NotifyPlayback();
    await fixture.WaitFor(state => state is { Title: "Recovered track", State: PlayState.Playing, AudioEligible: true });
    await Task.Delay(650);
    Require(reads == 3, "A successful retry after resuming ends the retry cycle.");
}

static async Task CheckMetadataRetryDisplayDeadline()
{
    await using var fixture = new Fixture(new("Original track"));
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Original track");

    var failed = new Operation<Properties>();
    failed.Fail(new InvalidOperationException("Properties unavailable"));
    fixture.Session.ChangeMetadata(failed);
    await failed.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
    await Task.Delay(600);
    Require(fixture.State is { Title: "Original track", IsTransition: false, AudioEligible: true },
        "A temporary provider fault should not instantly hide or change the displayed caption.");
    await fixture.WaitFor(state => state is { Title: "", IsTransition: false, AudioEligible: false });

    fixture.Session.SetMetadata(Ready("Recovered track"));
    await fixture.WaitFor(state => state is { Title: "Recovered track", AudioEligible: true });
}

static async Task CheckMetadataRetryRemoval()
{
    foreach (bool replace in new[] { true, false })
    {
        var initial = new Operation<Properties>();
        var retry = new Operation<Properties>();
        var original = new Session("") { InitialMetadata = initial };
        await using var fixture = new Fixture(original);
        await fixture.Start();
        await initial.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        original.SetMetadata(retry);
        initial.Fail(new InvalidOperationException("Properties unavailable"));
        await retry.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));

        if (replace)
        {
            var replacement = new Session("Replacement track");
            fixture.SessionManager.GetSessionList = () => [replacement];
            fixture.SessionManager.NotifySessions();
            await fixture.WaitFor(state => state.Title == "Replacement track");
        }
        else
        {
            await fixture.DisposeAsync();
        }

        retry.Complete(new("Obsolete track"));
        await Task.Delay(150);
        Require(!fixture.ObservedObsoleteTrack && fixture.State.Title == (replace ? "Replacement track" : ""),
            "A retired retry must not publish into a replacement session or after disposal.");
    }
}

static async Task CheckMetadataRetryCapacity()
{
    var first = new Operation<Properties>();
    var second = new Operation<Properties>();
    var original = new Session("") { InitialMetadata = first };
    int reads = 0;
    original.BeforeReadMetadata = () => Interlocked.Increment(ref reads);
    await using var fixture = new Fixture(original);
    await fixture.Start();
    await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
    original.SetMetadata(second);
    await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(8));
    original.SetMetadata(Ready("Recovered track"));
    await Task.Delay(6200);
    Require(reads == 2 && fixture.State.Title.Length == 0 && first.CancelCalls == 1 && second.CancelCalls == 1,
        "Wait when two timed-out requests still retain provider capacity.");

    first.Complete(new("Obsolete track"));
    await fixture.WaitFor(state => state is { Title: "Recovered track", AudioEligible: true });
    second.Complete(new("Obsolete track"));
    Require(reads == 3 && !fixture.ObservedObsoleteTrack, "Free a retry slot without publishing either retired result.");
}

static async Task CheckMetadataNotificationCapacity(MetadataNotificationEnd end)
{
    var selected = new Session("Original track");
    var marker = new Session("Other track", "") { Status = PlaybackStatus.Paused };
    var cancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var first = new Operation<Properties> { OnCancel = () =>
    {
        cancellationEntered.TrySetResult();
        releaseCancellation.Task.GetAwaiter().GetResult();
    } };
    var second = new Operation<Properties>();
    int reads = 0;
    selected.BeforeReadMetadata = () => Interlocked.Increment(ref reads);
    await using var fixture = new Fixture(selected, marker);
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Original track");

    try
    {
        selected.ChangeMetadata(first);
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        selected.ChangeMetadata(second);
        await cancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));

        var latest = Ready("Latest track");
        for (int update = 0; update < 10; update++)
            selected.ChangeMetadata(latest);

        marker.AppId = "Marker.Player";
        marker.NotifyPlayback();
        await fixture.WaitFor(_ => fixture.Monitor.Sources.Contains("Marker.Player"));
        Require(reads == 3 && !latest.Started.Task.IsCompleted,
            $"Two pending provider operations must stop new reads, but {reads - 1} notifications opened a read.");

        if (end == MetadataNotificationEnd.Recover)
        {
            first.Complete(new("Obsolete track"));
            await fixture.WaitFor(state => state is { Title: "Latest track", AudioEligible: true });
            Require(reads == 4 && !fixture.ObservedObsoleteTrack,
                "One free read slot retries the latest notification once even if cancellation is still blocked.");
        }
        else
        {
            if (end == MetadataNotificationEnd.Disconnect)
            {
                var replacement = new Session("Replacement track", "Replacement.Player");
                fixture.SessionManager.GetSessionList = () => [replacement];
                fixture.SessionManager.NotifySessions();
                await fixture.WaitFor(state => state.Title == "Replacement track");
            }
            else
                await fixture.DisposeAsync();

            first.Complete(new("Obsolete track"));
            second.Complete(new("Obsolete track"));
            await Task.Delay(150);
            Require(reads == 3 && !latest.Started.Task.IsCompleted && !fixture.ObservedObsoleteTrack,
                "Releasing capacity cannot start a deferred read or publish data from a retired session.");
        }
    }
    finally
    {
        releaseCancellation.TrySetResult();
        first.TryComplete(new("Obsolete track"));
        second.TryComplete(new("Obsolete track"));
    }
}

static async Task CheckContinuousPendingMetadata()
{
    await using var fixture = new Fixture(new("Original track"));
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Original track");

    Operation<Properties>? pending = null;
    for (int update = 0; update < 5; update++)
    {
        var obsolete = pending;
        pending = new();
        fixture.Session.ChangeMetadata(pending);
        await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        obsolete?.Complete(new("Obsolete track"));
        await Task.Delay(650);
        if (update == 0)
            Require(fixture.State.Title == "Original track", "Keep the title during the ordinary metadata grace period.");
    }

    Require(fixture.State is { Title: "", IsTransition: false, AudioEligible: false },
        $"The stale caption was still {fixture.State.Title} after more than three seconds of unanswered current requests.");
    Require(pending!.CancelCalls == 0 && !fixture.ObservedObsoleteTrack,
        "Ignore superseded results and let the current request recover after its display deadline.");

    pending.Complete(new("Original track"));
    await fixture.WaitFor(state => state is { Title: "Original track", AudioEligible: true });
    var next = new Operation<Properties>();
    fixture.Session.ChangeMetadata(next);
    await next.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
    await Task.Delay(350);
    Require(fixture.State is { Title: "Original track", IsTransition: false, AudioEligible: true },
        "A successful identical title refresh gives the next pending read a new grace period.");
    next.Complete(new("Changed track"));
    await fixture.WaitFor(state => state.Title == "Changed track");
}

static async Task CheckQueuedMetadataDeadline()
{
    var selected = new Session("Original track");
    var other = new Session("Other track", "") { Status = PlaybackStatus.Paused };
    await using var fixture = new Fixture(selected, other);
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Original track");

    var pending = Enumerable.Range(0, 10).Select(_ => new Operation<Properties>()).ToArray();
    var sample = new TaskCompletionSource<TrackState>(TaskCreationOptions.RunContinuationsAsynchronously);
    int reads = 0;
    selected.BeforeReadMetadata = () =>
    {
        int index = reads++;
        if (index == 0)
            return;

        // Each native call queues one more notification ahead of its own display timeout.
        Thread.Sleep(150);
        if (index == 3)
        {
            other.AppId = "Other.Player";
            other.NotifyPlayback();
        }
        pending[index - 1].Complete(new("Obsolete track"));
        if (index + 1 < pending.Length)
            selected.ChangeMetadata(pending[index + 1]);
        if (index == 8)
            sample.TrySetResult(fixture.State);
    };

    try
    {
        selected.ChangeMetadata(pending[0]);
        await pending[0].Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await Task.Delay(1650);
        selected.ChangeMetadata(pending[1]);

        var duringBacklog = await sample.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Require(duringBacklog is { Title: "", IsTransition: false, AudioEligible: false } &&
            fixture.Monitor.Sources.Contains("Other.Player"),
            $"The stale title and spectrum must clear while new reads and other player updates continue. Found '{duringBacklog.Title}'.");
        await pending[^1].Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        selected.BeforeReadMetadata = null;
        selected.ChangeMetadata(Ready("Recovered track"));
        await fixture.WaitFor(state => state is { Title: "Recovered track", AudioEligible: true });
    }
    finally
    {
        foreach (var operation in pending)
            operation.TryComplete(new("Obsolete track"));
    }
}

static async Task CheckRetiredMetadataDeadline()
{
    await using var fixture = new Fixture(new("Original track"));
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Original track");

    var obsolete = new Operation<Properties>();
    fixture.Session.ChangeMetadata(obsolete);
    await obsolete.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
    await Task.Delay(1400);
    fixture.Session.ChangeMetadata(Ready("Recovered track"));
    await fixture.WaitFor(state => state.Title == "Recovered track");

    var pending = new Operation<Properties>();
    fixture.Session.ChangeMetadata(pending);
    await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
    await Task.Delay(1000);
    Require(fixture.State is { Title: "Recovered track", IsTransition: false, AudioEligible: true },
        "An expired previous read cannot clear the successful caption while a separate read is pending.");
    obsolete.Complete(new("Obsolete track"));
    pending.Complete(new("New track"));
    await fixture.WaitFor(state => state.Title == "New track");
    Require(!fixture.ObservedObsoleteTrack, "Ignore the previous read's late result.");
}

static async Task CheckIndependentMetadataDeadlines()
{
    var first = new Session("Original track");
    var other = new Session("Other track", "Other.Player");
    await using var fixture = new Fixture(first, other);
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Original track");

    var firstPending = new Operation<Properties>();
    first.ChangeMetadata(firstPending);
    await firstPending.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
    await Task.Delay(1450);

    var otherPending = new Operation<Properties>();
    other.ChangeMetadata(otherPending);
    await otherPending.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
    fixture.SessionManager.ChangeCurrent(other);
    await fixture.WaitFor(state => state.Title == "Other track");
    await Task.Delay(1000);
    Require(fixture.State is { Title: "Other track", IsTransition: false, AudioEligible: true },
        "An older deadline in one session cannot shorten another player's grace period.");

    firstPending.Complete(new("First recovered"));
    otherPending.Complete(new("Other recovered"));
    await fixture.WaitFor(state => state.Title == "Other recovered");
}

static async Task CheckHardTimeout()
{
    await using var fixture = new Fixture(new("Original track"));
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Original track");

    var cancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var unblockCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var hung = new Operation<Properties> { OnCancel = () =>
    {
        cancellationEntered.TrySetResult();
        unblockCancellation.Task.Wait(TimeSpan.FromSeconds(6));
    } };
    try
    {
        fixture.Session.ChangeMetadata(hung);
        await hung.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var startedAt = Stopwatch.GetTimestamp();
        await fixture.WaitFor(state => state is { Title: "", IsTransition: false, AudioEligible: false });
        await cancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Require(hung.CancelCalls == 1 && Stopwatch.GetElapsedTime(startedAt) >= TimeSpan.FromSeconds(4.75),
            "Allow bounded late results before requesting cancellation once.");
        fixture.Session.SetMetadata(Ready("Recovered track"));
        await fixture.WaitFor(state => state.Title == "Recovered track");
        Require(hung.CancelCalls == 1, "A cancellation still in progress is not repeated on recovery.");
    }
    finally { unblockCancellation.TrySetResult(); }
}

static async Task CheckReplacementMetadataCancellation()
{
    var oldCancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseOldCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var oldRead = new Operation<Properties> { OnCancel = () =>
    {
        oldCancellationEntered.TrySetResult();
        releaseOldCancellation.Task.GetAwaiter().GetResult();
    } };
    Operation<Properties>? first = null;
    first = new() { OnCancel = () => first!.TryComplete(new("Obsolete track")) };
    Operation<Properties>? second = null;
    second = new() { OnCancel = () => second!.TryComplete(new("Obsolete track")) };
    var latest = Ready("Latest replacement track");
    await using var fixture = new Fixture(new Session("Original track"));

    try
    {
        await fixture.Start();
        await fixture.WaitFor(state => state.Title == "Original track");
        long sessionId = fixture.State.SessionId;
        fixture.Session.ChangeMetadata(oldRead);
        await oldRead.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));

        var replacement = new Session("Replacement attached");
        fixture.SessionManager.Current = replacement;
        fixture.SessionManager.GetSessionList = () => [replacement];
        fixture.SessionManager.NotifySessions();
        await oldCancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await fixture.WaitFor(state => state.Title == "Replacement attached");
        Require(fixture.State.SessionId == sessionId, "A replacement wrapper for the same source kept the session identity.");

        replacement.ChangeMetadata(first);
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        replacement.ChangeMetadata(second);
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        replacement.ChangeMetadata(latest);
        Require(await Task.WhenAny(latest.Started.Task, Task.Delay(4000)) == latest.Started.Task,
            $"The new wrapper should read while cancellation on the old wrapper is blocked. Replacement cancellations: {first.CancelCalls}/{second.CancelCalls}.");
        await second.AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        await fixture.WaitFor(state => state.Title == "Latest replacement track");
        Require(first.CancelCalls == 1 && second.CancelCalls == 1 && oldRead.CancelCalls == 1 && !fixture.ObservedObsoleteTrack,
            "Both new cancellations run once and obsolete results do not affect the replacement wrapper.");
    }
    finally
    {
        releaseOldCancellation.TrySetResult();
        oldRead.TryComplete(new("Obsolete track"));
        first.TryComplete(new("Obsolete track"));
        second.TryComplete(new("Obsolete track"));
    }
}

static async Task CheckDetachedMetadataCancellation()
{
    var firstCancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseFirstCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var secondCancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var first = new Operation<Properties> { OnCancel = () =>
    {
        firstCancellationEntered.TrySetResult();
        releaseFirstCancellation.Task.GetAwaiter().GetResult();
    } };
    var second = new Operation<Properties> { OnCancel = () => secondCancellationEntered.TrySetResult() };
    var selected = new Session("Original track");
    var replacement = new Session("Replacement track");
    await using var fixture = new Fixture(selected);

    try
    {
        await fixture.Start();
        await fixture.WaitFor(state => state.Title == "Original track");
        selected.ChangeMetadata(first);
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        selected.ChangeMetadata(second);
        await firstCancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));

        fixture.SessionManager.Current = replacement;
        fixture.SessionManager.GetSessionList = () => [replacement];
        fixture.SessionManager.NotifySessions();
        await fixture.WaitFor(state => state.Title == "Replacement track");
        Require(second.CancelCalls == 0, "The detached wrapper must still serialize its cancellation calls.");

        releaseFirstCancellation.TrySetResult();
        Require(await Task.WhenAny(secondCancellationEntered.Task, Task.Delay(4000)) == secondCancellationEntered.Task,
            "The detached wrapper's deferred cancellation should start once its first cancellation returns.");
        first.Complete(new("Obsolete track"));
        second.Complete(new("Obsolete track"));
        replacement.ChangeMetadata(Ready("Current track"));
        await fixture.WaitFor(state => state.Title == "Current track");
        Require(first.CancelCalls == 1 && second.CancelCalls == 1 && !fixture.ObservedObsoleteTrack,
            "Cancel each retired operation once without applying results from its detached wrapper.");
    }
    finally
    {
        releaseFirstCancellation.TrySetResult();
        first.TryComplete(new("Obsolete track"));
        second.TryComplete(new("Obsolete track"));
    }
}

static async Task CheckDeferredMetadataCancellation()
{
    var firstCancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseFirstCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var first = new Operation<Properties> { OnCancel = () =>
    {
        firstCancellationEntered.TrySetResult();
        releaseFirstCancellation.Task.GetAwaiter().GetResult();
    } };
    Operation<Properties>? second = null;
    second = new() { OnCancel = () => second!.TryComplete(new("Obsolete track")) };
    var latest = new Operation<Properties>();
    var selected = new Session("Original track");
    var marker = new Session("Other track", "") { Status = PlaybackStatus.Paused };
    int reads = 0;
    selected.BeforeReadMetadata = () => Interlocked.Increment(ref reads);
    await using var fixture = new Fixture(selected, marker);

    try
    {
        await fixture.Start();
        await fixture.WaitFor(state => state.Title == "Original track");
        selected.ChangeMetadata(first);
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        selected.ChangeMetadata(second);
        await firstCancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));

        for (int update = 0; update < 8; update++)
            selected.ChangeMetadata(latest);
        marker.AppId = "Marker.Player";
        marker.NotifyPlayback();
        await fixture.WaitFor(_ => fixture.Monitor.Sources.Contains("Marker.Player"));
        Require(reads == 3 && second.CancelCalls == 0 && !latest.Started.Task.IsCompleted,
            "The second cancellation waits for the first and the pending notifications share the occupied read slots.");

        releaseFirstCancellation.TrySetResult();
        Require(await Task.WhenAny(latest.Started.Task, Task.Delay(4000)) == latest.Started.Task,
            $"Cancel the second retired operation to unblock the deferred read. Second cancellation calls: {second.CancelCalls}.");
        Require(second.CancelCalls == 1 && first.CancelCalls == 1 && reads == 4,
            "Cancel the second retired operation once even though the first provider read is still pending.");

        first.Complete(new("Obsolete track"));
        latest.Complete(new("Latest track"));
        await fixture.WaitFor(state => state.Title == "Latest track");
        Require(latest.CancelCalls == 0 && reads == 4 && !fixture.ObservedObsoleteTrack,
            "Release of retired operations does not cancel, repeat, or overwrite the current read.");
    }
    finally
    {
        releaseFirstCancellation.TrySetResult();
        first.TryComplete(new("Obsolete track"));
        second.TryComplete(new("Obsolete track"));
        latest.TryComplete(new("Latest track"));
    }
}

static async Task CheckMetadataCancellationLimit()
{
    var players = Enumerable.Range(0, 5).Select(index => new Session($"Original {index}", $"Player.{index}")).ToArray();
    await using var fixture = new Fixture(players[0], players[1..]);
    var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseOthers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    try
    {
        await fixture.Start();
        await fixture.WaitFor(state => state.Title == "Original 0");
        var first = await Supersede(players[0], "First replacement", releaseFirst.Task);
        await first.Entered.WaitAsync(TimeSpan.FromSeconds(4));

        var repeated = new List<Operation<Properties>>();
        for (int update = 0; update < 6; update++)
        {
            var result = await Supersede(players[0], $"Repeated replacement {update}", releaseOthers.Task);
            repeated.Add(result.Operation);
        }

        for (int index = 1; index < 4; index++)
        {
            var result = await Supersede(players[index], $"Independent replacement {index}", releaseOthers.Task);
            await result.Entered.WaitAsync(TimeSpan.FromSeconds(4));
        }

        var atCapacity = await Supersede(players[4], "Replacement at capacity", Task.CompletedTask, completeRead: false);
        await Task.Delay(250);
        Require(first.Operation.CancelCalls == 1 && repeated.All(operation => operation.CancelCalls == 0),
            "One session cannot queue up several blocked cancellations.");
        Require(atCapacity.Operation.CancelCalls == 0 && !fixture.ObservedObsoleteTrack,
            "With four blocked cancellations, another player's replacement still arrives before its deferred cancellation starts.");

        releaseFirst.TrySetResult();
        await atCapacity.Entered.WaitAsync(TimeSpan.FromSeconds(4));
        Require(atCapacity.Operation.CancelCalls == 1, "A released global slot runs another session's deferred cancellation.");
        atCapacity.Operation.Complete(new("Obsolete track"));

        bool capacityRecovered = false;
        for (int update = 0; update < 5 && !capacityRecovered; update++)
        {
            var result = await Supersede(players[0], $"Recovered capacity {update}", Task.CompletedTask);
            capacityRecovered = await Task.WhenAny(result.Entered, Task.Delay(150)) == result.Entered;
        }
        Require(capacityRecovered, "A completed cancellation frees capacity for the same session and across all sessions.");
    }
    finally
    {
        releaseFirst.TrySetResult();
        releaseOthers.TrySetResult();
    }

    async Task<(Operation<Properties> Operation, Task Entered)> Supersede(Session player, string title, Task release, bool completeRead = true)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new Operation<Properties> { OnCancel = () =>
        {
            entered.TrySetResult();
            release.GetAwaiter().GetResult();
        } };
        fixture.SessionManager.ChangeCurrent(player);
        player.ChangeMetadata(operation);
        await operation.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        player.ChangeMetadata(Ready(title));
        await fixture.WaitFor(state => state.Title == title);
        if (completeRead)
            operation.Complete(new("Obsolete track"));
        return (operation, entered.Task);
    }
}

static async Task CheckSupersededCancellation()
{
    var cancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var unblockCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var obsolete = new Operation<Properties> { OnCancel = () =>
    {
        cancellationEntered.TrySetResult();
        unblockCancellation.Task.GetAwaiter().GetResult();
    } };
    var wrapper = new Session("Original track");
    var other = new Session("Other track", "Other.Player");
    await using var fixture = new Fixture(wrapper, other);
    try
    {
        await fixture.Start();
        await fixture.WaitFor(state => state.Title == "Original track");
        wrapper.ChangeMetadata(obsolete);
        await obsolete.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        wrapper.ChangeMetadata(Ready("Replacement track"));
        await cancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await fixture.WaitFor(state => state.Title == "Replacement track");

        fixture.SessionManager.ChangeCurrent(other);
        await fixture.WaitFor(state => state.Title == "Other track");
        obsolete.Complete(new("Obsolete track"));
        fixture.SessionManager.ChangeCurrent(wrapper);
        await fixture.WaitFor(state => state.Title == "Replacement track");
        Require(!fixture.ObservedObsoleteTrack && obsolete.CancelCalls == 1,
            "Keep the replacement title and cancel the retired operation once.");
    }
    finally { unblockCancellation.TrySetResult(); }
}

static async Task CheckDisposalCancellation()
{
    var cancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var unblockCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = new Operation<Properties> { OnCancel = () =>
    {
        cancellationEntered.TrySetResult();
        unblockCancellation.Task.GetAwaiter().GetResult();
    } };
    await using var fixture = new Fixture(new Session("") { InitialMetadata = pending });
    try
    {
        await fixture.Start();
        await pending.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var disposal = fixture.Monitor.DisposeAsync().AsTask();
        await cancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await disposal.WaitAsync(TimeSpan.FromSeconds(4));
        Require(pending.CancelCalls == 1, "Shutting down requests cancellation once and finishes even when the provider is blocked.");
    }
    finally
    {
        pending.Complete(new("Obsolete track"));
        unblockCancellation.TrySetResult();
    }
}

static async Task CheckSourceRecovery()
{
    foreach (bool fromPlaybackEvent in new[] { true, false })
    {
        var wrapper = new Session("Original track", "Recovered.Player") { FailSourceRead = true };
        await using var fixture = new Fixture(wrapper);
        await fixture.Start();
        await fixture.WaitFor(state => state.Title == "Original track");
        var before = fixture.State;
        var readsBeforeRecovery = wrapper.SourceReads;
        Require(before is { Source: "", AudioEligible: false } && fixture.Monitor.Sources.Count == 0 && readsBeforeRecovery > 0,
            "Do not publish an unreadable AUMID as an identified audio source.");

        wrapper.FailSourceRead = false;
        if (fromPlaybackEvent)
            wrapper.NotifyPlayback();
        else
            fixture.SessionManager.NotifySessions();
        await fixture.WaitFor(state => state.Source == "Recovered.Player");
        Require(fixture.State is { AudioEligible: true, Title: "Original track" } && fixture.State.SessionId == before.SessionId &&
            fixture.Monitor.Sources.SequenceEqual(["Recovered.Player"]) && fixture.SourceChanges == 1,
            "Recover identity on the original wrapper, preserving selection and updating the source list.");

        fixture.SessionManager.NotifySessions();
        wrapper.NotifyPlayback();
        wrapper.ChangeMetadata(Ready("New track"));
        await fixture.WaitFor(state => state.Title == "New track");
        Require(wrapper.SourceReads == readsBeforeRecovery + 1, "Confirmed AUMIDs must not be read again on normal updates.");
    }
}

static async Task CheckFirstTitleRecoversSource()
{
    var initial = new Operation<Properties>();
    var wrapper = new Session("", "Recovered.Player") { FailSourceRead = true, InitialMetadata = initial };
    await using var fixture = new Fixture(wrapper);
    await fixture.Start();
    await initial.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
    Require(wrapper.SourceReads == 1 && fixture.Monitor.Sources.Count == 0, "Enumeration tried and failed to read the AUMID.");

    wrapper.FailSourceRead = false;
    initial.Complete(new("First track"));
    await fixture.WaitFor(state => state.Title == "First track");
    Require(fixture.State is { Source: "Recovered.Player", AudioEligible: true } &&
        fixture.Monitor.Sources.SequenceEqual(["Recovered.Player"]) && fixture.SourceChanges == 1 && wrapper.SourceReads == 2,
        "Publish the first available caption together with its recovered AUMID and audio eligibility.");
}

static async Task CheckCurrentChangeRecoversSource()
{
    var wrapper = new Session("Recovered track", "Recovered.Player") { FailSourceRead = true };
    var other = new Session("Other track", "Other.Player");
    await using var fixture = new Fixture(wrapper, other);
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Recovered track");
    fixture.SessionManager.ChangeCurrent(other);
    await fixture.WaitFor(state => state.Title == "Other track");

    wrapper.FailSourceRead = false;
    fixture.SessionManager.ChangeCurrent(new Session("", "Recovered.Player"));
    await fixture.WaitFor(state => state.Title == "Recovered track");
    Require(fixture.State is { Source: "Recovered.Player", AudioEligible: true } &&
        fixture.State.AudioCompetition.Sources.SequenceEqual(["Other.Player"]) &&
        fixture.Monitor.Sources.SequenceEqual(["Other.Player", "Recovered.Player"]) && other.SourceReads == 1,
        "Recover the tracked source and project the new current wrapper by its unique AUMID without rereading known sources.");
}

static async Task CheckObsoleteMetadataDoesNotRecoverSource()
{
    var obsolete = new Operation<Properties>();
    var current = new Operation<Properties>();
    var wrapper = new Session("", "Recovered.Player") { FailSourceRead = true, InitialMetadata = obsolete };
    await using var fixture = new Fixture(wrapper);
    await fixture.Start();
    wrapper.ChangeMetadata(current);
    await current.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));

    var sourceReads = wrapper.SourceReads;
    wrapper.FailSourceRead = false;
    obsolete.Complete(new("Obsolete track"));
    await Task.Delay(200);
    Require(wrapper.SourceReads == sourceReads && fixture.Monitor.Sources.Count == 0 && !fixture.ObservedObsoleteTrack,
        "An obsolete operation may not retry AUMID reads or publish a title.");
    current.Complete(new("Current track"));
    await fixture.WaitFor(state => state.Title == "Current track");
    Require(fixture.State is { Source: "Recovered.Player", AudioEligible: true } && wrapper.SourceReads == sourceReads + 1,
        "The current operation still recovers the newly available identity.");
}

static async Task CheckEdgeSourceRecovery()
{
    var wrapper = new Session("Original track", "   ");
    var otherEdge = new Session("Other track", "MSEdge") { Status = PlaybackStatus.Paused };
    await using var fixture = new Fixture(wrapper, otherEdge);
    await fixture.Start();
    await fixture.WaitFor(state => state.Title == "Original track");
    var before = fixture.State;

    wrapper.AppId = "MSEdge";
    wrapper.ChangeMetadata(Ready("Updated Edge track"));
    await fixture.WaitFor(state => state.Title == "Updated Edge track");
    Require(fixture.State is { Source: "MSEdge", AudioEligible: false, BrowserOwnerProbeStatus: "MultiplePublicEdgeSessions" } &&
        fixture.State.SessionId == before.SessionId && fixture.Monitor.Sources.SequenceEqual(["MSEdge"]),
        "Metadata recovery must count both ordinary Edge sessions without making a shared audio source eligible.");
}

static Operation<Properties> Ready(string title) => Operation<Properties>.Ready(new(title));

static void Require(bool value, string message)
{
    if (!value)
        throw new InvalidOperationException(message);
}

internal sealed class Fixture : IAsyncDisposable
{
    private TrackState state = TrackState.Empty;
    private int sourceChanges;
    private int observedObsoleteTrack;

    public Fixture(Session session, params Session[] otherPlayers)
    {
        Session = session;
        SessionManager = new() { Current = session, Sessions = [session, .. otherPlayers] };
        Manager.Instance = SessionManager;
        Monitor.Changed += next =>
        {
            if (next.Title == "Obsolete track")
                Interlocked.Exchange(ref observedObsoleteTrack, 1);
            Volatile.Write(ref state, next);
        };
        Monitor.SourcesChanged += () => Interlocked.Increment(ref sourceChanges);
    }

    public Session Session { get; }
    public Manager SessionManager { get; }
    public MediaMonitor Monitor { get; } = new();
    public TrackState State => Volatile.Read(ref state);
    public int SourceChanges => Volatile.Read(ref sourceChanges);
    public bool ObservedObsoleteTrack => Volatile.Read(ref observedObsoleteTrack) != 0;

    public Task Start() => Monitor.StartAsync().WaitAsync(TimeSpan.FromSeconds(4));

    public async Task WaitFor(Func<TrackState, bool> predicate, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(predicate))] string? description = null)
    {
        var startedAt = Stopwatch.GetTimestamp();
        while (!predicate(State))
        {
            if (Stopwatch.GetElapsedTime(startedAt) > TimeSpan.FromSeconds(4))
                throw new TimeoutException($"Expected media state did not arrive: {description}");
            await Task.Delay(10);
        }
    }

    public ValueTask DisposeAsync() => Monitor.DisposeAsync();
}

internal enum MetadataNotificationEnd { Recover, Disconnect, Dispose }
