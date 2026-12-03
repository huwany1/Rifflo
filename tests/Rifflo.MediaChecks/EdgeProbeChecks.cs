using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Rifflo.Media;
using Windows.Foundation;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;
using Properties = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;

internal static class EdgeProbeChecks
{
    private const string EdgeSource = "MSEdge";
    private const string EdgeTitle = "Edge track";

    public static async Task RecoverWithSpareSlot()
    {
        using var provider = new Provider();
        await using var fixture = new Fixture(new Session(EdgeTitle, EdgeSource));
        var owners = ObserveOwners(fixture);
        await fixture.Start();
        var blocked = await provider.NextCall();
        await fixture.WaitFor(state => state.Title == EdgeTitle && state.BrowserOwner is null);

        var recovery = await provider.NextCall();
        Require(Stopwatch.GetElapsedTime(blocked.StartedAt, recovery.StartedAt) >= TimeSpan.FromSeconds(4),
            "A call should retain its slot past the evidence freshness deadline until its separate timeout.");
        Require(!ReferenceEquals(blocked.Probe, recovery.Probe), "An unfinished probe must not share its reader with a retry.");
        recovery.Complete(202);
        await fixture.WaitFor(state => state.BrowserOwner is { ProcessId: 202, IsCurrent: true });
        var owner = fixture.State.BrowserOwner!;

        blocked.Complete(101);
        var renewal = await provider.NextCall();
        renewal.Complete(202);
        Require(owners.All(id => id == 202), "A timed-out probe with the same caption must never publish its old process ID.");

        // Disposal must return with a synchronous provider call still blocked.
        var interrupted = await provider.NextCall();
        Require(ReferenceEquals(owner, fixture.State.BrowserOwner) && owner.IsCurrent,
            "Matching fresh evidence must preserve the current owner reference.");
        await fixture.Monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Require(!owner.IsCurrent, "Disposal must revoke previously published owner references.");
        interrupted.Complete(303);
    }

    public static async Task BoundCallsAcrossSelections()
    {
        using var provider = new Provider();
        var edge = new Session(EdgeTitle, EdgeSource);
        var other = new Session("Other track", "Other.Player");
        await using var fixture = new Fixture(edge, other);
        var owners = ObserveOwners(fixture);
        await fixture.Start();
        var first = await provider.NextCall();

        await Select(other);
        await Select(edge);
        var second = await provider.NextCall();
        await fixture.WaitFor(state => state.BrowserOwner is null);
        await Task.Delay(TimeSpan.FromSeconds(2));
        await fixture.WaitFor(state => state.BrowserOwnerProbeStatus == "NowPlayingProbeTimedOut");
        for (int change = 0; change < 3; change++)
        {
            await Select(other);
            await Select(edge);
        }
        await fixture.WaitFor(state => state.BrowserOwnerProbeStatus == "NowPlayingProbesBusy");
        Require(provider.Count == 2, "Changing selection or passing a timeout must not free a physically blocked call.");

        first.Complete(101);
        var resumed = await provider.NextCall();
        Require(ReferenceEquals(first.Probe, resumed.Probe), "Only the reader whose call returned is available.");
        resumed.Complete(303);
        await fixture.WaitFor(state => state.BrowserOwner is { ProcessId: 303, IsCurrent: true });
        second.Complete(202);

        var renewed = await provider.NextCall();
        renewed.Complete(303);
        Require(owners.All(id => id == 303), "Late results from both old calls must be ignored after selection changes.");
        return;

        async Task Select(Session selected)
        {
            fixture.SessionManager.ChangeCurrent(selected);
            await fixture.WaitFor(state => state.Source == (ReferenceEquals(selected, edge) ? EdgeSource : "Other.Player"));
        }
    }

    public static async Task RetryAfterExpiredEvidence()
    {
        using var provider = new Provider();
        await using var fixture = new Fixture(new Session(EdgeTitle, EdgeSource));
        var owners = ObserveOwners(fixture);
        await fixture.Start();
        var slow = await provider.NextCall();

        await Task.Delay(TimeSpan.FromMilliseconds(2200));
        slow.Complete(101);
        await fixture.WaitFor(state => state.BrowserOwnerProbeStatus == "NowPlayingEvidenceExpired" && state.BrowserOwner is null);
        var retry = await provider.NextCall();
        Require(ReferenceEquals(slow.Probe, retry.Probe), "A slow completed probe must keep its reader and trust cache available for retry.");
        retry.Complete(202);
        await fixture.WaitFor(state => state.BrowserOwner is { ProcessId: 202, IsCurrent: true });
        Require(owners.All(id => id == 202), "A late cold read must never authorize capture.");
    }

