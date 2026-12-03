using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Rifflo.Settings;

public sealed class SettingsStore(string path)
{
    internal const int MaxLegacyWindowsPath = 260;
    private const uint DeleteAccess = 0x00010000;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path = ExpandFileAlias(Path.GetFullPath(path));

    internal static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rifflo", "settings.json");

    internal static string CurrentUserPath => ResolveCurrentUserPath(Environment.GetEnvironmentVariable("RIFFLO_SETTINGS_PATH"));

    internal static string ResolveCurrentUserPath(string? overridePath)
    {
        if (string.IsNullOrEmpty(overridePath))
            return DefaultPath;
        if (string.IsNullOrWhiteSpace(overridePath))
            throw new ArgumentException("An explicit settings path cannot consist only of whitespace.", nameof(overridePath));

        var fullPath = Path.GetFullPath(overridePath);
        var fileName = Path.GetFileName(fullPath.AsSpan());
        if (fileName.IsEmpty || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("An explicit settings path must name a file entry.", nameof(overridePath));

        return ExpandFileAlias(fullPath);
    }

    public static SettingsStore ForCurrentUser() => new(CurrentUserPath);

    internal static string DirectoryAccessPath(string directory)
    {
        if (!OperatingSystem.IsWindows() || directory.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            directory.StartsWith(@"\??\", StringComparison.Ordinal))
            return directory;

        // Opening only the directory must preserve names that were interior to the normalized settings path.
        var devicePath = directory.StartsWith(@"\\.\", StringComparison.Ordinal);
        if (directory[^1] is not (' ' or '.') &&
            (devicePath || (directory.Length < MaxLegacyWindowsPath && !IsDosDeviceName(Path.GetFileName(directory)))))
            return directory;

        if (devicePath)
            return @"\\?\" + directory[4..];
        return directory.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + directory[2..] : @"\\?\" + directory;
    }

    internal static string InstanceIdentityPath(string path)
    {
        const string extendedPrefix = @"\\?\";
        const string extendedUncPrefix = @"\\?\UNC\";
        if (!path.StartsWith(extendedPrefix, StringComparison.Ordinal))
            return path;

        var unc = path.StartsWith(extendedUncPrefix, StringComparison.OrdinalIgnoreCase);
        var ordinary = unc ? @"\\" + path[extendedUncPrefix.Length..] : path[extendedPrefix.Length..];
        if (!unc && (ordinary.Length < 3 || !char.IsAsciiLetter(ordinary[0]) || ordinary[1] != ':' || ordinary[2] != '\\'))
            return path;

        // An extended path can preserve characters and segments that Win32 normally interprets or normalizes.
        var segments = ordinary[(unc ? 2 : 3)..].Split('\\');
        if ((unc && segments.Length < 3) || segments.Any(segment => !IsOrdinaryPathSegment(segment)))
            return path;

        try { return Path.GetFullPath(ordinary) == ordinary ? ordinary : path; }
        catch (Exception error) when (error is ArgumentException or IOException) { return path; }
    }

    internal static string ExpandFileAlias(string path)
    {
        if (!OperatingSystem.IsWindows())
            return path;

        var fileName = Path.GetFileName(path);
        // Only a DOS 8.3 name can be an alias. The lookup returns the entry itself, including for symbolic links.
        if (fileName.Length is 0 or > 12 || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return path;

        var entry = FindFileEntry(path);
        return entry.ShortName is { Length: > 0 } && string.Equals(fileName, entry.ShortName, StringComparison.OrdinalIgnoreCase)
            ? Path.Join(Path.GetDirectoryName(path), entry.Name)
            : path;
    }

    private static bool IsOrdinaryPathSegment(string segment)
        => segment.Length > 0 && segment[^1] is not ('.' or ' ') &&
           segment.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !IsDosDeviceName(segment);

    private static bool IsDosDeviceName(string segment)
    {
        var name = segment.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        if (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
            name[3] is >= '0' and <= '9' or '¹' or '²' or '³')
            return true;

        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$";
    }

    public AppSettings Load()
    {
        try
        {
            using var file = File.OpenRead(_path);
            return JsonSerializer.Deserialize<AppSettings>(file, Json)?.Normalize() ?? AppSettings.Defaults;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return AppSettings.Defaults;
        }
    }

    public bool Save(AppSettings settings)
    {
        if (Path.GetDirectoryName(_path) is not { } directory || Path.EndsInDirectorySeparator(_path))
            return false;

        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        var createdTemporary = false;
        try
        {
            Directory.CreateDirectory(DirectoryAccessPath(directory));
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                createdTemporary = true;
                JsonSerializer.Serialize(file, settings.Normalize(), Json);
                file.Flush(flushToDisk: true);
            }
            var shortName = OperatingSystem.IsWindows() ? FindFileEntry(_path).ShortName : null;
            File.Move(temporary, _path, overwrite: true);
            if (shortName is { Length: > 0 })
                RestoreShortName(_path, shortName);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (createdTemporary)
            {
                try { File.Delete(temporary); }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException) { }
            }
            return false;
        }
    }

    private static FindFileData FindFileEntry(string path)
    {
        using var find = FindFirstFile(DirectoryAccessPath(path), out var data);
        return find.IsInvalid ? default : data;
    }

    private static void RestoreShortName(string path, string shortName)
    {
        if (string.Equals(FindFileEntry(path).ShortName, shortName, StringComparison.OrdinalIgnoreCase))
            return;

        // Saving the long name has already succeeded. The original alias may require filesystem support to restore.
        using var file = OpenWindowsPath(path, DeleteAccess, OpenReparsePoint);
        if (!file.IsInvalid)
            SetFileShortName(file, shortName);
    }

    internal static SafeFileHandle OpenWindowsPath(string path, uint access = 0, uint flags = 0) =>
        CreateFile(DirectoryAccessPath(path), access, FileShare.ReadWrite | FileShare.Delete,
            0, FileMode.Open, BackupSemantics | flags, 0);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindFileData
    {
        internal FileAttributes Attributes;
        internal FILETIME CreationTime;
        internal FILETIME LastAccessTime;
        internal FILETIME LastWriteTime;
        internal uint FileSizeHigh;
        internal uint FileSizeLow;
        internal uint Reserved0;
        internal uint Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MaxLegacyWindowsPath)]
        internal string? Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        internal string? ShortName;
    }

    private sealed class FindFileHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => FindClose(handle);
    }

