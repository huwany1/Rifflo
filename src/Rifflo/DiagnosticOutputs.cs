using System.Diagnostics;
using System.IO;
using Rifflo.Settings;

namespace Rifflo;

internal static class DiagnosticOutputs
{
    internal static (DiagnosticWriter? Snapshot, PlaybackEventTrace? Trace) FromEnvironment(string settingsPath, string defaultSettingsPath) =>
        Create(settingsPath, defaultSettingsPath, Environment.GetEnvironmentVariable("RIFFLO_DIAGNOSTICS"),
            Environment.GetEnvironmentVariable("RIFFLO_EVENT_TRACE"));

    internal static (DiagnosticWriter? Snapshot, PlaybackEventTrace? Trace) Create(string settingsPath, string defaultSettingsPath,
        string? snapshotPath, string? tracePath)
    {
        if (string.IsNullOrWhiteSpace(snapshotPath) && string.IsNullOrWhiteSpace(tracePath))
            return default;

        var unavailable = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            ProtectSettingsPaths(settingsPath, unavailable);
            ProtectSettingsPaths(defaultSettingsPath, unavailable);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Debug.WriteLine(error);
            return default;
        }

        // The snapshot owns a shared destination so its readers always see a complete JSON document.
        var snapshot = ReservePath(snapshotPath, unavailable);
        var trace = ReservePath(tracePath, unavailable);
        return (snapshot is null ? null : DiagnosticWriter.Create(snapshot), trace is null ? null : new PlaybackEventTrace(trace));
    }

    private static void ProtectSettingsPaths(string path, HashSet<string> unavailable)
    {
        while (unavailable.Add(SettingsInstanceIdentity.ResolveIdentityPath(path)))
        {
            // Settings load follows a symbolic link. Protect the entries that lead to the loaded file as well.
            FileSystemInfo? target;
            try { target = File.ResolveLinkTarget(path, returnFinalTarget: false); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return; }
            if (target is null)
                return;
            path = target.FullName;
        }
    }

    private static string? ReservePath(string? path, HashSet<string> unavailable)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (Path.EndsInDirectorySeparator(fullPath) || Path.GetDirectoryName(fullPath) is not { Length: > 0 } || Directory.Exists(fullPath))
                return null;

            var identity = SettingsInstanceIdentity.ResolveIdentityPath(fullPath);
            if (unavailable.Any(other => identity == other || IsBelow(identity, other) || IsBelow(other, identity)))
                return null;

            unavailable.Add(identity);
            return fullPath;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Debug.WriteLine(error);
            return null;
        }
    }

    private static bool IsBelow(string path, string ancestor)
    {
        for (var directory = Path.GetDirectoryName(path); directory is not null; directory = Path.GetDirectoryName(directory))
        {
            // A leaf name can require an extended Windows path even when its parents do not.
            if (SettingsStore.InstanceIdentityPath(directory) == ancestor)
                return true;
        }
        return false;
    }
}
