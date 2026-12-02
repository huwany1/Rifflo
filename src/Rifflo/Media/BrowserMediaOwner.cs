using System.Diagnostics;

namespace Rifflo.Media;

internal sealed class BrowserMediaOwner(uint processId, long createdAt, nint windowHandle, string? imagePath = null)
{
    private long validUntil;
    private int revoked;

    public uint ProcessId { get; } = processId;
    public long CreatedAt { get; } = createdAt;
    public nint WindowHandle { get; } = windowHandle;
    public string? ImagePath { get; } = imagePath;
    public bool IsCurrent => Volatile.Read(ref revoked) == 0 && Stopwatch.GetTimestamp() < Volatile.Read(ref validUntil);

    public void Renew(long expiresAt) => Volatile.Write(ref validUntil, expiresAt);
    public void Revoke() => Volatile.Write(ref revoked, 1);
}
