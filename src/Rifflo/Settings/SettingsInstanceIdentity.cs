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
    private const uint FileCaseSensitiveInfo = 23;
    private const uint CaseSensitiveDirectory = 1;
    private const int FileNotFound = 2;
    private const int PathNotFound = 3;
    private const int MaxLegacyPath = 260;

    internal static (string Name, string TrayName) Get(string path, string defaultPath)
    {
        if (path == defaultPath)
            return (DefaultName, "Rifflo");

        var identity = ResolveIdentityPath(path);
        if (identity == ResolveIdentityPath(defaultPath))
            return (DefaultName, "Rifflo");

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return (DefaultName + "." + hash, $"Rifflo ({hash[..8]})");
    }

    private static string ResolveIdentityPath(string path)
    {
        if (OperatingSystem.IsWindows() && !Path.EndsInDirectorySeparator(path))
        {
            // Save replaces the named file entry. Follow aliases in its parent directories only.
            for (var directory = Path.GetDirectoryName(path.AsSpan()); !directory.IsEmpty; directory = Path.GetDirectoryName(directory))
            {
                using var handle = OpenDirectory(directory);
                if (handle.IsInvalid)
                {
                    if (Marshal.GetLastPInvokeError() is not (FileNotFound or PathNotFound))
                        break;
                    continue;
                }

                if (GetFinalDirectory(handle) is not { } finalDirectory)
                    break;

                var suffixStart = directory.Length + (Path.EndsInDirectorySeparator(directory) ? 0 : 1);
                var suffix = path.AsSpan(suffixStart);
                var resolved = SettingsStore.InstanceIdentityPath(Path.Join(finalDirectory.AsSpan(), suffix));
                return NormalizeCase(resolved, suffix.Length, handle);
            }
        }

        return FoldPathCase(SettingsStore.InstanceIdentityPath(path));
    }

    private static string NormalizeCase(string path, int suffixLength, SafeFileHandle existingDirectory)
    {
        var identity = new StringBuilder(FoldPathCase(path));
        var suffixStart = path.Length - suffixLength;
        // New folders inherit the nearest existing directory's policy.
        if (UsesCaseSensitiveNames(existingDirectory))
            RestoreCase(suffixStart, suffixLength);

        // A directory's own spelling is governed by its parent, even when it uses a different policy for children.
        for (var directory = Path.TrimEndingDirectorySeparator(path.AsSpan(0, suffixStart));
            Path.GetDirectoryName(directory) is { IsEmpty: false } parent; directory = parent)
        {
            using var handle = OpenDirectory(parent);
            if (!handle.IsInvalid && UsesCaseSensitiveNames(handle))
            {
                var nameLength = Path.GetFileName(directory).Length;
                RestoreCase(directory.Length - nameLength, nameLength);
            }
        }
        return identity.ToString();

        void RestoreCase(int start, int length)
        {
            identity.Remove(start, length);
            identity.Insert(start, path.AsSpan(start, length));
        }
    }

    private static string FoldPathCase(string path)
    {
        if (!OperatingSystem.IsWindows())
            return path.ToUpperInvariant();

        // Windows filename casing maps each UTF-16 code unit independently.
        return string.Create(path.Length, path, static (folded, original) =>
        {
            for (var index = 0; index < folded.Length; index++)
                folded[index] = (char)RtlUpcaseUnicodeChar(original[index]);
        });
    }

    private static SafeFileHandle OpenDirectory(ReadOnlySpan<char> directory) =>
        CreateFile(NativePath(directory), 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, BackupSemantics, 0);

    private static bool UsesCaseSensitiveNames(SafeFileHandle directory) =>
        GetFileInformationByHandleEx(directory, FileCaseSensitiveInfo, out var flags, sizeof(uint)) &&
        (flags & CaseSensitiveDirectory) != 0;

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

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, uint informationClass, out uint data, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern ushort RtlUpcaseUnicodeChar(ushort character);
}