    public static async Task RenewAndRevokeOwnership()
    {
        using var provider = new Provider();
        var edge = new Session(EdgeTitle, EdgeSource);
        await using var fixture = new Fixture(edge);
        var owners = ObserveOwners(fixture);
        await fixture.Start();
        var initial = await provider.NextCall();
        initial.Complete(101);
        await fixture.WaitFor(state => state.BrowserOwner is { ProcessId: 101, IsCurrent: true });
        var expired = fixture.State.BrowserOwner!;

        var renewal = await provider.NextCall();
        using var expiryWait = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (expired.IsCurrent)
            await Task.Delay(10, expiryWait.Token);
        // Observe expiry while the renewal still has time left on its own deadline.
        edge.NotifyPlayback();
        await fixture.WaitFor(state => state.BrowserOwnerProbeStatus == "NowPlayingEvidenceExpired" && state.BrowserOwner is null);
        renewal.Complete(101);
        await fixture.WaitFor(state => state.BrowserOwner is { ProcessId: 101, IsCurrent: true });
        var renewed = fixture.State.BrowserOwner!;
        Require(!expired.IsCurrent && !ReferenceEquals(expired, renewed), "An expired owner must remain revoked after a successful renewal.");

        var refresh = await provider.NextCall();
        refresh.Complete(101);
        var blocked = await provider.NextCall();
        var current = fixture.State.BrowserOwner;
        Require(current is { IsCurrent: true }, "Ownership must be current before simulating a public playback failure.");
        edge.ReadPlayback = () => throw new InvalidOperationException("Public playback unavailable");
        edge.NotifyPlayback();
        await fixture.WaitFor(state => state is { BrowserOwnerProbeStatus: "PublicEdgePlaybackUnavailable", BrowserOwner: null, AudioEligible: false });
        Require(current is { IsCurrent: false }, "A known public playback failure must immediately revoke current ownership.");
        blocked.Complete(202);

        edge.ReadPlayback = null;
        edge.NotifyPlayback();
        var resumed = await provider.NextCall();
        resumed.Complete(303);
        await fixture.WaitFor(state => state is { AudioEligible: true, BrowserOwner: { ProcessId: 303, IsCurrent: true } });
        Require(owners.All(id => id is 101 or 303), "A private result from before the public playback failure must remain invalid after recovery.");
    }

    public static async Task RejectInconsistentEvidence(bool privateReadDeclined)
    {
        using var provider = new Provider();
        var edge = new Session(EdgeTitle, EdgeSource);
        var competingEdge = new Session("Other Edge track", EdgeSource);
        await using var fixture = new Fixture(edge);
        var owners = ObserveOwners(fixture);
        await fixture.Start();
        var initial = await provider.NextCall();
        initial.Complete(101);
        await fixture.WaitFor(state => state.BrowserOwner is { ProcessId: 101, IsCurrent: true });
        var owner = fixture.State.BrowserOwner!;

        var ambiguous = await provider.NextCall();
        // The second wrapper appears after the probe starts and before its result is applied.
        fixture.SessionManager.GetSessionList = () => [edge, competingEdge];
        if (privateReadDeclined)
            ambiguous.Reject("NowPlayingMetadataUnavailable");
        else
            ambiguous.Complete(202);
        string rejection = privateReadDeclined ? "NowPlayingMetadataUnavailable" : "PublicEdgeSelectionChanged";
        await fixture.WaitFor(state => state.BrowserOwnerProbeStatus == rejection && state.BrowserOwner is null);
        Require(!owner.IsCurrent && !fixture.State.AudioEligible,
            "A duplicate public registration must revoke existing ownership and block process fallback before the list notification.");

        fixture.SessionManager.GetSessionList = null;
        var mismatch = await provider.NextCall();
        mismatch.Complete(202, "Mismatched track");
        await fixture.WaitFor(state => state.BrowserOwnerProbeStatus == "PublicEdgeMetadataDiffers" && state.BrowserOwner is null);
        Require(fixture.State.AudioEligible, "A fresh unique public session restores process fallback.");

        var valid = await provider.NextCall();
        valid.Complete(303);
        await fixture.WaitFor(state => state.BrowserOwner is { ProcessId: 303, IsCurrent: true });
        Require(owners.All(id => id is 101 or 303), "Ambiguous and mismatched results must never authorize their process ID.");
    }

