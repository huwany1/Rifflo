using System.IO;

namespace Rifflo.Settings;

internal sealed record SourceOption(string Id, string Name)
{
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

        return [new("", "自动选择"), .. options.Select(option =>
        {
            var name = repeatedNames.Contains(option.Name) ? option.Id : option.Name;
            if (preferredInactive && comparer.Equals(option.Id, preferred))
                name += "（未运行）";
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
