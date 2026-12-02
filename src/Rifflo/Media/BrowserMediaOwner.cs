using System.Diagnostics;

namespace Rifflo.Media;

internal readonly record struct ProcessGeneration(ulong InterruptTime, ulong Sequence)
{
    public bool IsKnown => InterruptTime != 0 && Sequence != 0;
    public bool Predates(ulong boundary) => IsKnown && InterruptTime < boundary;
}

internal sealed class BrowserMediaOwner(uint processId, long createdAt, nint windowHandle, string? imagePath = null,
    ProcessGeneration generation = default)
{
    private long validUntil;
    private int revoked;

    public uint ProcessId { get; } = processId;
    public long CreatedAt { get; } = createdAt;
    public ProcessGeneration Generation { get; } = generation;
    public nint WindowHandle { get; } = windowHandle;
    public string? ImagePath { get; } = imagePath;
    public bool IsCurrent => Volatile.Read(ref revoked) == 0 && Stopwatch.GetTimestamp() < Volatile.Read(ref validUntil);

    public void Renew(long expiresAt) => Volatile.Write(ref validUntil, expiresAt);
    public void Revoke() => Volatile.Write(ref revoked, 1);
}
