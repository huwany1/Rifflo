using System.Diagnostics;
using Rifflo.Media;
using Windows.Foundation;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Properties = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

var tests = new (string Name, Func<Task> Check)[]
{
    ("Slow and late current metadata can recover, but obsolete results cannot overwrite it", CheckMetadata),
    ("A hung metadata read is canceled at a hard deadline without blocking media updates", CheckHardTimeout),
    ("Playback and session events restore a missing AUMID on the same wrapper", CheckSourceRecovery),
    ("The first completed title can restore the session AUMID without a further event", CheckFirstTitleRecoversSource),
    ("A current-session change alone can restore a missing AUMID and select its wrapper", CheckCurrentChangeRecoversSource),
    ("Superseded metadata cannot read or publish a newly available AUMID", CheckObsoleteMetadataDoesNotRecoverSource),
    ("A recovered Edge identity is counted with other Edge sessions and gates audio", CheckEdgeSourceRecovery)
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

    var obsolete = new Operation<Properties>();
    fixture.Session.ChangeMetadata(obsolete);
    await fixture.WaitFor(state => state is { Title: "", IsTransition: false, AudioEligible: false });
    fixture.Session.ChangeMetadata(Ready("Newer track"));
    await fixture.WaitFor(state => state.Title == "Newer track");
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
        fixture.Session.ChangeMetadata(Ready("Recovered track"));
        await fixture.WaitFor(state => state.Title == "Recovered track");
        Require(hung.CancelCalls == 1, "A cancellation still in progress is not repeated on recovery.");
    }
    finally { unblockCancellation.TrySetResult(); }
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

    public Fixture(Session session, Session? other = null)
    {
        Session = session;
        SessionManager = new() { Current = session, Sessions = other is null ? [session] : [session, other] };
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
