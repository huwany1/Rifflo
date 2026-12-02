using System.Diagnostics;
using Rifflo.Audio;
using Rifflo.Media;

internal static class AudioOwnershipChecks
{
    private const string AppWindow = "MSEdge._/player.html.edgeprofile.Default";
    private const string OtherAppWindow = "MSEdge._/other.html.edgeprofile.Default";
    private const string OrdinaryTab = "MSEdge";
    private const string OtherProfileWindow = "MSEdge.Independent.Default";
    private const string EdgePath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";

    public static void CompetitionFromMedia()
    {
        var selected = new MediaCandidate(1, AppWindow, PlayState.Playing);
        MediaCandidate[] candidates =
        [
            selected, new(2, OrdinaryTab, PlayState.Playing), new(3, "UnknownSource", PlayState.None),
            new(4, "PausedSource", PlayState.Paused), new(5, "StoppedSource", PlayState.Stopped), new(6, "", PlayState.Playing)
        ];
        var competition = MediaSelection.FindAudioCompetition(selected, candidates);
        Require(competition.Equals(AudioCompetition.FromSources(["unknownsource", "msedge", "MSEDGE", " "])) &&
            competition.HasUnidentifiedSource,
            "Playing and unknown identities participate, independently of enumeration order and case.");
        Require(MediaSelection.CanIdentifyAudio(selected, candidates), "Distinct media identities leave ownership to process matching.");
        Require(!MediaSelection.CanIdentifyAudio(selected, [.. candidates, new(7, AppWindow, PlayState.None)]),
            "Two plausible same-AUMID sessions still fail before process matching.");
        var one = new TrackState(AppWindow, "Title", "", PlayState.Playing) { AudioCompetition = competition };
        var two = one with { AudioCompetition = MediaSelection.FindAudioCompetition(selected, candidates.Reverse()) };
        Require(one == two, "Repeating the same competitor set does not look like a new media selection.");
        CheckUnidentifiedEdgeCompetition();
    }

    private static void CheckUnidentifiedEdgeCompetition()
    {
        const string otherPlayer = "Other.Player";
        var independent = new ProcessIdentity(20, 0, 200, @"C:\Apps\Other.exe", "", otherPlayer, []);
        var audio = new ActiveAudioSession[] { new(11, false), new(20, false) };
        var unidentified = new MediaCandidate(2, "", PlayState.Playing);

        foreach (string source in new[] { OrdinaryTab, AppWindow, "Edge.Player.Alias" })
        {
            var selected = new MediaCandidate(1, source, PlayState.Playing);
            var root = Process(10, 0, 100, [source]);
            var child = Process(11, 10, 110);
            var processes = new Dictionary<uint, ProcessIdentity> { [10] = root, [11] = child, [20] = independent };

            AudioMatch Match(MediaCandidate selection, MediaCandidate competing)
            {
                var competition = MediaSelection.FindAudioCompetition(selection, [selection, competing]);
                return AudioSourceMatcher.Match(selection.Source, processes, audio, competitors: competition.Sources,
                    hasUnidentifiedCompetitor: competition.HasUnidentifiedSource);
            }

            Require(Match(selected, unidentified) is { State: MatchState.Ambiguous, Reason: MatchReason.ConflictingIdentity },
                "Active media without an app ID must not be attributed to the selected Edge tree or its alias.");
            Require(Match(selected, unidentified with { State = PlayState.Paused }).State == MatchState.Matched,
                "An unidentified paused session does not compete for audio.");
            Require(Match(selected, unidentified with { Source = otherPlayer }).State == MatchState.Matched,
                "Recovering the independent competitor's app ID restores Edge capture.");
            Require(Match(new MediaCandidate(1, otherPlayer, PlayState.Playing), unidentified).Process == independent,
                "An unidentified session does not block a verified non-Edge audio tree.");
        }
    }

