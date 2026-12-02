namespace Rifflo.Audio;

internal sealed class AudioMuteState(Action changed)
{
    private const int Unknown = 0;
    private const int Audible = 1;
    private const int Muted = 2;
    private int state;

    public void Initialize(bool muted)
    {
        // A callback may have arrived while the initial COM snapshot was being read.
        Interlocked.CompareExchange(ref state, muted ? Muted : Audible, Unknown);
    }

    public void Notify(float volume, bool muted)
    {
        int next = muted || volume == 0 ? Muted : Audible;
        if (Interlocked.Exchange(ref state, next) != next)
            changed();
    }
}
