using System.Runtime.CompilerServices;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Properties = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

// Match only the surface MediaMonitor calls. These controllable operations exercise
// the real selection worker, but do not claim to simulate Windows or the private Edge service.
namespace Windows.Foundation
{
    internal delegate void TypedEventHandler<in TSender, in TArgs>(TSender sender, TArgs args);

    internal interface IAsyncOperation<T>
    {
        Task<T> AsTask(CancellationToken token = default);
        TaskAwaiter<T> GetAwaiter();
        void Cancel();
    }

    internal sealed class Operation<T> : IAsyncOperation<T>
    {
        private readonly TaskCompletionSource<T> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int cancelCalls;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? OnCancel { get; init; }
        public int CancelCalls => Volatile.Read(ref cancelCalls);
        public void Complete(T result) => completion.SetResult(result);
        public void TryComplete(T result) => completion.TrySetResult(result);
        public void Fail(Exception error) => completion.SetException(error);

        public void Cancel()
        {
            Interlocked.Increment(ref cancelCalls);
            // Cancellation need not cause the pending operation to return.
            OnCancel?.Invoke();
        }

        public Task<T> AsTask(CancellationToken token = default)
        {
            Started.TrySetResult();
            return completion.Task.WaitAsync(token);
        }

        public TaskAwaiter<T> GetAwaiter() => AsTask().GetAwaiter();

        public static Operation<T> Ready(T result)
        {
            var operation = new Operation<T>();
            operation.Complete(result);
            return operation;
        }
    }
}

namespace Windows.Media.Control
{
    using Windows.Foundation;

    internal sealed class SessionsChangedEventArgs;
    internal sealed class CurrentSessionChangedEventArgs;
    internal sealed class PlaybackInfoChangedEventArgs;
    internal sealed class MediaPropertiesChangedEventArgs;
    internal enum GlobalSystemMediaTransportControlsSessionPlaybackStatus { Closed, Opened, Changing, Stopped, Playing, Paused }
    internal sealed record GlobalSystemMediaTransportControlsSessionPlaybackInfo(PlaybackStatus PlaybackStatus);
    internal sealed record GlobalSystemMediaTransportControlsSessionMediaProperties(string Title, string Artist = "",
        string AlbumTitle = "", int TrackNumber = 0);

    internal sealed class GlobalSystemMediaTransportControlsSession(string title, string? appId = "Fixture.Player")
    {
        private IAsyncOperation<Properties> operation = Operation<Properties>.Ready(new(title));
        private TypedEventHandler<Session, PlaybackInfoChangedEventArgs>? playbackInfoChanged;
        private TypedEventHandler<Session, MediaPropertiesChangedEventArgs>? mediaPropertiesChanged;
        private int sourceReads;

        public string? AppId { get; set; } = appId;
        public bool FailSourceRead { get; set; }
        public IAsyncOperation<Properties> InitialMetadata { init => operation = value; }
        public Action? BeforeReadMetadata { get; set; }
        public Action? BeforeSubscribePlayback { get; set; }
        public Action? BeforeSubscribeMetadata { get; set; }
        public PlaybackStatus Status { get; set; } = PlaybackStatus.Playing;
        public Func<GlobalSystemMediaTransportControlsSessionPlaybackInfo?>? ReadPlayback { get; set; }
        public int SourceReads => Volatile.Read(ref sourceReads);

        public string? SourceAppUserModelId
        {
            get
            {
                Interlocked.Increment(ref sourceReads);
                return FailSourceRead ? throw new InvalidOperationException("AUMID unavailable") : AppId;
            }
        }

        public event TypedEventHandler<Session, PlaybackInfoChangedEventArgs>? PlaybackInfoChanged
        {
            add
            {
                BeforeSubscribePlayback?.Invoke();
                playbackInfoChanged += value;
            }
            remove => playbackInfoChanged -= value;
        }