    public static void PrivateEdgeSourceRequiresCompleteRead()
    {
        Require(!MediaSelection.TryReadNowPlayingSource(0, null, out _), "A missing identity makes the private row incomplete.");
        Require(!MediaSelection.TryReadNowPlayingSource(0, "", out _), "A successful read with no source cannot establish uniqueness.");
        Require(!MediaSelection.TryReadNowPlayingSource(0, " \t\r\n", out _), "Whitespace does not supply an identity.");
        Require(!MediaSelection.TryReadNowPlayingSource(1, OrdinaryTab, out _), "A partial success does not verify even a usable source string.");
        Require(!MediaSelection.TryReadNowPlayingSource(unchecked((int)0x80004005), OrdinaryTab, out _),
            "A native error cannot verify any returned value.");
        Require(MediaSelection.TryReadNowPlayingSource(0, " MSEdge ", out var source) && source == OrdinaryTab,
            "A complete source read compares its trimmed value.");
    }

    public static void ProcessOwnership()
    {
        var window = Process(10, 0, 100, windowIds: [AppWindow]);
        var renderer = Process(11, 10, 110);
        var otherWindowInTree = Process(12, 10, 120, windowIds: [OtherAppWindow]);
        var processes = new Dictionary<uint, ProcessIdentity> { [10] = window, [11] = renderer, [12] = otherWindowInTree };
        ActiveAudioSession[] sessions = [new(11, false)];

        int lookups = 0;
        IReadOnlyList<string> Resolve(string source)
        {
            lookups++;
            return source == "UnknownEdgeShellAlias" ? [EdgePath] : [];
        }

        Require(AudioSourceMatcher.Match(AppWindow, processes, sessions, Resolve).State == MatchState.Matched && lookups == 0,
            "A single registered media session still captures its confirmed Edge process tree.");
        Require(AudioSourceMatcher.Match(AppWindow, processes, [.. sessions, new(11, null)], Resolve) is
            { State: MatchState.Ambiguous, Reason: MatchReason.VolumeUnavailable },
            "An unreadable active session still prevents the verified tree from being captured.");
        Require(AudioSourceMatcher.Match(AppWindow, processes, [.. sessions, new(11, null), new(11, true)], Resolve) is
            { State: MatchState.Muted, Reason: MatchReason.MutedSession },
            "An explicitly muted session still gives a definite mute result alongside an unreadable session.");
        Require(AudioSourceMatcher.Match(AppWindow, processes, sessions, Resolve, competitors: [OtherAppWindow]) is
            { State: MatchState.Ambiguous, Reason: MatchReason.ConflictingIdentity } && lookups == 0,
            "A competing app identity on a sibling of the shared renderer disqualifies capture.");
        processes[11] = renderer with { WindowAppIds = [OtherAppWindow] };
        Require(AudioSourceMatcher.Match(AppWindow, processes, sessions, Resolve, competitors: [OtherAppWindow]).State == MatchState.Ambiguous,
            "A competing identity attached to the audio child disqualifies capture.");
        processes[11] = renderer;

        processes.Remove(12);
        Require(AudioSourceMatcher.Match(AppWindow, processes, sessions, Resolve, competitors: ["UnknownEdgeShellAlias"]) is
            { State: MatchState.Ambiguous, Reason: MatchReason.ConflictingIdentity } && lookups == 1,
            "The same registered executable leaves ownership ambiguous when the competitor has no disjoint verified owner.");
        Require(AudioSourceMatcher.Match(AppWindow, processes, [new(11, true)], Resolve, competitors: [OrdinaryTab]).State == MatchState.Ambiguous,
            "An unresolved competitor makes the shared tree ambiguous even if its audio session is muted.");

        processes[20] = Process(20, 0, 200, windowIds: [OrdinaryTab]);
        processes[21] = Process(21, 20, 210);
        ActiveAudioSession[] disjointSessions = [.. sessions, new(21, false)];
        var beforeDisjoint = lookups;
        Require(AudioSourceMatcher.Match(AppWindow, processes, disjointSessions, Resolve, competitors: [OrdinaryTab]) is
            { State: MatchState.Ambiguous, Reason: MatchReason.ConflictingIdentity, Process: null },
            "The other tree's generic window identity cannot prove that an ordinary session is disjoint from the app tree.");

        processes[20] = processes[20] with { WindowAppIds = [OtherAppWindow] };
        var selected = AudioSourceMatcher.Match(AppWindow, processes, disjointSessions, Resolve, competitors: [OtherAppWindow]);
        var competing = AudioSourceMatcher.Match(OtherAppWindow, processes, disjointSessions, Resolve, competitors: [AppWindow]);
        Require(selected is { State: MatchState.Matched, Process.Id: 10 } &&
            competing is { State: MatchState.Matched, Process.Id: 20 } && lookups == beforeDisjoint,
            "Specific app identities and disjoint trees permit both sources to use the same installed executable.");
        Require(AudioSourceMatcher.Match(AppWindow, processes, [.. sessions, new(21, null)], Resolve) is
            { State: MatchState.Matched, Process.Id: 10 },
            "An unreadable session in a separate process tree does not block a verified source.");

        var shellProcesses = new Dictionary<uint, ProcessIdentity> { [11] = renderer with { ParentId = 0 } };
        Require(AudioSourceMatcher.Match("UnknownEdgeShellAlias", shellProcesses, [.. sessions, new(11, null)], Resolve) is
            { State: MatchState.Ambiguous, Basis: MatchBasis.ShellRegistration, Reason: MatchReason.VolumeUnavailable },
            "A Shell-registered capture must also have a known mute state for every included active session.");

        processes[12] = otherWindowInTree with { CreatedAt = 0 };
        Require(AudioSourceMatcher.Match(AppWindow, processes, disjointSessions, Resolve, competitors: [OtherAppWindow]).State == MatchState.Ambiguous,
            "A potentially overlapping, unverified process cannot authorize a competing stream in the selected tree.");
    }