    public static async Task KeepOwnerWhilePollingUnchangedMetadata()
    {
        const string nextTitle = "Next Edge track";
        var stable = new Operation<Properties>();
        var changed = new Operation<Properties>();
        var reconnected = new Operation<Properties>();
        var notified = new Operation<Properties>();
        var renewedDuringRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextProbeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNextProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string nativeTitle = EdgeTitle;
        WindowsNowPlayingEdge.ReadProvider = (_, _) =>
        {
            if (stable.Started.Task.IsCompleted)
                renewedDuringRead.TrySetResult();
            var title = Volatile.Read(ref nativeTitle);
            if (title == nextTitle)
            {
                nextProbeStarted.TrySetResult();
                releaseNextProbe.Task.GetAwaiter().GetResult();
            }
            return (new(title, "", 101, 101, 1, @"C:\Edge\msedge.exe"), "NowPlayingOwnerVerified");
        };

        try
        {
            var edge = new Session(EdgeTitle, EdgeSource);
            int registrationAvailable = 0;
            edge.BeforeSubscribeMetadata = () =>
            {
                if (Volatile.Read(ref registrationAvailable) == 0)
                    throw new InvalidOperationException("Properties notifications unavailable");
            };
            await using var fixture = new Fixture(edge);
            await fixture.Start();
            await fixture.WaitFor(state => state.BrowserOwner is { IsCurrent: true });
            var owner = fixture.State.BrowserOwner!;

            edge.SetMetadata(stable);
            await stable.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Require(owner.IsCurrent, "Starting a periodic read must keep the current owner.");
            await renewedDuringRead.Task.WaitAsync(TimeSpan.FromSeconds(3));
            edge.SetMetadata(changed);
            stable.Complete(new(EdgeTitle));
            await changed.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Require(owner.IsCurrent && ReferenceEquals(owner, fixture.State.BrowserOwner),
                "Unchanged properties and fresh native evidence must keep the same owner.");

            fixture.Monitor.Changed += state =>
            {
                if (state.Title == nextTitle)
                    Volatile.Write(ref nativeTitle, nextTitle);
            };
            changed.Complete(new(nextTitle));
            await fixture.WaitFor(state => state is { Title: nextTitle, BrowserOwner: null });
            Require(!owner.IsCurrent, "A newly read title must immediately revoke the old owner.");
            await nextProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Require(fixture.State.BrowserOwnerProbeStatus != "NowPlayingOwnerVerified",
                "Diagnostics must not reuse the previous track's verified status while the new owner is unknown.");
            await fixture.WaitFor(state => state is { BrowserOwner: null, BrowserOwnerProbeStatus: "NowPlayingProbePending" });
            releaseNextProbe.TrySetResult();
            await fixture.WaitFor(state => state is { BrowserOwner: { IsCurrent: true }, BrowserOwnerProbeStatus: "NowPlayingOwnerVerified" });

            edge.SetMetadata(reconnected);
            Volatile.Write(ref registrationAvailable, 1);
            await reconnected.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            reconnected.Complete(new(nextTitle));
            await fixture.WaitFor(state => state.BrowserOwner is { IsCurrent: true });
            owner = fixture.State.BrowserOwner!;

            edge.ChangeMetadata(notified);
            await notified.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Require(!owner.IsCurrent, "A provider notification must revoke ownership before its properties read finishes.");
            await fixture.WaitFor(state => state is { BrowserOwner: null, BrowserOwnerProbeStatus: "PublicEdgeMetadataNotCurrent" });
            notified.Complete(new(nextTitle));
            await fixture.WaitFor(state => state.BrowserOwner is { IsCurrent: true });
        }
        finally
        {
            releaseNextProbe.TrySetResult();
            WindowsNowPlayingEdge.ReadProvider = null;
        }
    }

