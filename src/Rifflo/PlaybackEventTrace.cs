using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using Rifflo.Settings;

namespace Rifflo;

internal sealed class PlaybackEventTrace
{
    private const int WindowsAccessDenied = unchecked((int)0x80070005);
    private const int WindowsSharingViolation = unchecked((int)0x80070020);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Channel<object> events = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task writer;
    private object? stoppedEvent;

    internal PlaybackEventTrace(string path) => writer = Task.Run(() => WriteEventsAsync(path));

    public void Write<T>(T item) where T : class => events.Writer.TryWrite(item);

    public Task StopAsync(bool workersStopped)
    {
        var stopped = new { Kind = "AppStopped", StopwatchTimestamp = Stopwatch.GetTimestamp(), WorkersStopped = workersStopped };
        if (Interlocked.CompareExchange(ref stoppedEvent, stopped, null) is null)
            events.Writer.TryComplete();
        return writer;
    }

    private async Task WriteEventsAsync(string path)
    {
        string? temporary = null;
        try
        {
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(SettingsStore.DirectoryAccessPath(directory));
            var sibling = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            await using var file = new FileStream(sibling, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
            temporary = sibling;
            using var cancelWriting = new CancellationTokenSource();
            var writing = StreamEventsAsync(file, cancelWriting.Token);
            var publication = PublishAsync(sibling, path, writing);
            if (await Task.WhenAny(publication, writing).ConfigureAwait(false) == publication && publication.IsFaulted)
                cancelWriting.Cancel();

            try
            {
                await publication.ConfigureAwait(false);
                temporary = null;
            }
            finally
            {
                try { await writing.ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancelWriting.IsCancellationRequested) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            events.Writer.TryComplete();
            while (events.Reader.TryRead(out _)) { }
            Debug.WriteLine(error);
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Debug.WriteLine(error); }
            }
        }
    }

    private async Task StreamEventsAsync(FileStream file, CancellationToken cancellation)
    {
        await using var stream = new StreamWriter(file, leaveOpen: true) { AutoFlush = true };
        await foreach (var item in events.Reader.ReadAllAsync(cancellation).ConfigureAwait(false))
            await stream.WriteLineAsync(JsonSerializer.Serialize(item, Json).AsMemory(), cancellation).ConfigureAwait(false);
        if (Volatile.Read(ref stoppedEvent) is { } stopped)
            await stream.WriteLineAsync(JsonSerializer.Serialize(stopped, Json).AsMemory(), cancellation).ConfigureAwait(false);
    }

    private static async Task PublishAsync(string temporary, string destination, Task writing)
    {
        var delay = 25;
        var retriedWithoutSharingConflict = false;
        while (true)
        {
            try
            {
                // Replace the named entry while retaining our own open handle. The destination may
                // be linked to another file and must never be truncated in place.
                File.Move(temporary, destination, overwrite: true);
                return;
            }
            catch (Exception error) when (!writing.IsCompleted && OperatingSystem.IsWindows() &&
                error.HResult is WindowsAccessDenied or WindowsSharingViolation)
            {
                if (error.HResult == WindowsSharingViolation || DestinationIsHeldOpen(destination))
                {
                    retriedWithoutSharingConflict = false;
                    // Finishing the trace wakes the publisher for one final attempt without a retry delay.
                    await Task.WhenAny(writing, Task.Delay(delay)).ConfigureAwait(false);
                    delay = Math.Min(delay * 2, 1000);
                }
                else if (!retriedWithoutSharingConflict)
                {
                    // The handle may have closed between the failed move and our probe.
                    retriedWithoutSharingConflict = true;
                }
                else
                {
                    throw;
                }
            }
        }
    }

    private static bool DestinationIsHeldOpen(string destination)
    {
        // An overwrite can report access denied even when the original file has ordinary permissions.
        try
        {
            if ((File.GetAttributes(destination) & (FileAttributes.ReadOnly | FileAttributes.Directory)) != 0)
                return false;

            using var probe = File.OpenHandle(destination, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException error) when (error.HResult == WindowsSharingViolation) { return true; }
        catch (Exception unavailable) when (unavailable is IOException or UnauthorizedAccessException) { return false; }
    }
}
