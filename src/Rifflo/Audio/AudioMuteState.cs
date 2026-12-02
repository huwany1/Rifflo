namespace Rifflo.Audio;

internal sealed class AudioMuteState(Action<bool> changed)
{
    private readonly object gate = new();
    private bool? lastMute;
    private long notificationRevision;

    public long BeginRead()
    {
        lock (gate)
            return notificationRevision;
    }

    public bool CompleteRead(long revision, bool muted)
    {
        lock (gate)
        {
            // A poll can recover missed events. Prefer a notification that arrived during the read.
            if (revision == notificationRevision)
                lastMute = muted;
            return lastMute ?? muted;
        }
    }

    public void Notify(float volume, bool muted)
    {
        bool next = muted || volume == 0;
        bool needsRefresh;
        lock (gate)
        {
            notificationRevision++;
            needsRefresh = lastMute != next;
            lastMute = next;
        }
        if (needsRefresh)
            changed(next);
    }
}