    public static async Task ReconnectAfterPublicManagerReadFails(bool readSessions)
    {
        using var provider = new Provider();
        var edge = new Session(EdgeTitle, EdgeSource);
        await using var fixture = new Fixture(edge);
        var owners = ObserveOwners(fixture);
        await fixture.Start();
        var initial = await provider.NextCall();
        initial.Complete(101);
        await fixture.WaitFor(state => state.BrowserOwner is { IsCurrent: true });
        var owner = fixture.State.BrowserOwner!;
        var retry = await provider.NextCall();

        var replacement = new Session("Recovered track", "Replacement.Player");
        var replacementManager = new Manager { Current = replacement, Sessions = [replacement] };
        var reconnect = new Operation<Manager>();
        fixture.SessionManager.Request = () => reconnect;
        if (readSessions)
            fixture.SessionManager.GetSessionList = () => throw new InvalidOperationException("Session list unavailable");
        else
            fixture.SessionManager.GetCurrent = () => throw new InvalidOperationException("Current session unavailable");
        retry.Complete(202);

        try
        {
            await reconnect.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Require(fixture.State is { SessionId: 0, State: PlayState.None, Title.Length: 0, AudioEligible: false } &&
                fixture.Monitor.Sources.Count == 0 && fixture.SessionManager.SubscriptionCount == 0 && edge.SubscriptionCount == 0,
                "The old selection, sources and subscriptions must be cleared before reconnecting.");
            Require(!owner.IsCurrent && owners.All(id => id == 101), "The disconnected manager must not authorize later probe results.");
        }
        finally { reconnect.Complete(replacementManager); }

        await fixture.WaitFor(state => state is { Title: "Recovered track", AudioEligible: true });
        Require(fixture.Monitor.Sources.SequenceEqual(["Replacement.Player"]) &&
            replacementManager.SubscriptionCount == 2 && replacement.SubscriptionCount == 2,
            "Reconnect must restore the sources and register the new session.");
    }

    public static async Task VerifyProjectedPublicCurrentPlayback()
    {
        using var provider = new Provider();
        var edge = new Session(EdgeTitle, EdgeSource);
        await using var fixture = new Fixture(edge);
        var owners = ObserveOwners(fixture);
        await fixture.Start();
        var initial = await provider.NextCall();
        initial.Complete(101);
        await fixture.WaitFor(state => state.BrowserOwner is { IsCurrent: true });
        var oldOwner = fixture.State.BrowserOwner!;

        var retry = await provider.NextCall();
        // Windows can return its current session through a different wrapper before
        // its current-session change notification reaches the worker.
        var closed = new Session(EdgeTitle, EdgeSource) { Status = PlaybackStatus.Closed };
        fixture.SessionManager.Current = closed;
        retry.Complete(202);
        await fixture.WaitFor(state => state is { BrowserOwner: null, BrowserOwnerProbeStatus: "PublicEdgeSelectionChanged" });
        Require(!oldOwner.IsCurrent && !fixture.State.AudioEligible && owners.All(id => id == 101),
            "A closed current session sharing the selected source must revoke ownership and block process fallback.");

        fixture.SessionManager.ChangeCurrent(closed);
        await fixture.WaitFor(state => state.BrowserOwnerProbeStatus == "PublicEdgeSessionNotCurrent" && !state.AudioEligible);
        fixture.SessionManager.ChangeCurrent(new Session("Different track", "Different.Player"));
        await fixture.WaitFor(state => state is { BrowserOwner: null, AudioEligible: true });
        fixture.SessionManager.ChangeCurrent(closed);
        await fixture.WaitFor(state => !state.AudioEligible);
        fixture.SessionManager.ChangeCurrent(new Session(EdgeTitle, EdgeSource));
        var recovered = await provider.NextCall();
        recovered.Complete(303);
        await fixture.WaitFor(state => state.BrowserOwner is { ProcessId: 303, IsCurrent: true });
        var unreadable = await provider.NextCall();
        fixture.SessionManager.ChangeCurrent(new Session(EdgeTitle, EdgeSource)
        {
            ReadPlayback = () => throw new InvalidOperationException("Projected current state unavailable")
        });
        unreadable.Complete(404);
        await fixture.WaitFor(state => state is { BrowserOwner: null, BrowserOwnerProbeStatus: "PublicEdgeSelectionChanged" });
        Require(fixture.State.AudioEligible, "An unreadable projection without a known contradiction may still use single-tree fallback.");
        Require(owners.All(id => id is 101 or 303), "A playing current session with the same unique source supports the usual attribution.");
    }

