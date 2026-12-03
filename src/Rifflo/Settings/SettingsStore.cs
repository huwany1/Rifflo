using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rifflo.Settings;

public sealed class SettingsStore(string path)
{
    internal const int MaxLegacyWindowsPath = 260;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path = Path.GetFullPath(path);

    internal static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rifflo", "settings.json");

    internal static string CurrentUserPath => ResolveCurrentUserPath(Environment.GetEnvironmentVariable("RIFFLO_SETTINGS_PATH"));

    internal static string ResolveCurrentUserPath(string? overridePath)
    {
        if (string.IsNullOrEmpty(overridePath))
            return DefaultPath;
        if (string.IsNullOrWhiteSpace(overridePath))
            throw new ArgumentException("An explicit settings path cannot consist only of whitespace.", nameof(overridePath));
        return Path.GetFullPath(overridePath);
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
            File.Move(temporary, _path, overwrite: true);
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
