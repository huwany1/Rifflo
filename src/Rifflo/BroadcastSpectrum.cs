using System.Diagnostics;
using Rifflo.Overlay;

namespace Rifflo;

internal sealed class BroadcastSpectrum
{
    private const double PauseFadeSeconds = 0.4;
    private const double ResumeFadeSeconds = 0.25;
    private float[] _bands = [];
    private float[] _fadeFrom = [];
    private long? _fadeStartedAt;
    private bool _resumeSignalSeen;

    public BroadcastPlayback Playback { get; private set; }
    public ReadOnlySpan<float> Bands => _bands;

    public bool SetPlayback(BroadcastPlayback playback, long now)
    {
        if (Playback == playback)
            return false;

        Playback = playback;
        _bands.CopyTo(_fadeFrom, 0);
        _resumeSignalSeen = false;
        // Resume an interrupted fade even if the live source has no current bands.
        _fadeStartedAt = playback == BroadcastPlayback.Paused ||
            (playback == BroadcastPlayback.Playing && Array.Exists(_fadeFrom, static level => level > 0)) ? now : null;
        if (playback == BroadcastPlayback.Waiting)
            Array.Clear(_bands);
        return true;
    }

    public bool Update(ReadOnlySpan<float> levels, bool enabled, long now)
    {
        if (_bands.Length != levels.Length)
        {
            _bands = new float[levels.Length];
            var resizedFade = new float[levels.Length];
            for (int band = 0; band < resizedFade.Length && _fadeFrom.Length != 0; band++)
            {
                int first = band * _fadeFrom.Length / resizedFade.Length;
                int end = Math.Max(first + 1, (band + 1) * _fadeFrom.Length / resizedFade.Length);
                for (int index = first; index < end; index++)
                    resizedFade[band] = Math.Max(resizedFade[band], _fadeFrom[index]);
            }
            _fadeFrom = resizedFade;
        }

        if (!enabled || Playback == BroadcastPlayback.Waiting)
        {
            Array.Clear(_bands);
            Array.Clear(_fadeFrom);
            _fadeStartedAt = null;
            _resumeSignalSeen = false;
            return false;
        }

        var pausing = Playback == BroadcastPlayback.Paused;
        if (!pausing && !_resumeSignalSeen)
        {
            foreach (var level in levels)
            {
                if (level <= 0)
                    continue;

                // An interrupted pause can decay before the actual audio becomes available.
                UpdateFade(levels, fadeToSilence: true, ResumeFadeSeconds, now);
                _bands.CopyTo(_fadeFrom, 0);
                _fadeStartedAt = now;
                _resumeSignalSeen = true;
                break;
            }
        }

        return UpdateFade(levels, pausing || !_resumeSignalSeen, pausing ? PauseFadeSeconds : ResumeFadeSeconds, now);
    }

    private bool UpdateFade(ReadOnlySpan<float> levels, bool fadeToSilence, double seconds, long now)
    {
        if (_fadeStartedAt is not { } startedAt)
            return false;

        var progress = Math.Clamp(Stopwatch.GetElapsedTime(startedAt, now).TotalSeconds / seconds, 0, 1);
        var mix = (float)(progress * progress * (3 - 2 * progress));
        var hasLevels = false;
        for (var index = 0; index < _bands.Length; index++)
        {
            var target = fadeToSilence ? 0 : levels[index];
            _bands[index] = _fadeFrom[index] * (1 - mix) + target * mix;
            hasLevels |= _bands[index] > 0;
        }

        return progress < 1 && (!fadeToSilence || hasLevels);
    }
}
