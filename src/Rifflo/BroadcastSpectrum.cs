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

    public BroadcastPlayback Playback { get; private set; }
    public ReadOnlySpan<float> Bands => _bands;

    public bool SetPlayback(BroadcastPlayback playback, long now)
    {
        if (Playback == playback)
            return false;

        Playback = playback;
        _bands.CopyTo(_fadeFrom, 0);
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
            return false;
        }

        if (Playback == BroadcastPlayback.Playing && _fadeStartedAt is null)
        {
            foreach (var level in levels)
            {
                if (level <= 0)
                    continue;
                _fadeStartedAt = now;
                break;
            }
        }

        if (_fadeStartedAt is not { } startedAt)
            return false;

        var pausing = Playback == BroadcastPlayback.Paused;
        var progress = Math.Clamp(Stopwatch.GetElapsedTime(startedAt, now).TotalSeconds /
            (pausing ? PauseFadeSeconds : ResumeFadeSeconds), 0, 1);
        var mix = (float)(progress * progress * (3 - 2 * progress));
        var hasLevels = false;
        for (var index = 0; index < _bands.Length; index++)
        {
            var target = pausing ? 0 : levels[index];
            _bands[index] = _fadeFrom[index] * (1 - mix) + target * mix;
            hasLevels |= _bands[index] > 0;
        }

        return progress < 1 && (!pausing || hasLevels);
    }
}
