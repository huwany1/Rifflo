using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Rifflo;
using Rifflo.Settings;

internal static class DiagnosticOutputChecks
{
    public static void ProtectsSettingsAndSnapshot()
    {
        var directory = Directory.CreateTempSubdirectory("Rifflo-diagnostic-paths-");
        try
        {
            var settings = Path.Combine(directory.FullName, "active", "settings.json");
            var defaultSettings = Path.Combine(directory.FullName, "default", "settings.json");
            var settingsAlias = Path.Combine(directory.FullName, "active", ".", "settings.json");
            if (OperatingSystem.IsWindows())
                settingsAlias = settingsAlias.ToUpperInvariant() + ".";

            var current = DiagnosticOutputs.Create(settings, defaultSettings, settingsAlias, defaultSettings);
            Require(current is (null, null), "Diagnostics must leave both settings destinations available for future saves.");
            var swapped = DiagnosticOutputs.Create(settings, defaultSettings, defaultSettings, settingsAlias);
            Require(swapped is (null, null), "Both kinds of diagnostics must respect both protected settings destinations.");
            var blockedDirectories = DiagnosticOutputs.Create(settings, defaultSettings, Path.GetDirectoryName(settings),
                Path.Combine(defaultSettings, "trace.jsonl"));
            Require(blockedDirectories is (null, null), "Diagnostics must leave room for settings files and their parent directories.");
            if (OperatingSystem.IsWindows())
            {
                var extendedSnapshot = @"\\?\" + Path.Combine(settings, "diagnostic. ");
                var extendedTrace = @"\\?\" + Path.Combine(defaultSettings, "trace. ");
                var extended = DiagnosticOutputs.Create(settings, defaultSettings, extendedSnapshot, extendedTrace);
                if (extended.Trace is { } trace)
                    trace.StopAsync(workersStopped: false).GetAwaiter().GetResult();
                Require(extended is (null, null) && !Directory.Exists(settings) && !Directory.Exists(defaultSettings),
                    "Extended Windows paths must not turn the settings destinations into directories.");

                var extendedSettings = @"\\?\" + Path.Combine(directory.FullName, "extended", "settings. ");
                var ordinaryParent = Path.Combine(directory.FullName, "extended");
                Require(DiagnosticOutputs.Create(extendedSettings, defaultSettings, ordinaryParent, null) is (null, null),
                    "An ordinary diagnostic path must leave room for the parent of extended settings.");
            }
            var directoryRoot = Path.GetPathRoot(directory.FullName);
            Require(DiagnosticOutputs.Create(settings, defaultSettings, directoryRoot, directoryRoot) is (null, null),
                "A filesystem root is not a diagnostic file destination.");

            var store = new SettingsStore(settings);
            var original = AppSettings.Defaults with { TextWidth = 499, PositionLocked = true, ObsBrowserSourceEnabled = true };
            Require(store.Save(original), "The settings destinations must remain usable after rejecting diagnostic collisions.");
            var defaultStore = new SettingsStore(defaultSettings);
            Require(defaultStore.Save(original), "The default settings destination must remain usable.");
            var existing = DiagnosticOutputs.Create(settings, defaultSettings, settingsAlias, defaultSettings);
            Require(existing is (null, null) && store.Load() == original && defaultStore.Load() == original,
                "Existing settings must keep their complete values after rejecting diagnostic collisions.");
            if (OperatingSystem.IsWindows())
                CheckExtendedShortName(directory.FullName, defaultSettings, original);

            var shared = Path.Combine(directory.FullName, "diagnostic.json");
            var traceAlias = Path.Combine(directory.FullName, ".", "diagnostic.json");
            var outputs = DiagnosticOutputs.Create(settings, defaultSettings, shared, traceAlias);
            Require(outputs.Snapshot is not null && outputs.Trace is null, "Two aliases of one destination must keep one diagnostic format.");
            outputs.Snapshot!.Write(new { Revision = 11 });
            outputs.Snapshot.Stop();
            using var snapshot = JsonDocument.Parse(File.ReadAllText(shared));
            Require(snapshot.RootElement.GetProperty("revision").GetInt32() == 11, "The snapshot must still write normally.");

            var existingDirectory = directory.CreateSubdirectory("logs");
            var nestedTracePath = Path.Combine(existingDirectory.FullName, "trace.jsonl");
            var nested = DiagnosticOutputs.Create(settings, defaultSettings, existingDirectory.FullName, nestedTracePath);
            if (nested.Trace is { } nestedTrace)
                nestedTrace.StopAsync(workersStopped: true).GetAwaiter().GetResult();
            Require(nested is (null, not null) && File.Exists(nestedTracePath),
                "A directory is not a snapshot destination and must not block a valid trace file inside it.");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void CheckExtendedShortName(string directory, string defaultSettings, AppSettings original)
    {
        var path = Path.Join(directory, "Long Diagnostic Settings.json");
        var store = new SettingsStore(path);
        Require(store.Save(original), "Could not prepare a settings file for the short-name collision check.");

        const string shortName = "RFDIAG~1.JSO";
        var shortPath = @"\\?\" + Path.Join(directory, shortName);
        var options = new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "fsutil.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "file", "setshortname", path, shortName })
            options.ArgumentList.Add(argument);
        using var fsutil = Process.Start(options)!;
        fsutil.WaitForExit();
        if (fsutil.ExitCode != 0 || !File.Exists(shortPath))
        {
            Console.WriteLine("SKIP  Diagnostic short-name check requires Windows support for short filenames in this directory");
            return;
        }

        foreach (var (settings, output) in new[] { (path, shortPath), (shortPath, path) })
        {
            var (snapshot, _) = DiagnosticOutputs.Create(settings, defaultSettings, output, null);
            var (_, trace) = DiagnosticOutputs.Create(settings, defaultSettings, null, output);
            snapshot?.Stop();
            trace?.StopAsync(workersStopped: false).GetAwaiter().GetResult();
            Require(snapshot is null && trace is null && store.Load() == original,
                "An extended short-name alias must never let a diagnostics output replace the settings file.");
        }
    }

    public static async Task StreamsAndReplacesHardLinks()
    {
        var directory = Directory.CreateTempSubdirectory("Rifflo-diagnostic-links-");
        PlaybackEventTrace? trace = null;
        DiagnosticWriter? snapshot = null;
        try
        {
            var settings = Path.Combine(directory.FullName, "settings.json");
            var defaultSettings = Path.Combine(directory.FullName, "default.json");
            var snapshotPath = Path.Combine(directory.FullName, "diagnostic.json");
            var tracePath = Path.Combine(directory.FullName, "events.jsonl");
            const string original = "{\"textWidth\":499,\"positionLocked\":true}";
            File.WriteAllText(settings, original);
            if (OperatingSystem.IsWindows() && !CreateHardLink(tracePath, settings, 0))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            // Readers can hold the preceding trace open across startup, including while parsing a large file.
            using (OperatingSystem.IsWindows() ? File.Open(tracePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null)
            {
                (snapshot, trace) = DiagnosticOutputs.Create(settings, defaultSettings, snapshotPath, tracePath);
                Require(snapshot is not null && trace is not null, "Distinct destinations should keep both kinds of diagnostics.");
                trace!.Write(new { Kind = "AppStarted" });
                if (OperatingSystem.IsWindows())
                {
                    await Task.Delay(500);
                    Require(File.ReadAllText(tracePath) == original, "The preceding trace must remain intact while its reader has it open.");
                }
            }
            snapshot!.Write(new { Revision = 12 });
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await WaitForLiveEvent(tracePath, deadline.Token);
            Require(File.ReadAllText(settings) == original, "Writing live trace events must leave the settings contents untouched.");
            await trace!.StopAsync(workersStopped: true).WaitAsync(deadline.Token);
            var lines = File.ReadAllLines(tracePath);
            Require(lines.Length == 2, "The trace should replace the previous destination and finish with one terminal event.");
            using var stopped = JsonDocument.Parse(lines[1]);
            Require(stopped.RootElement.GetProperty("kind").GetString() == "AppStopped" &&
                stopped.RootElement.GetProperty("workersStopped").GetBoolean(), "A completed trace must end with AppStopped.");
            using var diagnostic = JsonDocument.Parse(File.ReadAllText(snapshotPath));
            Require(diagnostic.RootElement.GetProperty("revision").GetInt32() == 12, "Tracing must preserve the independent snapshot.");

            if (OperatingSystem.IsWindows())
            {
                var blockedPath = Path.Combine(directory.FullName, "blocked.jsonl");
                if (!CreateHardLink(blockedPath, settings, 0))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                using var held = File.Open(blockedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var blocked = DiagnosticOutputs.Create(settings, defaultSettings, null, blockedPath).Trace!;
                blocked.Write(new { Kind = "AppStarted" });
                await blocked.StopAsync(workersStopped: true).WaitAsync(TimeSpan.FromSeconds(5));
                Require(File.ReadAllText(settings) == original && File.ReadAllText(blockedPath) == original,
                    "A held destination must survive a failed trace replacement with its settings content intact.");

                var readOnlyPath = Path.Combine(directory.FullName, "read-only.jsonl");
                File.WriteAllText(readOnlyPath, original);
                try
                {
                    File.SetAttributes(readOnlyPath, FileAttributes.ReadOnly);
                    var readOnly = DiagnosticOutputs.Create(settings, defaultSettings, null, readOnlyPath).Trace!;
                    readOnly.Write(new { Kind = "AppStarted" });
                    await readOnly.StopAsync(workersStopped: true).WaitAsync(TimeSpan.FromSeconds(5));
                    Require(File.ReadAllText(readOnlyPath) == original, "A read-only destination must survive a failed trace replacement.");
                }
                finally { File.SetAttributes(readOnlyPath, FileAttributes.Normal); }
                Require(directory.GetFiles("*.tmp").Length == 0, "A failed trace replacement should discard its temporary file.");
            }
        }
        finally
        {
            snapshot?.Stop();
            if (trace is not null)
                await trace.StopAsync(workersStopped: false).WaitAsync(TimeSpan.FromSeconds(5));
            directory.Delete(recursive: true);
        }
    }

    private static async Task WaitForLiveEvent(string path, CancellationToken token)
    {
        while (true)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(file);
                if (await reader.ReadLineAsync(token) is { } line && line.Contains("\"kind\":\"AppStarted\"", StringComparison.Ordinal))
                    return;
            }
            catch (IOException) when (!token.IsCancellationRequested) { }
            await Task.Delay(20, token);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFile, string existingFile, nint reserved);
}
