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
