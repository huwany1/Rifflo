using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Rifflo.Obs;

// The loopback endpoint accepts only header-only GET requests for its page and WebSocket.
internal sealed class ObsHttpRequest(string path, Dictionary<string, string> headers)
{
    private const int MaximumHeaderBytes = 8192;
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    public string Path { get; } = path;
    public string? Host => headers.GetValueOrDefault("Host");

    public bool TryAcceptWebSocket(string origin, out string accept)
    {
        accept = "";
        if (!string.Equals(headers.GetValueOrDefault("Upgrade"), "websocket", StringComparison.OrdinalIgnoreCase)
            || headers.GetValueOrDefault("Connection")?.Split(',').Any(
                token => token.Trim().Equals("Upgrade", StringComparison.OrdinalIgnoreCase)) != true
            || headers.GetValueOrDefault("Origin") != origin
            || headers.GetValueOrDefault("Sec-WebSocket-Version") != "13"
            || !headers.TryGetValue("Sec-WebSocket-Key", out var key))
            return false;

        Span<byte> nonce = stackalloc byte[16];
        if (!Convert.TryFromBase64String(key, nonce, out var length) || length != nonce.Length)
            return false;

        accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketGuid)));
        return true;
    }

    public static async Task<ObsHttpRequest?> ReadAsync(Stream stream, CancellationToken cancellation)
    {
        var buffer = new byte[MaximumHeaderBytes];
        var used = 0;
        while (used < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(used), cancellation);
            if (read == 0)
                return null;

            var searchStart = Math.Max(0, used - 3);
            used += read;
            var terminator = buffer.AsSpan(searchStart, used - searchStart).IndexOf("\r\n\r\n"u8);
            if (terminator >= 0)
            {
                var headerLength = searchStart + terminator;
                return headerLength + 4 == used ? Parse(Encoding.ASCII.GetString(buffer, 0, headerLength)) : null;
            }
        }
        return null;
    }

    private static ObsHttpRequest? Parse(string header)
    {
        var lines = header.Split("\r\n", StringSplitOptions.None);
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request[0] != "GET" || request[2] != "HTTP/1.1")
            return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.AsSpan(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !headers.TryAdd(line[..colon], line[(colon + 1)..].Trim()))
                return null;
        }

        if (headers.ContainsKey("Transfer-Encoding") || headers.GetValueOrDefault("Content-Length", "0") != "0")
            return null;

        return new ObsHttpRequest(request[1].Split('?', 2)[0], headers);
    }
}
