using System.Collections;
using System.Reflection;
using Rifflo.Media;
using Windows.Foundation;
using Properties = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;

internal static class MetadataCancellationChecks
{
    internal static async Task SerializeAfterReattachment()
    {
        var session = new Session("Original track");
        await using var fixture = new Fixture(session);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Operation<Properties> { OnCancel = () =>
        {
            firstEntered.TrySetResult();
            releaseFirst.Task.GetAwaiter().GetResult();
        } };
        var second = new Operation<Properties> { OnCancel = () => secondEntered.TrySetResult() };

        try
        {
            await fixture.Start();
            await fixture.WaitFor(state => state.Title == "Original track");
            session.ChangeMetadata(first);
            await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            fixture.SessionManager.GetSessionList = () => [];
            fixture.SessionManager.NotifySessions();
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await fixture.WaitFor(state => state.SessionId == 0);

            session.SetMetadata(second);
            fixture.SessionManager.GetSessionList = null;
            fixture.SessionManager.NotifySessions();
            await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            session.ChangeMetadata(Operation<Properties>.Ready(new("Returned track")));
            await fixture.WaitFor(state => state.Title == "Returned track");
            Require(await Task.WhenAny(secondEntered.Task, Task.Delay(500)) != secondEntered.Task,
                $"The reattached native wrapper must serialize calls to Cancel. First: {first.CancelCalls}, second: {second.CancelCalls}.");
            releaseFirst.TrySetResult();
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Require(first.CancelCalls == 1 && second.CancelCalls == 1, "Cancel each retired read once.");
        }
        finally
        {
            releaseFirst.TrySetResult();
            first.TryComplete(new("Obsolete track"));
            second.TryComplete(new("Obsolete track"));
        }
    }

    internal static async Task BoundDetachedBacklog()
    {
        var owners = Enumerable.Range(0, 4).Select(index => new Session($"Original {index}", $"Blocking.Player.{index}")).ToArray();
        await using var fixture = new Fixture(owners[0], owners[1..]);
        var releaseOne = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new List<Operation<Properties>>();
        var detached = new List<Operation<Properties>>();
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = new Operation<Properties> { OnCancel = () =>
        {
            activeEntered.TrySetResult();
            releaseRest.Task.GetAwaiter().GetResult();
        } };

        try
        {
            await fixture.Start();
            for (int index = 0; index < owners.Length; index++)
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = index == 0 ? releaseOne : releaseRest;
                var operation = new Operation<Properties> { OnCancel = () =>
                {
                    entered.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                } };
                blocked.Add(operation);
                await RetireRead(owners[index], operation, $"Blocking replacement {index}");
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            }

            for (int index = 0; index < 20; index++)
            {
                var wrapper = new Session($"New wrapper {index}", $"Churn.Player.{index}");
                await Attach(wrapper, $"New wrapper {index}");
                var operation = new Operation<Properties>();
                detached.Add(operation);
                await RetireRead(wrapper, operation, $"Retiring wrapper {index}");
            }

            var current = new Session("Current player", "Current.Player");
            await Attach(current, "Current player");
            await RetireRead(current, active, "Current caption");
            var field = typeof(MediaMonitor).GetField("deferredMetadataCancellations", BindingFlags.Instance | BindingFlags.NonPublic)!;
            int queued = ((ICollection)field.GetValue(fixture.Monitor)!).Count;
            Require(queued == 9, $"Only eight detached requests and the active request should wait. Queued: {queued}.");
            Require(detached.All(read => read.CancelCalls == 0) && active.CancelCalls == 0,
                "The four blocked cancellations must saturate the worker limit.");

            releaseOne.TrySetResult();
            await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Require(detached.All(read => read.CancelCalls == 0), "The released slot goes to the active registration before detached requests.");
        }
        finally
        {
            releaseOne.TrySetResult();
            releaseRest.TrySetResult();
            foreach (var read in blocked.Concat(detached).Append(active))
                read.TryComplete(new("Obsolete track"));
        }

        async Task Attach(Session wrapper, string title)
        {
            fixture.SessionManager.GetSessionList = () => [.. owners, wrapper];
            fixture.SessionManager.Current = wrapper;
            fixture.SessionManager.NotifySessions();
            await fixture.WaitFor(state => state.Title == title);
        }

        async Task RetireRead(Session wrapper, Operation<Properties> operation, string title)
        {
            fixture.SessionManager.ChangeCurrent(wrapper);
            wrapper.ChangeMetadata(operation);
            await operation.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            wrapper.ChangeMetadata(Operation<Properties>.Ready(new(title)));
            await fixture.WaitFor(state => state.Title == title);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
