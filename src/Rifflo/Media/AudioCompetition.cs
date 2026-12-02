namespace Rifflo.Media;

internal sealed class AudioCompetition : IEquatable<AudioCompetition>
{
    public static AudioCompetition Empty { get; } = new([], hasUnidentifiedSource: false);

    private AudioCompetition(string[] sources, bool hasUnidentifiedSource)
    {
        Sources = Array.AsReadOnly(sources);
        HasUnidentifiedSource = hasUnidentifiedSource;
    }

    public IReadOnlyList<string> Sources { get; }
    public bool HasUnidentifiedSource { get; }

    public static AudioCompetition FromSources(IEnumerable<string> sources)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasUnidentifiedSource = false;
        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source))
                hasUnidentifiedSource = true;
            else
                known.Add(source);
        }

        return known.Count == 0 && !hasUnidentifiedSource ? Empty :
            new(known.Order(StringComparer.OrdinalIgnoreCase).ToArray(), hasUnidentifiedSource);
    }

    public bool Equals(AudioCompetition? other) => ReferenceEquals(this, other) ||
        (other is not null && HasUnidentifiedSource == other.HasUnidentifiedSource &&
            Sources.SequenceEqual(other.Sources, StringComparer.OrdinalIgnoreCase));

    public override bool Equals(object? obj) => obj is AudioCompetition other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(HasUnidentifiedSource);
        foreach (var source in Sources)
            hash.Add(source, StringComparer.OrdinalIgnoreCase);
        return hash.ToHashCode();
    }
}