    internal static AudioMatch BrowserMatch(AudioCompetition competition)
    {
        var processes = new Dictionary<uint, ProcessIdentity>
        {
            [10] = Process(10, 0, 100, windowIds: [AppWindow]),
            [11] = Process(11, 10, 110)
        };
        return AudioSourceMatcher.Match(AppWindow, processes, [new(11, false)],
            _ => [EdgePath], competitors: competition.Sources);
    }

    public static void GenericEdgeCannotBorrowUnboundAudio()
    {
        var ordinary = Process(10, 0, 100, [OrdinaryTab]);
        var otherProfile = Process(20, 0, 200, [OtherProfileWindow]);
        var unrelated = new ProcessIdentity(30, 0, 300, @"C:\players\KuGou.exe", "", "kugou", []);
        var processes = new Dictionary<uint, ProcessIdentity>
        {
            [10] = ordinary, [11] = Process(11, 10, 110),
            [20] = otherProfile, [21] = Process(21, 20, 210),
            [30] = unrelated
        };
        var distractor = new ActiveAudioSession(11, false, "output", .20f);
        var target = new ActiveAudioSession(21, false, "output", .01f);
        var otherApplication = new ActiveAudioSession(30, false, "output", .90f);

        RequireUnbound([target, otherApplication], "A single audible Edge tree does not establish media ownership.");
        RequireUnbound([target, distractor, otherApplication], "A generic exact anchor is not sufficient when both trees play.");
        RequireUnbound([distractor, otherApplication], "When the current tab is quiet, the other's stream is never selected.");
        RequireUnbound([target with { Muted = true }, distractor, otherApplication],
            "Muting the current tab must not pass the session to the other tree.");

        processes[20] = otherProfile with { WindowAppIds = [OrdinaryTab] };
        RequireUnbound([target, distractor], "Two distinct exact roots do not make the louder stream match.");

        processes.Remove(20);
        processes.Remove(21);
        Require(AudioSourceMatcher.Match(OrdinaryTab, processes, [distractor, otherApplication], Resolve) is
            { State: MatchState.Matched, Process.Id: 10 }, "With one verified Edge tree, the original exact route can recover.");

        processes[10] = ordinary with { WindowAppIds = [] };
        processes[30] = unrelated with { WindowAppIds = [OrdinaryTab] };
        RequireUnbound([distractor, otherApplication], "The exact window must belong to the only Edge tree to authorize it.");
        processes.Remove(10);
        processes.Remove(11);
        RequireUnbound([otherApplication], "An exact window on a different app does not authorize it when no Edge process is found.");
        RequireUnbound([distractor], "An audible PID absent from the process snapshot cannot establish ownership.");

        processes[30] = unrelated;
        processes[10] = ordinary with { WindowAppIds = [OtherProfileWindow] };
        processes[11] = Process(11, 10, 110);
        processes[20] = otherProfile with { WindowAppIds = [AppWindow] };
        processes[21] = Process(21, 20, 210);
        RequireUnbound([target, distractor], "Matching the registered executable cannot replace an instance link.");
        Require(AudioSourceMatcher.Match(AppWindow, processes, [target, distractor, otherApplication], Resolve) is
            { State: MatchState.Matched, Process.Id: 20 }, "The dedicated app's exact identity still selects its own quieter tree.");
        Require(AudioSourceMatcher.Match("kugou", processes, [target, distractor, otherApplication], Resolve) is
            { State: MatchState.Matched, Process.Id: 30 }, "The same unrelated sound still matches its own non-Edge identity.");

        void RequireUnbound(ActiveAudioSession[] audio, string message)
        {
            var result = AudioSourceMatcher.Match(OrdinaryTab, processes, audio, Resolve);
            Require(result.State != MatchState.Matched && result.Process is null, message);
        }

        static IReadOnlyList<string> Resolve(string id) => id == OrdinaryTab ? [EdgePath] : [];
    }

