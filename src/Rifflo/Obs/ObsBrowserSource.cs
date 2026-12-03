using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

namespace Rifflo.Obs;

internal sealed class ObsBrowserSource : IDisposable
{
    public const int Port = 47831;
    public const int Width = 640;
    public const int Height = 128;
    public const string Url = "http://127.0.0.1:47831/";
    internal const int FrameBytes = Width * Height * 4;
    internal const int MaximumFrameConnections = 8;
    private const int MaximumConnections = MaximumFrameConnections + 4;
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(5);
    private static readonly byte[] PageResponse = LoadResourceResponse("BrowserSource.html", "text/html",
        "X-Rifflo-Obs-Shell: 1\r\n"
        + "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; "
        + "connect-src 'self' ws://127.0.0.1:*; worker-src 'self'; frame-ancestors 'none'\r\n");
    private static readonly byte[] WorkerResponse = LoadResourceResponse("OfflineWorker.js", "text/javascript");
    private const string ReadinessHeaders = "HTTP/1.1 204 No Content\r\nX-Rifflo-Obs-Ready: 1\r\nConnection: close\r\n"
        + "Cache-Control: no-store\r\nX-Rifflo-Obs-Frame-Available: ";
    private static readonly byte[] ReadyResponse = Encoding.ASCII.GetBytes(ReadinessHeaders + "1\r\n\r\n");
    private static readonly byte[] SaturatedReadyResponse = Encoding.ASCII.GetBytes(ReadinessHeaders + "0\r\n\r\n");
    private static readonly byte[] NotFoundResponse = "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
    private static readonly byte[] BusyResponse = "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _worker;
    private readonly object _frameLock = new();
    private readonly byte[] _latest = GC.AllocateUninitializedArray<byte>(FrameBytes);
    private TaskCompletionSource _frameChanged = NewFrameSignal();
    private long _version;
    private bool _hasFrame;
    private int _frameConnectionCount;
    private int _subscriberCount;
    private int _disposed;