    public static async Task RecoverProjectedCurrentOnPlaybackNotification()
    {
        using var provider = new Provider();
        var edge = new Session(EdgeTitle, EdgeSource);
        await using var fixture = new Fixture(edge);
        await fixture.Start();
        var initial = await provider.NextCall();
        initial.Complete(101);
        await fixture.WaitFor(state => state.BrowserOwner is { ProcessId: 101, IsCurrent: true });
        var formerOwner = fixture.State.BrowserOwner!;

        var projected = new Session(EdgeTitle, EdgeSource) { Status = PlaybackStatus.Closed };
        fixture.SessionManager.ChangeCurrent(projected);
        await fixture.WaitFor(state => state is { AudioEligible: false, BrowserOwner: null, BrowserOwnerProbeStatus: "PublicEdgeSessionNotCurrent" });
        Require(!formerOwner.IsCurrent, "A closed current wrapper must invalidate the previous ownership.");

        var updates = new ConcurrentQueue<TrackState>();
        fixture.Monitor.Changed += updates.Enqueue;
        string updatedTitle = EdgeTitle + " updated";
        edge.NotifyPlayback();
        edge.ChangeMetadata(Operation<Properties>.Ready(new(updatedTitle)));
        await fixture.WaitFor(state => state.Title == updatedTitle);
        Require(!fixture.State.AudioEligible && fixture.State.BrowserOwner is null &&
            updates.All(state => !state.AudioEligible && state.BrowserOwner is null),
            "Playback notifications and fresh captions must not restore audio while the projected current wrapper is still closed.");

        projected.Status = PlaybackStatus.Playing;
        edge.NotifyPlayback();
        await fixture.WaitFor(state => state is { IsPlaying: true, AudioEligible: true } && state.Title == updatedTitle);
        var recovered = await provider.NextCall();
        recovered.Complete(202, updatedTitle);
        await fixture.WaitFor(state => state is { AudioEligible: true, BrowserOwner: { ProcessId: 202, IsCurrent: true } });
    }

    public static async Task SwitchWhileProjectedCurrentReadIsBlocked()
    {
        var edge = new Session(EdgeTitle, EdgeSource);
        var other = new Session("Other track", "Other.Player");
        var projected = new Session(EdgeTitle, EdgeSource);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        projected.ReadPlayback = () =>
        {
            if (Interlocked.Increment(ref reads) == 1)
                return new(PlaybackStatus.Closed);

            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            returned.TrySetResult();
            return new(PlaybackStatus.Playing);
        };

        await using var fixture = new Fixture(edge, other);
        await fixture.Start();
        await fixture.WaitFor(state => state is { Source: EdgeSource, IsPlaying: true, AudioEligible: true });

        try
        {
            fixture.SessionManager.ChangeCurrent(projected);
            await fixture.WaitFor(state => state is { Source: EdgeSource, AudioEligible: false });
            edge.NotifyPlayback();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            fixture.Monitor.PreferredSource = "Other.Player";
            await fixture.WaitFor(state => state is { Source: "Other.Player", IsPlaying: true, AudioEligible: true });
            Require(!returned.Task.IsCompleted, "Selecting another playing source must not wait for a blocked Edge current projection.");

            fixture.Monitor.PreferredSource = "";
            other.ChangeMetadata(Operation<Properties>.Ready(new("Updated other track")));
            await fixture.WaitFor(state => state.Title == "Updated other track");
            var staleSelection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Monitor.Changed += state =>
            {
                if (state.Source == EdgeSource)
                    staleSelection.TrySetResult();
            };
            release.TrySetResult();
            await returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(150);
            Require(!staleSelection.Task.IsCompleted && fixture.State.Source == "Other.Player",
                "A late successful Edge projection must not displace the newer selection.");
        }
        finally { release.TrySetResult(); }
    }

    public static async Task RecoverPlaybackReadWithoutNotification()
    {
        using var provider = new Provider();
        var edge = new Session(EdgeTitle, EdgeSource);
        await using var fixture = new Fixture(edge);
        var owners = ObserveOwners(fixture);
        await fixture.Start();
        var initial = await provider.NextCall();
        initial.Complete(101);
        await fixture.WaitFor(state => state.BrowserOwner is { IsCurrent: true });
        var owner = fixture.State.BrowserOwner!;

        var pending = await provider.NextCall();
        int playbackAvailable = 0;
        edge.ReadPlayback = () => Volatile.Read(ref playbackAvailable) != 0
            ? new(PlaybackStatus.Playing)
            : throw new InvalidOperationException("Public playback unavailable");
        pending.Complete(202);
        await fixture.WaitFor(state => state.BrowserOwner is null);
        Require(!owner.IsCurrent && !fixture.State.AudioEligible,
            "A failed status read in the periodic check must block process fallback without a playback notification.");

        Volatile.Write(ref playbackAvailable, 1);
        var recovered = await provider.NextCall();
        recovered.Complete(303);
        await fixture.WaitFor(state => state is { AudioEligible: true, BrowserOwner: { ProcessId: 303, IsCurrent: true } });
        var paused = await provider.NextCall();
        edge.Status = PlaybackStatus.Paused;
        edge.ReadPlayback = null;
        paused.Complete(404);
        await fixture.WaitFor(state => state is { State: PlayState.Paused, IsTransition: false, BrowserOwner: null, AudioEligible: false });
        Require(owners.All(id => id is 101 or 303),
            "Recovery must ignore the probe from before the read failure, and a newly observed pause cannot renew ownership.");
    }

