using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Rifflo.Obs;

internal static class ObsBrowserSourceChecks
{
    public static async Task VerifyAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var cancellation = timeout.Token;
        using var source = new ObsBrowserSource(0);
        var address = new Uri(source.Address);
        Require(IPAddress.Parse(address.Host).Equals(IPAddress.Loopback), "Browser source binds the IPv4 loopback address.");
        try
        {
            using var duplicate = new ObsBrowserSource(address.Port);
            throw new InvalidOperationException("A second listener could bind the same address.");
        }
        catch (SocketException) { }

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var page = await http.GetStringAsync(address, cancellation);
        Require(page.Contains("id=\"output\" width=\"640\" height=\"128\""), "Offline page contains a native-sized canvas.");
        var worker = await http.GetStringAsync(new Uri(address, "offline.js"), cancellation);
        Require(worker.Contains("rifflo-obs-shell"), "Offline worker ships with the browser page.");
        using var readiness = await http.GetAsync(new Uri(address, "ready"), cancellation);
        Require(readiness.StatusCode == HttpStatusCode.NoContent && readiness.Headers.GetValues("X-Rifflo-Obs-Ready").Single() == "1"
            && readiness.Headers.GetValues("X-Rifflo-Obs-Frame-Available").Single() == "1",
            "The presenter can check service availability without a WebSocket handshake.");
        Require(!source.HasSubscribers, "Reading the page does not request WPF frames.");
        var triedForeignOrigin = false;
        try
        {
            using var foreign = await ConnectAsync(address, cancellation, "http://localhost.example");
        }
        catch (WebSocketException)
        {
            triedForeignOrigin = true;
        }
        Require(triedForeignOrigin && !source.HasSubscribers, "A foreign origin cannot subscribe.");

        using var slow = await ConnectAsync(address, cancellation);
        await WaitForAsync(() => source.HasSubscribers, cancellation);
        var input = new byte[ObsBrowserSource.FrameBytes];
        WriteMarker(input, 5);
        source.PublishFrame(input);
        input.AsSpan().Clear();
        await CheckFrameAsync(slow, expected: 5, cancellation);

        using var normal = await ConnectAsync(address, cancellation);
        await CheckFrameAsync(normal, expected: 5, cancellation);
        await AckAsync(normal, cancellation);

        var slowNext = CheckFrameAsync(slow, expected: 83, cancellation);
        var started = Stopwatch.StartNew();
        for (byte marker = 20; marker <= 83; marker++)
        {
            WriteMarker(input, marker);
            source.PublishFrame(input);
            await CheckFrameAsync(normal, marker, cancellation);
            await AckAsync(normal, cancellation);
        }
        var fastClientMs = started.Elapsed.TotalMilliseconds;
        Require(!slowNext.IsCompleted, "An unacknowledged client has no second frame queued.");
        await AckAsync(slow, cancellation);
        await slowNext;

        var churn = new Stopwatch();
        churn.Start();
        for (var attempt = 0; attempt < 12; attempt++)
        {
            using var reconnecting = await ConnectAsync(address, cancellation);
            await CheckFrameAsync(reconnecting, expected: 83, cancellation);
            await CloseAsync(reconnecting, cancellation);
        }
        var reconnectMs = churn.Elapsed.TotalMilliseconds;

        var extra = new List<ClientWebSocket>();
        try
        {
            for (var index = 2; index < ObsBrowserSource.MaximumFrameConnections; index++)
            {
                var connection = await ConnectAsync(address, cancellation);
                extra.Add(connection);
                await CheckFrameAsync(connection, expected: 83, cancellation);
            }
            var refused = false;
            try
            {
                using var overflow = await ConnectAsync(address, cancellation);
            }
            catch (WebSocketException)
            {
                refused = true;
            }
            Require(refused, "Connections above the server's frame client limit are refused.");
            Require(await http.GetStringAsync(address, cancellation) == page,
                "The OBS page remains available when all frame slots are occupied.");
            Require(await http.GetStringAsync(new Uri(address, "offline.js"), cancellation) == worker,
                "The offline worker remains available when all frame slots are occupied.");
            using var busyReadiness = await http.GetAsync(new Uri(address, "ready"), cancellation);
            Require(busyReadiness.StatusCode == HttpStatusCode.NoContent &&
                busyReadiness.Headers.GetValues("X-Rifflo-Obs-Ready").Single() == "1" &&
                busyReadiness.Headers.GetValues("X-Rifflo-Obs-Frame-Available").Single() == "0",
                "The OBS readiness check reports that all frame slots are occupied.");
        }
        finally
        {
            foreach (var connection in extra)
                connection.Dispose();
        }

