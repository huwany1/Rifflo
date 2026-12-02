using System.Text.Json;
using Rifflo;

internal static class DiagnosticWriterChecks
{
    public static void WritesValidLongFileNames()
    {
        var directory = Directory.CreateTempSubdirectory("Rifflo-diagnostics-");
        var path = Path.Combine(directory.FullName, new string('x', 250) + ".json");
        var writer = new DiagnosticWriter(path);
        try
        {
            File.WriteAllText(path, "{\"revision\":0}");
            writer.Write(new { Revision = 1 });
            ReadRevision(path, expected: 1);

            if (OperatingSystem.IsWindows())
            {
                // A reader without delete sharing temporarily prevents Windows from replacing the destination.
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    writer.Write(new { Revision = 2 });
                    ReadRevision(path, expected: 1);
                }
            }

            writer.Write(new { Revision = 3 });
            ReadRevision(path, expected: 3);

            if (OperatingSystem.IsWindows())
            {
                using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                writer.Write(new { Revision = 4 });
                ReadRevision(path, expected: 3);
            }

            writer.Stop();
            if (directory.GetFiles("*.tmp").Length != 0)
                throw new InvalidOperationException("The diagnostic writer left its temporary file on disk.");
        }
        finally
        {
            writer.Stop();
            directory.Delete(recursive: true);
        }
    }

    private static void ReadRevision(string path, int expected)
    {
        using var snapshot = JsonDocument.Parse(File.ReadAllText(path));
        var actual = snapshot.RootElement.GetProperty("revision").GetInt32();
        if (actual != expected)
            throw new InvalidOperationException($"Expected diagnostic revision {expected}, observed {actual}.");
    }
}