    [DllImport("kernel32.dll", EntryPoint = "FindFirstFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern FindFileHandle FindFirstFile(string path, out FindFileData data);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(nint handle);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, nint securityAttributes,
        FileMode creationDisposition, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "SetFileShortNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileShortName(SafeFileHandle file, string name);
}

// Consume the whole value before converting so an incompatible field cannot discard the other settings.
internal abstract class CompatibleSettingConverter<T>(T fallback) : JsonConverter<T>
{
    public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = JsonElement.ParseValue(ref reader);
        try { return value.Deserialize<T>(options); }
        catch (JsonException) { return fallback; }
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}

internal sealed class ShowArtistSettingConverter() : CompatibleSettingConverter<bool>(AppSettings.Defaults.ShowArtist);
internal sealed class FontSizeSettingConverter() : CompatibleSettingConverter<double>(AppSettings.Defaults.FontSize);
internal sealed class TextColorSettingConverter() : CompatibleSettingConverter<string>(AppSettings.Defaults.TextColor);
internal sealed class BarColorSettingConverter() : CompatibleSettingConverter<string>(AppSettings.Defaults.BarColor);
internal sealed class OpacitySettingConverter() : CompatibleSettingConverter<double>(AppSettings.Defaults.Opacity);
internal sealed class BarCountSettingConverter() : CompatibleSettingConverter<int>(AppSettings.Defaults.BarCount);
internal sealed class SpectrumEnabledSettingConverter() : CompatibleSettingConverter<bool>(AppSettings.Defaults.SpectrumEnabled);
internal sealed class SensitivitySettingConverter() : CompatibleSettingConverter<double>(AppSettings.Defaults.Sensitivity);
internal sealed class LayoutSettingConverter() : CompatibleSettingConverter<OverlayLayout>(AppSettings.Defaults.Layout);
internal sealed class TextWidthSettingConverter() : CompatibleSettingConverter<double>(AppSettings.Defaults.TextWidth);
internal sealed class ScrollModeSettingConverter() : CompatibleSettingConverter<CaptionScrollMode>(AppSettings.Defaults.ScrollMode);
internal sealed class MonitorIdSettingConverter() : CompatibleSettingConverter<string?>(null);
internal sealed class PositionSettingConverter() : CompatibleSettingConverter<OverlayPosition?>(AppSettings.Defaults.Position);
internal sealed class PositionLockedSettingConverter() : CompatibleSettingConverter<bool>(AppSettings.Defaults.PositionLocked);
internal sealed class TopmostSettingConverter() : CompatibleSettingConverter<bool>(AppSettings.Defaults.Topmost);
internal sealed class LiveCaptureEnabledSettingConverter() : CompatibleSettingConverter<bool>(AppSettings.Defaults.LiveCaptureEnabled);
internal sealed class BroadcastCaptureEnabledSettingConverter() : CompatibleSettingConverter<bool>(AppSettings.Defaults.BroadcastCaptureEnabled);
internal sealed class BroadcastBackgroundSettingConverter() : CompatibleSettingConverter<BroadcastBackground>(AppSettings.Defaults.BroadcastBackground);
internal sealed class ObsBrowserSourceEnabledSettingConverter() : CompatibleSettingConverter<bool>(AppSettings.Defaults.ObsBrowserSourceEnabled);
internal sealed class PreferredSourceSettingConverter() : CompatibleSettingConverter<string>(AppSettings.Defaults.PreferredSource);

internal sealed class AnimationFrameRateSettingConverter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var frameRate))
            return frameRate;

        reader.Skip();
        return AppSettings.DefaultAnimationFrameRate;
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
}