        started.Restart();
        source.Dispose();
        Require(!source.HasSubscribers, "Disposal stops all subscriptions.");
        using var restarted = new ObsBrowserSource(address.Port);
        var rebindMs = started.Elapsed.TotalMilliseconds;
        Require(restarted.Address == source.Address, "The browser address is stable across service restarts.");

        using var afterRestart = await ConnectAsync(address, cancellation);
        await WaitForAsync(() => restarted.HasSubscribers, cancellation);
        WriteMarker(input, 29);
        restarted.PublishFrame(input);
        await CheckFrameAsync(afterRestart, expected: 29, cancellation);
        await CloseAsync(afterRestart, cancellation);
        await WaitForAsync(() => !restarted.HasSubscribers, cancellation);

        await CheckClosedSlotReopensAsync(cancellation);

        Console.WriteLine($"    OBS transport: 64 frames while one client held its ACK in {fastClientMs:F0} ms; "
            + $"12 static reconnects in {reconnectMs:F0} ms; dispose and same-port rebind in {rebindMs:F0} ms.");
    }

    private static async Task CheckClosedSlotReopensAsync(CancellationToken cancellation)
    {
        using var source = new ObsBrowserSource(0);
        var address = new Uri(source.Address);
        var clients = new List<ClientWebSocket>();
        try
        {
            var frame = new byte[ObsBrowserSource.FrameBytes];
            WriteMarker(frame, 37);
            for (var index = 0; index < ObsBrowserSource.MaximumFrameConnections; index++)
            {
                var client = await ConnectAsync(address, cancellation);
                clients.Add(client);
                if (index == 0)
                {
                    await WaitForAsync(() => source.HasSubscribers, cancellation);
                    source.PublishFrame(frame);
                }

                await CheckFrameAsync(client, expected: 37, cancellation);
                await AckAsync(client, cancellation);
            }

            await Task.Delay(45, cancellation);
            await clients[^1].CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellation);
            await Task.Delay(160, cancellation);

            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var readiness = await http.GetAsync(new Uri(address, "ready"), cancellation);
            Require(readiness.Headers.GetValues("X-Rifflo-Obs-Frame-Available").Single() == "1",
                "The OBS readiness check reports the newly freed frame slot.");
            using var replacement = await ConnectAsync(address, cancellation);
            await CheckFrameAsync(replacement, expected: 37, cancellation);
        }
        finally
        {
            foreach (var client in clients)
                client.Dispose();
        }
    }

    private static async Task<ClientWebSocket> ConnectAsync(Uri address, CancellationToken cancellation, string? origin = null)
    {
        var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        socket.Options.SetRequestHeader("Origin", origin ?? address.GetLeftPart(UriPartial.Authority));
        try
        {
            await socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = "/frames" }.Uri, cancellation);
            await socket.SendAsync("ready"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, cancellation);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task CheckFrameAsync(ClientWebSocket socket, byte expected, CancellationToken cancellation)
    {
        var frame = new byte[ObsBrowserSource.FrameBytes];
        while (true)
        {
            var length = 0;
            ValueWebSocketReceiveResult fragment;
            do
            {
                fragment = await socket.ReceiveAsync(frame.AsMemory(length), cancellation);
                length += fragment.Count;
                Require(length < frame.Length || fragment.EndOfMessage, "The WebSocket frame fits the fixed canvas.");
            } while (!fragment.EndOfMessage);

            if (fragment.MessageType == WebSocketMessageType.Text && frame.AsSpan(0, length).SequenceEqual("ping"u8))
            {
                await AckAsync(socket, cancellation);
                continue;
            }

            Require(fragment.MessageType == WebSocketMessageType.Binary && length == frame.Length
                && frame[0] == expected && frame[1] == 17 && frame[2] == 93 && frame[3] == 160
                && frame[^4] == expected, $"Expected current Pbgra32 frame {expected}.");
            return;
        }
    }

    private static Task AckAsync(ClientWebSocket socket, CancellationToken cancellation) =>
        socket.SendAsync("ack"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, cancellation);

    private static async Task CloseAsync(ClientWebSocket socket, CancellationToken cancellation)
    {
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellation);
        var buffer = new byte[64];
        try
        {
            while ((await socket.ReceiveAsync(buffer.AsMemory(), cancellation)).MessageType != WebSocketMessageType.Close) { }
        }
        catch (WebSocketException)
        {
            // The service disposes the connection when it receives close instead of sending another frame.
        }
    }

    private static void WriteMarker(byte[] frame, byte marker)
    {
        frame[0] = marker;
        frame[1] = 17;
        frame[2] = 93;
        frame[3] = 160;
        frame[^4] = marker;
        frame[^1] = 160;
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken cancellation)
    {
        while (!condition())
            await Task.Delay(10, cancellation);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