    public static void OwnershipEvidence()
    {
        var root = Process(10, 2, 100, windowIds: [OrdinaryTab]);
        var otherInstance = Process(20, 2, 200);
        var renderer = Process(21, 20, 210);
        var reusedParent = Process(41, 10, 400);
        var processes = new Dictionary<uint, ProcessIdentity>
        {
            [10] = root, [20] = otherInstance, [21] = renderer, [41] = reusedParent,
            [40] = Process(40, 41, 300)
        };
        ActiveAudioSession[] sessions = [new(21, false, "first"), new(21, false, "second"), new(40, false), new(50, false)];
        var probe = new AudioOwnershipProbe();
        var baseline = AudioSourceMatcher.Match(OrdinaryTab, processes, sessions);
        var observed = AudioSourceMatcher.Match(OrdinaryTab, processes, sessions, ownershipProbe: probe);
        Require(observed == baseline && observed is
            { State: MatchState.Ambiguous, Basis: MatchBasis.ExactIdentity, Reason: MatchReason.UnresolvedBrowserInstance, Process: null },
            "Opt-in provenance must preserve the unapproved match result.");
        var proof = probe.Describe(OrdinaryTab, processes, sessions, startedAt: 1000, completedAt: 1010);
        Require(proof is
            { InspectionStartedAt: 1000, InspectionCompletedAt: 1010, SelectedExactRoot.ProcessId: 10 } &&
            proof.SelectedExactRoot.WindowAppIds.SequenceEqual([OrdinaryTab]) &&
            proof.ExactAnchors is [{ ProcessId: 10, ImagePath: EdgePath, CreatedAt: 100 }] &&
            proof.EdgeInstanceCandidates is [{ ProcessId: 10 }, { ProcessId: 20 }, { ProcessId: 40 }],
            "The snapshot must preserve the exact root, its Window App ID, image and creation time.");
        Require(proof.ActiveSessionAncestries.Count == 3, "Each distinct active PID must have one diagnostic ancestry.");
        var disconnected = proof.ActiveSessionAncestries[0];
        var reused = proof.ActiveSessionAncestries[1];
        var absent = proof.ActiveSessionAncestries[2];
        Require(disconnected is { ProcessId: 21, StopReason: "ParentAbsent", StopProcessId: 2, ExactRootRelation: "OutsideExactRoot" } &&
            disconnected.ProcessChain is [{ ProcessId: 21, ParentProcessId: 20, CreatedAt: 210 }, { ProcessId: 20, CreatedAt: 200 }],
            "The audio process chain must explain the disjoint tree and deduplicate a PID spanning multiple endpoints.");
        Require(reused is { ProcessId: 40, StopReason: "ParentNotOlder", RejectedParent.ProcessId: 41, ExactRootRelation: "OutsideExactRoot" } &&
            absent is { ProcessId: 50, StopReason: "AudioProcessAbsent", ProcessChain.Count: 0 },
            "The audio ancestry must distinguish a reused parent PID from a missing active process.");

        var specificProcesses = new Dictionary<uint, ProcessIdentity>
        {
            [10] = root with { WindowAppIds = [AppWindow] },
            [21] = renderer with { ParentId = 10, CreatedAt = 0 }
        };
        probe = new();
        var unverified = AudioSourceMatcher.Match(AppWindow, specificProcesses, [new(21, false)], ownershipProbe: probe);
        var chain = probe.Describe(AppWindow, specificProcesses, [new(21, false)], 0, 0).ActiveSessionAncestries.Single();
        Require(unverified is { State: MatchState.Ambiguous, Reason: MatchReason.UnverifiedProcessTree } &&
            chain is { ExactRootRelation: "UnverifiedDescendant", FirstUnverifiedProcessId: 21 },
            "A PID with saved ancestry but unverified creation time can explain a rejection without authorizing capture.");

        var deepTree = Enumerable.Range(1, 32).ToDictionary(id => (uint)id, id =>
            Process((uint)id, (uint)(id - 1), id, Enumerable.Range(0, 10).Select(n => $"{OrdinaryTab}-{n}").Append(OrdinaryTab).ToArray()));
        var manySessions = Enumerable.Range(32, 30).Select(id => new ActiveAudioSession((uint)id, false)).ToArray();
        var bounded = new AudioOwnershipProbe().Describe(OrdinaryTab, deepTree, manySessions, 0, 0);
        Require(bounded is { ExactAnchors.Count: 16, OmittedExactAnchors: 16, ActiveSessionAncestries.Count: 24, OmittedAudioProcessIds: 6,
            EdgeInstanceCandidates.Count: 16, OmittedEdgeInstanceCandidates: 16 } &&
            bounded.ActiveSessionAncestries[0] is { StopReason: "DepthLimit", ProcessChain.Count: 24 } &&
            bounded.ExactAnchors[0] is { WindowAppIds.Count: 8, OmittedWindowAppIds: 3 },
            "Opt-in diagnostic observations must report every applied record limit.");
    }

