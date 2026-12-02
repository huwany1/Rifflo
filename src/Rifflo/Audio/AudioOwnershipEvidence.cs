namespace Rifflo.Audio;

internal sealed record AudioOwnershipEvidence(
    long InspectionStartedAt, long InspectionCompletedAt, AudioProcessEvidence? SelectedExactRoot,
    IReadOnlyList<AudioProcessEvidence> ExactAnchors, int OmittedExactAnchors,
    IReadOnlyList<AudioSessionAncestry> ActiveSessionAncestries, int OmittedAudioProcessIds)
{
    public long RequestGeneration { get; init; }
    public long MediaSessionId { get; init; }
    public long EvidenceEpoch { get; init; }
    public int TopologyRevision { get; init; }
    public IReadOnlyList<AudioProcessEvidence> EdgeInstanceCandidates { get; init; } = [];
    public int OmittedEdgeInstanceCandidates { get; init; }
    public BrowserMediaOwnerEvidence? BrowserOwner { get; init; }
    public string? BrowserOwnerProbeStatus { get; init; }
}

internal sealed record BrowserMediaOwnerEvidence(uint ProcessId, long CreatedAt, long WindowHandle, bool Current);

internal sealed record AudioProcessEvidence(
    uint ProcessId, uint ParentProcessId, long CreatedAt, string ImagePath, string SnapshotName,
    string AppId, IReadOnlyList<string> WindowAppIds, int OmittedWindowAppIds, string PackageFamily)
{
    private const int MaximumWindowAppIds = 8;

    internal static AudioProcessEvidence From(ProcessIdentity process) => new(process.Id, process.ParentId,
        process.CreatedAt, process.ImagePath, process.SnapshotName, process.AppId,
        process.WindowAppIds.Order(StringComparer.OrdinalIgnoreCase).Take(MaximumWindowAppIds).ToArray(),
        Math.Max(0, process.WindowAppIds.Count - MaximumWindowAppIds), process.PackageFamily);
}

internal sealed record AudioSessionAncestry(
    uint ProcessId, IReadOnlyList<AudioProcessEvidence> ProcessChain, string StopReason, uint StopProcessId,
    string ExactRootRelation, uint? FirstUnverifiedProcessId, AudioProcessEvidence? RejectedParent);

internal sealed class AudioOwnershipProbe
{
    private const int MaximumExactAnchors = 16;
    private const int MaximumAudioProcesses = 24;
    private const int MaximumAncestryDepth = 24;

    internal ProcessIdentity? SelectedExactRoot { get; set; }

    internal AudioOwnershipEvidence Describe(string source, IReadOnlyDictionary<uint, ProcessIdentity> processes,
        IReadOnlyList<ActiveAudioSession> activeSessions, long startedAt, long completedAt)
    {
        var anchors = processes.Values.Where(process => AudioSourceMatcher.HasExactIdentity(process, source))
            .OrderBy(process => process.Id).ToArray();
        var audioProcessIds = activeSessions.Select(session => session.ProcessId).Distinct().Order().ToArray();
        var edgeInstances = AudioSourceMatcher.IsGenericEdgeSource(source)
            ? AudioSourceMatcher.EdgeInstanceCandidates(processes).OrderBy(process => process.Id).ToArray() : [];
        return new(startedAt, completedAt, SelectedExactRoot is { } root ? AudioProcessEvidence.From(root) : null,
            anchors.Take(MaximumExactAnchors).Select(AudioProcessEvidence.From).ToArray(),
            Math.Max(0, anchors.Length - MaximumExactAnchors),
            audioProcessIds.Take(MaximumAudioProcesses).Select(id => DescribeAncestry(id, processes)).ToArray(),
            Math.Max(0, audioProcessIds.Length - MaximumAudioProcesses))
        {
            EdgeInstanceCandidates = edgeInstances.Take(MaximumExactAnchors).Select(AudioProcessEvidence.From).ToArray(),
            OmittedEdgeInstanceCandidates = Math.Max(0, edgeInstances.Length - MaximumExactAnchors)
        };
    }

    private AudioSessionAncestry DescribeAncestry(uint audioProcessId, IReadOnlyDictionary<uint, ProcessIdentity> processes)
    {
        var chain = new List<AudioProcessEvidence>();
        var seen = new HashSet<uint>();
        uint? firstUnverified = null;
        var relation = "NoExactRoot";
        if (SelectedExactRoot is { } root)
        {
            relation = AudioSourceMatcher.DescendsFrom(audioProcessId, root.Id, processes) ? "VerifiedDescendant"
                : AudioSourceMatcher.DescendsFrom(audioProcessId, root.Id, processes, allowUnverified: true)
                    ? "UnverifiedDescendant" : "OutsideExactRoot";
        }

        var id = audioProcessId;
        long childCreatedAt = 0;
        while (id != 0)
        {
            if (!seen.Add(id))
                return Stop("ProcessCycle");
            if (!processes.TryGetValue(id, out var process))
                return Stop(chain.Count == 0 ? "AudioProcessAbsent" : "ParentAbsent");
            if (chain.Count == MaximumAncestryDepth)
                return Stop("DepthLimit");
            if (childCreatedAt != 0 && process.CreatedAt != 0 && process.CreatedAt >= childCreatedAt)
                return Stop("ParentNotOlder", AudioProcessEvidence.From(process));

            chain.Add(AudioProcessEvidence.From(process));
            if (process.CreatedAt == 0)
                firstUnverified ??= id;
            childCreatedAt = process.CreatedAt;
            id = process.ParentId;
        }

        return Stop("NoParent");

        AudioSessionAncestry Stop(string reason, AudioProcessEvidence? rejectedParent = null) =>
            new(audioProcessId, chain.ToArray(), reason, id, relation, firstUnverified, rejectedParent);
    }
}
