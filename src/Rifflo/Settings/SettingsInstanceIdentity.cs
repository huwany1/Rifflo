using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Rifflo.Settings;

internal static class SettingsInstanceIdentity
{
    internal const string DefaultName = @"Local\Rifflo.ebb9f26fd18a4bf091d3933224eee542";
    private const uint BackupSemantics = 0x02000000;
    private const int FileNotFound = 2;
    private const int PathNotFound = 3;
    private const int MaxLegacyPath = 260;

    internal static (string Name, string TrayName) Get(string path, string defaultPath)
    {
        var fallback = SettingsStore.InstanceIdentityPath(path);
        var defaultFallback = SettingsStore.InstanceIdentityPath(defaultPath);
        if (string.Equals(fallback, defaultFallback, StringComparison.OrdinalIgnoreCase))
            return (DefaultName, "Rifflo");

        var identity = ResolveDirectoryAliases(path, fallback);
        if (string.Equals(identity, ResolveDirectoryAliases(defaultPath, defaultFallback), StringComparison.OrdinalIgnoreCase))
            return (DefaultName, "Rifflo");

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToUpperInvariant())));
        return (DefaultName + "." + hash, $"Rifflo ({hash[..8]})");
    }

    private static string ResolveDirectoryAliases(string path, string fallback)
    {
        if (!OperatingSystem.IsWindows() || Path.EndsInDirectorySeparator(path))
            return fallback;

        // Save replaces the named file entry. Follow aliases in its parent directories only.
        for (var directory = Path.GetDirectoryName(path.AsSpan()); !directory.IsEmpty; directory = Path.GetDirectoryName(directory))
        {
            using var handle = CreateFile(NativePath(directory), 0, FileShare.ReadWrite | FileShare.Delete, 0,
                FileMode.Open, BackupSemantics, 0);
            if (handle.IsInvalid)
            {
                if (Marshal.GetLastPInvokeError() is not (FileNotFound or PathNotFound))
                    break;
                continue;
            }

            if (GetFinalDirectory(handle) is not { } finalDirectory)
                break;

            var suffixStart = directory.Length + (Path.EndsInDirectorySeparator(directory) ? 0 : 1);
            var resolved = Path.Join(finalDirectory.AsSpan(), path.AsSpan(suffixStart));
            return SettingsStore.InstanceIdentityPath(resolved);
        }

        return fallback;
    }

    private static string NativePath(ReadOnlySpan<char> directory)
    {
        var path = directory.ToString();
        if (path.Length < MaxLegacyPath || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;

        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    private static string? GetFinalDirectory(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(MaxLegacyPath);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length >= buffer.Capacity)
        {
            buffer.EnsureCapacity((int)length);
            length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        }

        return length > 0 && length < buffer.Capacity ? buffer.ToString() : null;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, nint securityAttributes,
        FileMode creationDisposition, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
}