    public ObsBrowserSource(int port = Port)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            _listener.Start(MaximumConnections);
        }
        catch
        {
            _listener.Stop();
            _shutdown.Dispose();
            throw;
        }

        var endpoint = (IPEndPoint)_listener.LocalEndpoint;
        Address = $"http://{endpoint}/";
        _worker = Task.Run(AcceptConnectionsAsync);
    }

    public string Address { get; }
    public bool HasSubscribers => Volatile.Read(ref _subscriberCount) != 0;

    // Raised on a worker thread when the first client subscribes or the last client leaves.
    public event Action? SubscriberDemandChanged;

    public void PublishFrame(ReadOnlySpan<byte> premultipliedBgra)
    {
        if (premultipliedBgra.Length != FrameBytes)
            throw new ArgumentException($"Expected {FrameBytes} bytes in a {Width}×{Height} Pbgra32 frame.", nameof(premultipliedBgra));

        lock (_frameLock)
        {
            if (_subscriberCount == 0)
                return;

            premultipliedBgra.CopyTo(_latest);
            _hasFrame = true;
            _version++;
            _frameChanged.TrySetResult();
            _frameChanged = NewFrameSignal();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _shutdown.Cancel();
        try
        {
            _worker.GetAwaiter().GetResult();
        }
        finally
        {
            _listener.Stop();
            _shutdown.Dispose();
        }
    }

    private async Task AcceptConnectionsAsync()
    {
        var connections = new List<Task>(MaximumConnections);
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
                }
                catch (SocketException) when (!_shutdown.IsCancellationRequested)
                {
                    await Task.Delay(100, _shutdown.Token);
                    continue;
                }

                connections.RemoveAll(connection => connection.IsCompletedSuccessfully);
                if (connections.Count < MaximumConnections)
                    connections.Add(HandleConnectionAsync(client));
                else
                    client.Dispose();
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (SocketException) when (_shutdown.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(connections);
        }
    }

    private async Task HandleConnectionAsync(TcpClient client)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token))
        {
            try
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                timeout.CancelAfter(ClientTimeout);
                var request = await ObsHttpRequest.ReadAsync(stream, timeout.Token);
                var authority = new Uri(Address).Authority;
                if (request is null || request.Host != authority)
                    return;

                var response = request.Path switch
                {
                    "/" => PageResponse,
                    "/offline.js" => WorkerResponse,
                    "/ready" => Volatile.Read(ref _frameConnectionCount) < MaximumFrameConnections
                        ? ReadyResponse : SaturatedReadyResponse,
                    _ => null
                };
                if (response is not null)
                {
                    await stream.WriteAsync(response, timeout.Token);
                    return;
                }

                if (request.Path != "/frames" || !request.TryAcceptWebSocket("http://" + authority, out var accept))
                {
                    await stream.WriteAsync(NotFoundResponse, timeout.Token);
                    return;
                }

                // Keep capacity for page loads, offline worker updates and readiness checks.
                if (Interlocked.Increment(ref _frameConnectionCount) > MaximumFrameConnections)
                {
                    Interlocked.Decrement(ref _frameConnectionCount);
                    await stream.WriteAsync(BusyResponse, timeout.Token);
                    return;
                }

                try
                {
                    var upgrade = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                        + $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(upgrade), timeout.Token);
                    using var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, Timeout.InfiniteTimeSpan);
                    await StreamFramesAsync(socket, timeout);
                }
                finally
                {
                    Interlocked.Decrement(ref _frameConnectionCount);
                }
            }
            catch (Exception error) when (error is IOException or SocketException or WebSocketException or OperationCanceledException)
            {
                // A browser can leave while HTTP, WebSocket traffic or the timeout is in progress.
            }
        }
    }

    private async Task StreamFramesAsync(WebSocket socket, CancellationTokenSource timeout)
    {
        var message = new byte[8];
        if (!await ExpectMessageAsync(socket, message, "ready"u8.ToArray(), timeout.Token))
            return;

        // One latest frame for all clients and one fixed send buffer and credit per client.
        // A client acknowledges after painting. Slow clients therefore skip straight to the latest frame.
        var frame = GC.AllocateUninitializedArray<byte>(FrameBytes);
        var ping = "ping"u8.ToArray();
        var ack = "ack"u8.ToArray();
        long version = 0;
        Task<ValueWebSocketReceiveResult>? pendingMessage = null;
        try
        {
            ChangeSubscriberCount(1);
            while (!_shutdown.IsCancellationRequested)
            {
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                var changed = CopyLatestFrame(frame, ref version);
                if (changed is not null)
                {
                    // Read close messages while the image is idle. Keep the read for the next frame or heartbeat.
                    pendingMessage ??= socket.ReceiveAsync(message.AsMemory(), timeout.Token).AsTask();
                    try
                    {
                        await Task.WhenAny(changed, pendingMessage).WaitAsync(HeartbeatInterval, timeout.Token);
                        if (!pendingMessage.IsCompleted)
                            continue;
                    }
                    catch (TimeoutException) { }
                }

                timeout.CancelAfter(ClientTimeout);
                if (pendingMessage?.IsCompleted == true)
                {
                    if ((await pendingMessage).MessageType == WebSocketMessageType.Close)
                        await ReplyToCloseAsync(socket, timeout.Token);
                    break;
                }

                if (changed is null)
                    await socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, endOfMessage: true, timeout.Token);
                else
                    await socket.SendAsync(ping.AsMemory(), WebSocketMessageType.Text, endOfMessage: true, timeout.Token);

                var acknowledged = await ExpectMessageAsync(socket, message, ack, timeout.Token, pendingMessage);
                pendingMessage = null;
                if (!acknowledged)
                    break;
            }
        }
        finally
        {
            ChangeSubscriberCount(-1);
            if (pendingMessage is not null)
            {
                timeout.Cancel();
                await pendingMessage;
            }
        }
    }

    private Task? CopyLatestFrame(byte[] destination, ref long version)
    {
        lock (_frameLock)
        {
            if (!_hasFrame || version == _version)
                return _frameChanged.Task;

            _latest.CopyTo(destination, 0);
            version = _version;
            return null;
        }
    }

    private void ChangeSubscriberCount(int increment)
    {
        bool demandChanged;
        lock (_frameLock)
        {
            var previous = _subscriberCount;
            Volatile.Write(ref _subscriberCount, previous + increment);
            if (_subscriberCount == 0)
                _hasFrame = false;
            demandChanged = previous == 0 || _subscriberCount == 0;
        }

        if (demandChanged)
            SubscriberDemandChanged?.Invoke();
    }

    private static async Task<bool> ExpectMessageAsync(WebSocket socket, byte[] buffer, byte[] expected,
        CancellationToken cancellation, Task<ValueWebSocketReceiveResult>? pendingMessage = null)
    {
        var count = 0;
        while (true)
        {
            var result = pendingMessage is null
                ? await socket.ReceiveAsync(buffer.AsMemory(count), cancellation) : await pendingMessage;
            pendingMessage = null;
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await ReplyToCloseAsync(socket, cancellation);
                return false;
            }

            if (result.MessageType != WebSocketMessageType.Text || count + result.Count > expected.Length
                || !buffer.AsSpan(count, result.Count).SequenceEqual(expected.AsSpan(count, result.Count)))
                return false;

            count += result.Count;
            if (result.EndOfMessage)
                return count == expected.Length;
        }
    }

    private static Task ReplyToCloseAsync(WebSocket socket, CancellationToken cancellation) =>
        socket.CloseOutputAsync(socket.CloseStatus is null or WebSocketCloseStatus.Empty
            ? WebSocketCloseStatus.NormalClosure : socket.CloseStatus.Value, socket.CloseStatusDescription, cancellation);

    private static TaskCompletionSource NewFrameSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static byte[] LoadResourceResponse(string name, string mediaType, string additionalHeaders = "")
    {
        using var resource = typeof(ObsBrowserSource).Assembly.GetManifestResourceStream("Rifflo.Obs." + name)
            ?? throw new InvalidOperationException($"The embedded OBS browser resource {name} is missing.");
        var headers = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n" + $"Content-Type: {mediaType}; charset=utf-8\r\n"
            + $"Content-Length: {resource.Length.ToString(CultureInfo.InvariantCulture)}\r\n"
            + "Connection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n"
            + additionalHeaders + "\r\n");
        using var response = new MemoryStream();
        response.Write(headers);
        resource.CopyTo(response);
        return response.ToArray();
    }
}
