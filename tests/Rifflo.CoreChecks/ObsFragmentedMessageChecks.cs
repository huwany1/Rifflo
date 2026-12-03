using System.Net.WebSockets;
using Rifflo.Obs;

internal static class ObsFragmentedMessageChecks
{
    public static async Task VerifyAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cancellation = timeout.Token;
        using var source = new ObsBrowserSource(0);
        var address = new Uri(source.Address);
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        socket.Options.SetRequestHeader("Origin", address.GetLeftPart(UriPartial.Authority));
        await socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = "/frames" }.Uri, cancellation);

        await SendAsync(socket, "rea", endOfMessage: false, cancellation);
        await SendAsync(socket, "dy", endOfMessage: true, cancellation);
        var heartbeat = new byte[8];
        var ping = await socket.ReceiveAsync(heartbeat.AsMemory(), cancellation);
        Require(ping.MessageType == WebSocketMessageType.Text && ping.EndOfMessage &&
            heartbeat.AsSpan(0, ping.Count).SequenceEqual("ping"u8), "A fragmented ready message starts a subscription.");

        // At idle the server has already started the first receive when it sends its heartbeat.
        await SendAsync(socket, "a", endOfMessage: false, cancellation);
        await SendAsync(socket, "ck", endOfMessage: false, cancellation);
        await SendAsync(socket, "", endOfMessage: true, cancellation);

        var frame = new byte[ObsBrowserSource.FrameBytes];
        var received = new byte[frame.Length];
        frame[0] = 53;
        source.PublishFrame(frame);
        await ReadFrameAsync(socket, received, 53, cancellation);

        // The ordinary credit path must also accept an ACK split across fragments.
        await SendAsync(socket, "ac", endOfMessage: false, cancellation);
        await SendAsync(socket, "k", endOfMessage: true, cancellation);
        frame[0] = 75;
        source.PublishFrame(frame);
        await ReadFrameAsync(socket, received, 75, cancellation);

        // A recognizable prefix must not acknowledge a frame with trailing payload.
        await SendAsync(socket, "ack", endOfMessage: false, cancellation);
        await SendAsync(socket, "extra", endOfMessage: true, cancellation);
        while (source.HasSubscribers)
            await Task.Delay(1, cancellation);
    }

    private static Task SendAsync(ClientWebSocket socket, string value, bool endOfMessage, CancellationToken cancellation) =>
        socket.SendAsync(System.Text.Encoding.ASCII.GetBytes(value), WebSocketMessageType.Text, endOfMessage, cancellation);

    private static async Task ReadFrameAsync(ClientWebSocket socket, byte[] destination, byte marker, CancellationToken cancellation)
    {
        var length = 0;
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(destination.AsMemory(length), cancellation);
            length += result.Count;
            Require(result.MessageType == WebSocketMessageType.Binary && (result.EndOfMessage || length < destination.Length),
                "The server sends one binary frame after receiving the fragmented ACK.");
        } while (!result.EndOfMessage);
        Require(length == destination.Length && destination[0] == marker, "The frame carries the published marker.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