        public event TypedEventHandler<Session, MediaPropertiesChangedEventArgs>? MediaPropertiesChanged
        {
            add
            {
                BeforeSubscribeMetadata?.Invoke();
                mediaPropertiesChanged += value;
            }
            remove => mediaPropertiesChanged -= value;
        }

        public int SubscriptionCount => (playbackInfoChanged?.GetInvocationList().Length ?? 0) +
            (mediaPropertiesChanged?.GetInvocationList().Length ?? 0);
        public GlobalSystemMediaTransportControlsSessionPlaybackInfo? GetPlaybackInfo() => ReadPlayback is { } read ? read() : new(Status);
        public IAsyncOperation<Properties> TryGetMediaPropertiesAsync()
        {
            var current = Volatile.Read(ref operation);
            BeforeReadMetadata?.Invoke();
            return current;
        }
        public void NotifyPlayback() => playbackInfoChanged?.Invoke(this, new());

        public Action CapturePlaybackEvent()
        {
            var notified = playbackInfoChanged;
            return () => notified?.Invoke(this, new());
        }

        public Action CaptureMetadataEvent()
        {
            var notified = mediaPropertiesChanged;
            return () => notified?.Invoke(this, new());
        }

        public void ChangeMetadata(IAsyncOperation<Properties> next)
        {
            SetMetadata(next);
            mediaPropertiesChanged?.Invoke(this, new());
        }

        public void SetMetadata(IAsyncOperation<Properties> next) => Volatile.Write(ref operation, next);
    }

    internal sealed class GlobalSystemMediaTransportControlsSessionManager
    {
        public static Manager Instance { get; set; } = null!;
        public required IReadOnlyList<Session> Sessions { get; init; }
        public required Session Current { get; set; }
        public Func<IAsyncOperation<Manager>>? Request { get; set; }
        public Func<IReadOnlyList<Session>>? GetSessionList { get; set; }
        public Func<Session>? GetCurrent { get; set; }
        public static IAsyncOperation<Manager> RequestAsync() => Instance.Request?.Invoke() ?? Operation<Manager>.Ready(Instance);
        public IReadOnlyList<Session> GetSessions() => GetSessionList?.Invoke() ?? Sessions;
        public Session GetCurrentSession() => GetCurrent?.Invoke() ?? Current;
        public event Action<Manager, SessionsChangedEventArgs>? SessionsChanged;
        public event Action<Manager, CurrentSessionChangedEventArgs>? CurrentSessionChanged;
        public int SubscriptionCount => (SessionsChanged?.GetInvocationList().Length ?? 0) +
            (CurrentSessionChanged?.GetInvocationList().Length ?? 0);
        public void NotifySessions() => SessionsChanged?.Invoke(this, new());

        public void ChangeCurrent(Session current)
        {
            Current = current;
            CurrentSessionChanged?.Invoke(this, new());
        }
    }
}

namespace Rifflo.Media
{
    internal sealed class WindowsNowPlayingEdge
    {
        private static Func<WindowsNowPlayingEdge, string, (EdgeNowPlaying? Playback, string Status)>? readProvider;

        public static Func<WindowsNowPlayingEdge, string, (EdgeNowPlaying? Playback, string Status)>? ReadProvider
        {
            get => Volatile.Read(ref readProvider);
            set => Volatile.Write(ref readProvider, value);
        }

        public static bool IsAvailable => ReadProvider is not null;
        public string LastProbeStatus { get; private set; } = "";

        public EdgeNowPlaying? Read(string source)
        {
            var (playback, status) = ReadProvider?.Invoke(this, source) ?? (null, "UnsupportedNowPlayingVersion");
            LastProbeStatus = status;
            return playback;
        }
    }

    internal sealed record EdgeNowPlaying(string Title, string Artist, uint ProcessId, long CreatedAt, nint WindowHandle, string ImagePath,
        ProcessGeneration Generation = default);
}