    public static void GenericEdgeFollowsVerifiedBrowserOwner()
    {
        var owner = new BrowserMediaOwner(20, 200, 900, EdgePath);
        owner.Renew(Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        var processes = new Dictionary<uint, ProcessIdentity>
        {
            [10] = Process(10, 0, 100, [OrdinaryTab]), [11] = Process(11, 10, 110),
            [20] = Process(20, 0, 200, [OtherProfileWindow]), [21] = Process(21, 20, 210),
            [30] = Process(30, 0, 300, [OtherAppWindow]), [31] = Process(31, 30, 310)
        };
        var distractor = new ActiveAudioSession(11, false, "other-output", .40f);
        var target = new ActiveAudioSession(21, false, "chosen-output", .01f);
        var withDistractor = Match([target, distractor]);
        Require(withDistractor is { State: MatchState.Matched, Basis: MatchBasis.NowPlayingSession, Process.Id: 20 } &&
            withDistractor.BrowserOwner == owner && withDistractor.EndpointIds is ["chosen-output"],
            "The accepted owner selects its quieter tree and only that tree's output endpoints.");
        Require(Match([distractor]) is
            { State: MatchState.Waiting, Basis: MatchBasis.NowPlayingSession, Reason: MatchReason.NoActiveAudio, Process: null },
            "The other root's active audio cannot be captured while the approved source has no session.");
        Require(Match([target with { Muted = true }, distractor]) is
            { State: MatchState.Muted, Basis: MatchBasis.NowPlayingSession, Reason: MatchReason.MutedSession, Process.Id: 20 },
            "A mute in the owned tree stays muted even when the exact generic candidate is loud.");

        processes[40] = new(40, 0, 400, @"C:\players\KuGou.exe", "", "kugou", []);
        Require(Match([target, distractor, new(40, false, "another-device", .95f)], competitors: ["kugou"]) is
            { State: MatchState.Matched, Process.Id: 20 }, "Even louder non-Edge audio cannot change the verified target.");

        Require(Match([target, distractor, new(31, false)], competitors: [OtherAppWindow]) is
            { State: MatchState.Matched, Process.Id: 20 }, "A registered competing app in a separate tree remains isolated.");
        processes[31] = processes[31] with { ParentId = 20, WindowAppIds = [OtherAppWindow] };
        Require(Match([target, distractor], competitors: [OtherAppWindow]) is
            { State: MatchState.Ambiguous, Reason: MatchReason.ConflictingIdentity, Process: null },
            "A separately registered catalogued source sharing the owned tree prevents capture.");

        processes[20] = processes[20] with { CreatedAt = 201 };
        RequireRejected(Match([target, distractor]), "A reused owner PID cannot be authorized with the old creation time.");
        processes.Remove(20);
        RequireRejected(Match([target, distractor]), "An owner no longer in the process snapshot cannot be authorized.");
        processes[20] = Process(20, 0, 200, [OtherProfileWindow]);
        owner.Revoke();
        owner.Renew(Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        RequireRejected(Match([target, distractor]), "Revocation cannot fall back to an audible unowned exact tree.");
        var expired = new BrowserMediaOwner(20, 200, 900);
        expired.Renew(Stopwatch.GetTimestamp() - 1);
        RequireRejected(Match([target, distractor], overrideOwner: expired),
            "An expired observation does not authorize its former browser PID.");
        var missingWindow = new BrowserMediaOwner(20, 200, 0);
        missingWindow.Renew(Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        RequireRejected(Match([target, distractor], overrideOwner: missingWindow), "Owner evidence requires a window handle.");
        var wrongImage = new BrowserMediaOwner(20, 200, 900, @"C:\other\msedge.exe");
        wrongImage.Renew(Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        RequireRejected(Match([target, distractor], overrideOwner: wrongImage), "The inspected image must be the verified owner's image.");

        AudioMatch Match(ActiveAudioSession[] audio, IReadOnlyList<string>? competitors = null,
            BrowserMediaOwner? overrideOwner = null) => AudioSourceMatcher.Match(OrdinaryTab, processes, audio,
                competitors: competitors, browserOwner: overrideOwner ?? owner);

        static void RequireRejected(AudioMatch match, string message) => Require(match is
            { State: MatchState.Ambiguous, Basis: MatchBasis.NowPlayingSession, Reason: MatchReason.UnverifiedBrowserOwner, Process: null }, message);
    }

    private static ProcessIdentity Process(uint id, uint parent, long started, string[]? windowIds = null) =>
        new(id, parent, started, EdgePath, "", "", windowIds ?? []);

    private static void Require(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }
}
