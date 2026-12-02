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
            // Replace the destination entry while retaining our new handle. Opening the destination for
            // writing could truncate another file reached through a hard link or symbolic link.
            await PublishAsync(sibling, path).ConfigureAwait(false);
            temporary = null;
            await using var stream = new StreamWriter(file, leaveOpen: true) { AutoFlush = true };
            await foreach (var item in events.Reader.ReadAllAsync().ConfigureAwait(false))
                await stream.WriteLineAsync(JsonSerializer.Serialize(item, Json)).ConfigureAwait(false);
            if (Volatile.Read(ref stoppedEvent) is { } stopped)
                await stream.WriteLineAsync(JsonSerializer.Serialize(stopped, Json)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            events.Writer.TryComplete();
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

    private static async Task PublishAsync(string temporary, string destination)
    {
        for (var delay = 25; ; delay *= 2)
        {
            try
            {
                File.Move(temporary, destination, overwrite: true);
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && delay <= 100 &&
                error.HResult is WindowsAccessDenied or WindowsSharingViolation)
            {
                // A reader may still have the preceding trace open while the new instance starts.
                await Task.Delay(delay).ConfigureAwait(false);
            }
        }
    }
}
