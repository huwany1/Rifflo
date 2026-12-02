using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Rifflo.Media;
using Windows.Foundation;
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

    public static async Task RejectInconsistentEvidence()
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
        ambiguous.Complete(202);
        await fixture.WaitFor(state => state.BrowserOwnerProbeStatus == "PublicEdgeSelectionChanged" && state.BrowserOwner is null);
        Require(!owner.IsCurrent, "An ambiguous public selection must revoke existing owner references.");

        fixture.SessionManager.GetSessionList = null;
        var mismatch = await provider.NextCall();
        mismatch.Complete(202, "Mismatched track");
        await fixture.WaitFor(state => state.BrowserOwnerProbeStatus == "PublicEdgeMetadataDiffers" && state.BrowserOwner is null);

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
        string nativeTitle = EdgeTitle;
        WindowsNowPlayingEdge.ReadProvider = (_, _) =>
        {
            if (stable.Started.Task.IsCompleted)
                renewedDuringRead.TrySetResult();
            return (new(Volatile.Read(ref nativeTitle), "", 101, 101, 1, @"C:\Edge\msedge.exe"), "NowPlayingOwnerVerified");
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

            changed.Complete(new(nextTitle));
            await fixture.WaitFor(state => state is { Title: nextTitle, BrowserOwner: null });
            Require(!owner.IsCurrent, "A newly read title must immediately revoke the old owner.");
            Volatile.Write(ref nativeTitle, nextTitle);
            await fixture.WaitFor(state => state.BrowserOwner is { IsCurrent: true });

            edge.SetMetadata(reconnected);
            Volatile.Write(ref registrationAvailable, 1);
            await reconnected.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            reconnected.Complete(new(nextTitle));
            await fixture.WaitFor(state => state.BrowserOwner is { IsCurrent: true });
            owner = fixture.State.BrowserOwner!;

            edge.ChangeMetadata(notified);
            await notified.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Require(!owner.IsCurrent, "A provider notification must revoke ownership before its properties read finishes.");
            notified.Complete(new(nextTitle));
            await fixture.WaitFor(state => state.BrowserOwner is { IsCurrent: true });
        }
        finally { WindowsNowPlayingEdge.ReadProvider = null; }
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
            return (call.Result.Task.WaitAsync(token).GetAwaiter().GetResult(), "NowPlayingOwnerVerified");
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
        public TaskCompletionSource<EdgeNowPlaying> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete(uint processId, string title = EdgeTitle) =>
            Result.SetResult(new(title, "", processId, processId, 1, @"C:\Edge\msedge.exe"));
    }
}
