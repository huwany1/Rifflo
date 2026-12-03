using System.Diagnostics;

namespace Rifflo.Media;

internal sealed class PlaybackTransition
{
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(TrackState.TransitionMilliseconds);
    private long? _pausedAt;
    private long? _confirmedPauseAt;

    internal TrackState Current { get; private set; } = TrackState.Empty;
    internal long Generation { get; private set; }

    internal bool CanHold(MediaCandidate candidate) => Current.SessionId == candidate.Id && candidate.Id != 0 &&
        (Current.IsPlaying || Current.IsTransition) && (candidate.MediaOpened || IsTemporary(candidate.State, candidate.HasTitle));

    internal bool CanKeepPaused(MediaCandidate candidate, long now) => Current.SessionId == candidate.Id &&
        candidate.State == PlayState.Paused && PauseTailRemaining(now) > TimeSpan.Zero;

    internal TimeSpan PauseTailRemaining(long now) => _confirmedPauseAt is { } pausedAt
        ? TrackState.PauseTailDuration - Stopwatch.GetElapsedTime(pausedAt, now)
        : TimeSpan.Zero;

    internal TrackState Observe(TrackState next, long observedAt, bool mediaOpened = false)
    {
        var previous = Current;
        if (next.State != PlayState.Paused || !next.IsSameSession(previous))
            _confirmedPauseAt = null;

        if (next.IsSameSession(previous) && CanHold(new(next.SessionId, next.Source, next.State, next.HasTitle, mediaOpened)) &&
            (!previous.IsTransition || Remaining(observedAt) > TimeSpan.Zero))
        {
            if (!previous.IsTransition)
                Generation++;

            // Keep the transition deadline fixed, but measure the desktop pause tail from the first Paused sample.
            _pausedAt = next.State == PlayState.Paused ? _pausedAt ?? observedAt : null;
            next = next with
            {
                IsTransition = true,
                ObservedAt = previous.IsTransition ? previous.ObservedAt : observedAt,
                Title = next.HasTitle ? next.Title : previous.Title,
                Artist = next.HasTitle ? next.Artist : previous.Artist,
                CaptionRevision = next.HasTitle ? next.CaptionRevision : previous.CaptionRevision
            };
        }
        else
        {
            _pausedAt = null;
            if (next.State is PlayState.None or PlayState.Stopped or PlayState.Changing or PlayState.Closed)
                next = next with { Title = "", Artist = "" };
            else if (!next.HasTitle && previous.HasTitle &&
                CanKeepPaused(new(next.SessionId, next.Source, next.State), observedAt))
            {
                next = next with
                {
                    Title = previous.Title,
                    Artist = previous.Artist,
                    CaptionRevision = previous.CaptionRevision,
                    IsPauseTailCaption = true
                };
            }

            next = next with
            {
                AudioEligible = next.IsPlaying && next.AudioEligible,
                ObservedAt = next.State == PlayState.Paused && previous.State == PlayState.Paused && next.IsSameSession(previous)
                    ? previous.ObservedAt : observedAt
            };
        }

        if ((next with { ObservedAt = previous.ObservedAt }) != previous)
            Current = next;
        return Current;
    }

    internal TrackState? Expire(long now, long? expectedGeneration = null)
    {
        if (!Current.IsTransition || (expectedGeneration.HasValue && expectedGeneration != Generation) || Remaining(now) > TimeSpan.Zero)
            return null;

        Current = _pausedAt is { } pausedAt
            ? Current with { IsTransition = false, AudioEligible = false, ObservedAt = pausedAt }
            : Current with { IsTransition = false, AudioEligible = false, Title = "", Artist = "", ObservedAt = now };
        _confirmedPauseAt = _pausedAt;
        _pausedAt = null;
        return Current;
    }

    internal TimeSpan Remaining(long now) => Duration - Stopwatch.GetElapsedTime(Current.ObservedAt, now);

    private static bool IsTemporary(PlayState state, bool hasTitle) =>
        state is PlayState.Stopped or PlayState.Changing or PlayState.Paused || (state == PlayState.Playing && !hasTitle);
}