    public static async Task SwitchOrDisposeWhileFirstProjectionIsBlocked(bool dispose)
    {
        var edge = new Session(EdgeTitle, EdgeSource);
        var other = new Session("Other track", "Other.Player");
        var projected = new Session(EdgeTitle, EdgeSource);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        projected.ReadPlayback = () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            returned.TrySetResult();
            return new(PlaybackStatus.Playing);
        };

        await using var fixture = new Fixture(edge, other);
        await fixture.Start();
        await fixture.WaitFor(state => state is { Source: EdgeSource, IsPlaying: true });
        try
        {
            fixture.SessionManager.ChangeCurrent(projected);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (dispose)
            {
                await fixture.Monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                Require(!returned.Task.IsCompleted, "Closing must finish while the first projected playback read is blocked.");
                return;
            }

            fixture.Monitor.PreferredSource = "Other.Player";
            await fixture.WaitFor(state => state is { Source: "Other.Player", IsPlaying: true });
            Require(!returned.Task.IsCompleted, "Switching players must finish while the first projected playback read is blocked.");

            fixture.SessionManager.ChangeCurrent(other);
            other.ChangeMetadata(Operation<Properties>.Ready(new("Current other track")));
            await fixture.WaitFor(state => state.Title == "Current other track");
            var updates = new ConcurrentQueue<TrackState>();
            fixture.Monitor.Changed += updates.Enqueue;
            fixture.Monitor.PreferredSource = "";
            release.TrySetResult();
            await returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(150);
            Require(fixture.State.Source == "Other.Player" && updates.All(state => state.Source == "Other.Player"),
                "The late result cannot change Windows' newer current player.");
        }
        finally { release.TrySetResult(); }
    }

    public static async Task RecoverFromExpiredFirstProjection()
    {
        var other = new Session("Other track", "Other.Player");
        var edge = new Session(EdgeTitle, EdgeSource);
        var projected = new Session(EdgeTitle, EdgeSource);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNext = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        projected.ReadPlayback = () =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                firstEntered.TrySetResult();
                releaseFirst.Task.GetAwaiter().GetResult();
            }
            else
            {
                nextEntered.TrySetResult();
                releaseNext.Task.GetAwaiter().GetResult();
            }
            return new(PlaybackStatus.Playing);
        };

        await using var fixture = new Fixture(other, edge);
        await fixture.Start();
        await fixture.WaitFor(state => state is { Source: "Other.Player", IsPlaying: true });
        var updates = new ConcurrentQueue<TrackState>();
        fixture.Monitor.Changed += updates.Enqueue;
        try
        {
            fixture.SessionManager.ChangeCurrent(projected);
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(2200);
            Require(reads == 1 && fixture.State.Source == "Other.Player", "A timed-out projection still occupies the single public read slot.");
            releaseFirst.TrySetResult();
            await nextEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Require(updates.All(state => state.Source == "Other.Player"), "A stale Playing sample cannot make Edge current.");
            releaseNext.TrySetResult();
            await fixture.WaitFor(state => state is { Source: EdgeSource, IsPlaying: true });
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseNext.TrySetResult();
        }
    }

    public static async Task RecoverOwnershipWhileRetiredProjectionIsBlocked()
    {
        using var provider = new Provider();
        var other = new Session("Other track", "Other.Player");
        var edge = new Session(EdgeTitle, EdgeSource);
        var retiredProjection = new Session(EdgeTitle, EdgeSource);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        retiredProjection.ReadPlayback = () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            returned.TrySetResult();
            return new(PlaybackStatus.Closed);
        };

        await using var fixture = new Fixture(other, edge);
        await fixture.Start();
        await fixture.WaitFor(state => state is { Source: "Other.Player", IsPlaying: true });
        try
        {
            fixture.SessionManager.ChangeCurrent(retiredProjection);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            fixture.SessionManager.ChangeCurrent(new Session(EdgeTitle, EdgeSource));
            var current = await provider.NextCall();
            current.Complete(202);
            await fixture.WaitFor(state => state is { Source: EdgeSource, BrowserOwner: { ProcessId: 202, IsCurrent: true } });
            Require(!returned.Task.IsCompleted, "A newer projection and its public verification can use spare capacity independently of a retired read.");

            release.TrySetResult();
            await returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(150);
            Require(fixture.State is { Source: EdgeSource, AudioEligible: true, BrowserOwner: { ProcessId: 202, IsCurrent: true } },
                "The retired projection's late Closed result must leave newer ownership current.");
        }
        finally { release.TrySetResult(); }
    }

    public static async Task RecoverUniquePublicListWhenNotCurrent()
    {
        using var provider = new Provider();
        var edge = new Session(EdgeTitle, EdgeSource);
        var duplicate = new Session("Second Edge track", EdgeSource);
        await using var fixture = new Fixture(edge);
        await fixture.Start();
        var initial = await provider.NextCall();
        initial.Complete(101);
        await fixture.WaitFor(state => state.BrowserOwner is { IsCurrent: true });

        var retry = await provider.NextCall();
        fixture.SessionManager.GetSessionList = () => [edge, duplicate];
        retry.Complete(202);
        await fixture.WaitFor(state => !state.AudioEligible);

        fixture.SessionManager.ChangeCurrent(new Session("Different track", "Different.Player"));
        await fixture.WaitFor(state => state.BrowserOwnerProbeStatus == "PublicEdgeSessionNotCurrent");
        Require(!fixture.State.AudioEligible, "Changing the current app does not make the duplicate registrations unambiguous.");
        fixture.SessionManager.GetSessionList = null;
        await fixture.WaitFor(state => state is { AudioEligible: true, BrowserOwner: null });
        Require(provider.Count == 2, "Checking for a unique public session must not restart private probes for a noncurrent app.");
    }

    public static async Task RejectMissingPublicWrapperInIncompleteList()
    {
        using var provider = new Provider();
        var edge = new Session(EdgeTitle, EdgeSource);
        var unidentified = new Session("Other track") { FailSourceRead = true };
        await using var fixture = new Fixture(edge);
        await fixture.Start();
        var initial = await provider.NextCall();
        initial.Complete(101);
        await fixture.WaitFor(state => state.BrowserOwner is { IsCurrent: true });
        var owner = fixture.State.BrowserOwner!;

        var retry = await provider.NextCall();
        fixture.SessionManager.GetSessionList = () => [unidentified];
        retry.Complete(202);
        await fixture.WaitFor(state => state is { BrowserOwner: null, BrowserOwnerProbeStatus: "PublicEdgeSelectionChanged" });
        Require(!owner.IsCurrent && !fixture.State.AudioEligible,
            "The missing selected wrapper must block fallback even when another app ID cannot be read.");

        fixture.SessionManager.GetSessionList = null;
        var recovered = await provider.NextCall();
        recovered.Complete(303);
        await fixture.WaitFor(state => state is { AudioEligible: true, BrowserOwner: { ProcessId: 303, IsCurrent: true } });
    }

    public static async Task RejectMissingPublicWrapperWhileBothPrivateSlotsBlocked()
    {
        using var provider = new Provider();
        var edge = new Session(EdgeTitle, EdgeSource);
        var other = new Session("Known other track", "Other.Player");
        var unidentified = new Session("Unknown other track") { FailSourceRead = true };
        await using var fixture = new Fixture(edge, other);
        await fixture.Start();
        var first = await provider.NextCall();
        fixture.SessionManager.ChangeCurrent(other);
        await fixture.WaitFor(state => state.Source == "Other.Player");
        fixture.SessionManager.ChangeCurrent(edge);
        var second = await provider.NextCall();
        await fixture.WaitFor(state => state is { Source: EdgeSource, AudioEligible: true });

        try
        {
            fixture.SessionManager.GetSessionList = () => [other, unidentified];
            await fixture.WaitFor(state => state is { Source: EdgeSource, AudioEligible: false, BrowserOwner: null });

            fixture.SessionManager.GetSessionList = null;
            await fixture.WaitFor(state => state is { Source: EdgeSource, AudioEligible: true, BrowserOwner: null });
            Require(provider.Count == 2 && !first.Result.Task.IsCompleted && !second.Result.Task.IsCompleted,
                "Public Edge eligibility must recover while both original private calls still occupy their slots.");
        }
        finally
        {
            first.Complete(101);
            second.Complete(202);
        }
    }

    public static async Task SwitchWhilePublicAndPrivateReadsAreBlocked()
    {
        using var provider = new Provider();
        var edge = new Session(EdgeTitle, EdgeSource);
        var other = new Session("Other track", "Other.Player");
        await using var fixture = new Fixture(edge, other);
        await fixture.Start();
        var first = await provider.NextCall();
        fixture.SessionManager.ChangeCurrent(other);
        await fixture.WaitFor(state => state.Source == "Other.Player");
        fixture.SessionManager.ChangeCurrent(edge);
        var second = await provider.NextCall();
        await fixture.WaitFor(state => state is { Source: EdgeSource, AudioEligible: true });

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int publicReads = 0;
        fixture.SessionManager.GetSessionList = () =>
        {
            Interlocked.Increment(ref publicReads);
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return [edge, other];
        };

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await fixture.WaitFor(state => state is { Source: EdgeSource, AudioEligible: false, BrowserOwner: null });
            fixture.SessionManager.ChangeCurrent(other);
            await fixture.WaitFor(state => state is { Source: "Other.Player", Title: "Other track", AudioEligible: true });
            Require(Volatile.Read(ref publicReads) == 1 && provider.Count == 2,
                "A blocked public read occupies its only slot while switching away from Edge.");

            fixture.SessionManager.ChangeCurrent(edge);
            await fixture.WaitFor(state => state is { Source: EdgeSource, AudioEligible: false });
            var staleEligibility = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Monitor.Changed += ObserveEligibility;
            fixture.SessionManager.GetSessionList = () => [other];
            release.TrySetResult();
            await fixture.WaitFor(state => state is { Source: EdgeSource, AudioEligible: false, BrowserOwner: null,
                BrowserOwnerProbeStatus: "PublicEdgeSelectionChanged" });
            Require(!staleEligibility.Task.IsCompleted,
                "The old successful public read must not restore the previous selection's eligibility.");
            fixture.Monitor.Changed -= ObserveEligibility;

            fixture.SessionManager.GetSessionList = null;
            await fixture.WaitFor(state => state is { Source: EdgeSource, AudioEligible: true, BrowserOwner: null });
            Require(provider.Count == 2, "Public recovery must not increase the number of concurrent private probes.");

            void ObserveEligibility(TrackState state)
            {
                if (state is { Source: EdgeSource, AudioEligible: true })
                    staleEligibility.TrySetResult();
            }
        }
        finally
        {
            release.TrySetResult();
            first.Complete(101);
            second.Complete(202);
        }
    }

    public static async Task DisposeWhilePrivateResultAwaitsPublicCheck()
    {
        using var provider = new Provider();
        var edge = new Session(EdgeTitle, EdgeSource);
        await using var fixture = new Fixture(edge);
        await fixture.Start();
        var privateRead = await provider.NextCall();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int publicReads = 0;
        fixture.SessionManager.GetSessionList = () =>
        {
            Interlocked.Increment(ref publicReads);
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            returned.TrySetResult();
            return [edge];
        };

        try
        {
            privateRead.Complete(101);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Require(fixture.State.BrowserOwner is null, "Private audio ownership must await the fresh public read.");
            await fixture.Monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            Require(!returned.Task.IsCompleted && Volatile.Read(ref publicReads) == 1,
                "Disposal must finish while the revalidation call still occupies its only slot.");

            release.TrySetResult();
            await returned.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Require(fixture.State.BrowserOwner is null && provider.Count == 1,
                "A public read returned after disposal cannot apply ownership or start another probe.");
        }
        finally { release.TrySetResult(); }
    }

    private static ConcurrentQueue<uint> ObserveOwners(Fixture fixture)
    {
        var owners = new ConcurrentQueue<uint>();
        fixture.Monitor.Changed += state =>
        {
            if (state.BrowserOwner is { } owner)
                owners.Enqueue(owner.ProcessId);
        };
        return owners;
    }

    private static void Require(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }

    private sealed class Provider : IDisposable
    {
        private readonly Channel<Call> calls = Channel.CreateUnbounded<Call>();
        private readonly CancellationTokenSource shutdown = new();
        private readonly CancellationToken token;
        private int count;

        public Provider()
        {
            token = shutdown.Token;
            WindowsNowPlayingEdge.ReadProvider = Read;
        }

        public int Count => Volatile.Read(ref count);

        public async Task<Call> NextCall() =>
            await calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(9));

        private (EdgeNowPlaying?, string) Read(WindowsNowPlayingEdge probe, string source)
        {
            Require(source == EdgeSource, "Only ordinary Edge should invoke the probe.");
            var call = new Call(probe, Stopwatch.GetTimestamp());
            Interlocked.Increment(ref count);
            calls.Writer.TryWrite(call);
            return call.Result.Task.WaitAsync(token).GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            WindowsNowPlayingEdge.ReadProvider = null;
            shutdown.Cancel();
            shutdown.Dispose();
        }
    }

    private sealed record Call(WindowsNowPlayingEdge Probe, long StartedAt)
    {
        public TaskCompletionSource<(EdgeNowPlaying?, string)> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete(uint processId, string title = EdgeTitle) =>
            Result.SetResult((new(title, "", processId, processId, 1, @"C:\Edge\msedge.exe"), "NowPlayingOwnerVerified"));

        public void Reject(string status) => Result.SetResult((null, status));
    }
}
