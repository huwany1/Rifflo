using System.IO;

namespace Rifflo.Settings;

internal sealed record SourceOption(string Id, string Name)
{
    private const string AutomaticLabel = "自动选择";

    internal static SourceOption[] Create(IReadOnlyList<string> sources, string preferred)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var preferredInactive = preferred.Length != 0 && !sources.Contains(preferred, comparer);
        var options = (preferredInactive ? sources.Append(preferred) : sources)
            .Select(source => new SourceOption(source, ShortName(source)))
            .ToArray();
        var repeatedNames = options.GroupBy(option => option.Name, comparer)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(comparer);

        var displayedNames = new HashSet<string>(comparer) { AutomaticLabel };
        return [new("", AutomaticLabel), .. options.Select(option =>
        {
            var name = repeatedNames.Contains(option.Name) || comparer.Equals(option.Name, AutomaticLabel)
                ? option.Id : option.Name;
            var status = preferredInactive && comparer.Equals(option.Id, preferred) ? "（未运行）" : "";
            name += status;
            if (!displayedNames.Add(name))
            {
                name = $"{option.Id}（播放器）{status}";
                for (var number = 2; !displayedNames.Add(name); number++)
                    name = $"{option.Id}（播放器 {number}）{status}";
            }
            return option with { Name = name };
        })];
    }

    internal static string ShortName(string source)
    {
        if (source.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(source))
            return Path.GetFileNameWithoutExtension(source);

        var appName = source.Split('!', 2)[0];
        if (appName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return Path.GetFileNameWithoutExtension(appName);
        var suffix = appName.LastIndexOf('_');
        return suffix > 0 && source.Contains('!') ? appName[..suffix] : appName;
    }
}
