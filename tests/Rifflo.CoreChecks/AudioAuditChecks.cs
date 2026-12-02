using System.Diagnostics;
using Rifflo.Audio;
using Rifflo.Media;

internal static class AudioAuditChecks
{
    public static void IntermediateOwnership()
    {
        const string player = "Test.Player";
        var root = new ProcessIdentity(10, 0, 100, @"C:\Player\Player.exe", "", "", [player]);
        var launcher = new ProcessIdentity(11, root.Id, 101, @"C:\Player\Helper.exe", "", "", []);
        var audioHost = new ProcessIdentity(12, launcher.Id, 102, root.ImagePath, "", "", []);
        var processes = new Dictionary<uint, ProcessIdentity>
        {
            [root.Id] = root, [launcher.Id] = launcher, [audioHost.Id] = audioHost
        };
        ActiveAudioSession[] audio = [new(audioHost.Id, false, "output")];

        Require(AudioSourceMatcher.Match(player, processes, audio).Process == root,
            "An unlabelled launcher in the verified process chain must still allow the selected player's stream.");
        processes[launcher.Id] = launcher with { WindowAppIds = [player] };
        Require(AudioSourceMatcher.Match(player, processes, audio).Process == root,
            "An intermediate window explicitly belonging to the same app does not split the capture tree.");
        processes[launcher.Id] = launcher with { WindowAppIds = ["Test.OtherPlayer"] };
        Require(AudioSourceMatcher.Match(player, processes, audio) is { State: MatchState.Ambiguous, Process: null },
            "The child of a separately identified app cannot borrow the selected player's identity from its image path.");
        processes[launcher.Id] = launcher with { AppId = "Test.Family!OtherPlayer" };
        Require(AudioSourceMatcher.Match(player, processes, audio) is { State: MatchState.Ambiguous, Process: null },
            "An intermediate process's packaged app identity must also be respected.");

        const string edgeImage = @"C:\Apps\Edge\msedge.exe";
        var edge = root with { ImagePath = edgeImage, WindowAppIds = ["MSEdge.Profile"] };
        processes[root.Id] = edge;
        processes[launcher.Id] = launcher with { ImagePath = edgeImage };
        processes[audioHost.Id] = audioHost with { ImagePath = edgeImage };
        var owner = new BrowserMediaOwner(edge.Id, edge.CreatedAt, 900, edgeImage);
        owner.Renew(Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        Require(AudioSourceMatcher.Match("MSEdge", processes, audio, browserOwner: owner).Process == edge,
            "A verified generic Edge owner can use its ordinary rendering helper.");
        processes[launcher.Id] = processes[launcher.Id] with { WindowAppIds = ["msedge.profile"] };
        Require(AudioSourceMatcher.Match("MSEdge", processes, audio, browserOwner: owner).Process == edge &&
            AudioSourceMatcher.Match("msedge.exe", processes, audio).Process == edge,
            "A single shared window alias must work under process ownership and executable selection.");
        processes[launcher.Id] = processes[launcher.Id] with { AppId = "Test.Family!OtherPlayer" };
        Require(AudioSourceMatcher.Match("MSEdge", processes, audio, browserOwner: owner).State == MatchState.Ambiguous,
            "A shared window alias cannot override a conflicting package identity.");
        processes[launcher.Id] = processes[launcher.Id] with { AppId = "", WindowAppIds = ["msedge.profile", "MSEdge.OtherApp"] };
        Require(AudioSourceMatcher.Match("MSEdge", processes, audio, browserOwner: owner).State == MatchState.Ambiguous,
            "Multiple window identities remain ambiguous even when one matches the root's alias.");
        processes[launcher.Id] = processes[launcher.Id] with { WindowAppIds = ["MSEdge.OtherApp"] };
        Require(AudioSourceMatcher.Match("MSEdge", processes, audio, browserOwner: owner) is
            { State: MatchState.Ambiguous, Process: null }, "A linked Edge owner does not also own a separately identified branch.");

        var audibleHelper = launcher with { ImagePath = edgeImage, WindowAppIds = ["msedge.profile"], SnapshotName = "msedge.exe" };
        ActiveAudioSession[] helperAudio = [new(audibleHelper.Id, false, "output")];
        processes[launcher.Id] = audibleHelper;
        Require(AudioSourceMatcher.Match("MSEdge", processes, helperAudio, browserOwner: owner).Process == edge,
            "A verified generic Edge owner must include an audio process with the same unique window alias.");
        Require(AudioSourceMatcher.Match("msedge.exe", processes, helperAudio).Process == edge,
            "Executable selection must include a verified audio process with the same unique window alias.");

        processes[launcher.Id] = audibleHelper with { WindowAppIds = ["MSEdge.OtherApp"] };
        Require(EdgeAudio().State == MatchState.Ambiguous && ExecutableAudio().State == MatchState.Ambiguous,
            "An audible helper with a different window alias must remain ambiguous.");
        processes[launcher.Id] = audibleHelper with { WindowAppIds = ["MSEdge.Profile", "MSEdge.OtherApp"] };
        Require(EdgeAudio().State == MatchState.Ambiguous && ExecutableAudio().State == MatchState.Ambiguous,
            "A shared alias cannot resolve an audio process with multiple aliases.");
        processes[launcher.Id] = audibleHelper with { AppId = "Test.Family!OtherPlayer" };
        Require(EdgeAudio().State == MatchState.Ambiguous && ExecutableAudio().State == MatchState.Ambiguous,
            "A shared window alias cannot override a conflicting packaged app identity of the audio process.");
        processes[launcher.Id] = audibleHelper with { CreatedAt = 0, ImagePath = "" };
        Require(EdgeAudio().Reason == MatchReason.UnverifiedProcessTree && ExecutableAudio().Reason == MatchReason.UnverifiedProcessTree,
            "A shared alias cannot establish an unverified audio process's ancestry.");

        processes[launcher.Id] = audibleHelper;
        processes[13] = edge with { Id = 13, CreatedAt = 105, WindowAppIds = ["MSEdge.OtherApp"] };
        Require(ExecutableAudio().Reason == MatchReason.MultipleInstances &&
            AudioSourceMatcher.Match("MSEdge", processes, helperAudio).Reason == MatchReason.UnresolvedBrowserInstance,
            "A shared alias cannot bind an executable or an unowned generic Edge session to one of several roots.");

        AudioMatch EdgeAudio() => AudioSourceMatcher.Match("MSEdge", processes, helperAudio, browserOwner: owner);
        AudioMatch ExecutableAudio() => AudioSourceMatcher.Match("msedge.exe", processes, helperAudio);
    }

    public static void ExecutableIdentityWithPunctuation()
    {
        const string packageAppId = "Test.Family!Player";
        var player = new ProcessIdentity(10, 0, 100, @"C:\Test!Apps\Player.exe", "Test.Family", packageAppId, []);
        var processes = new Dictionary<uint, ProcessIdentity> { [player.Id] = player };
        ActiveAudioSession[] sessions = [new(player.Id, false, "output")];

        Require(AudioSourceMatcher.Match("Player.exe", processes, sessions).Process == player,
            "The verified executable name must identify the process independently of its package registration.");
        Require(AudioSourceMatcher.Match(player.ImagePath, processes, sessions) is
            { State: MatchState.Matched, Basis: MatchBasis.Executable },
            "A full executable path with an exclamation mark must still match as a path.");
        Require(AudioSourceMatcher.Match(packageAppId, processes, sessions) is
            { State: MatchState.Matched, Basis: MatchBasis.ExactIdentity },
            "A matching packaged app ID must still select the process.");

        processes[player.Id] = player with { AppId = "Test.Family!OtherPlayer", WindowAppIds = [packageAppId] };
        Require(AudioSourceMatcher.Match(packageAppId, processes, sessions).Reason == MatchReason.ConflictingIdentity,
            "A conflicting packaged app ID cannot be overridden by the same window alias.");
    }

    public static void ProcessGenerationDuringClockRollback()
    {
        const string player = "Test.Player";
        var parent = new ProcessIdentity(10, 0, 300, @"C:\Player\Player.exe", "", "", [player], Generation: new(100, 10));
        var child = new ProcessIdentity(11, parent.Id, 200, parent.ImagePath, "", "", [], Generation: new(150, 11));
        var processes = new Dictionary<uint, ProcessIdentity> { [parent.Id] = parent, [child.Id] = child };
        ActiveAudioSession[] audio = [new(child.Id, false, "output")];

        Require(parent.Generation.Predates(101) && !parent.Generation.Predates(100) &&
            !parent.Generation.Predates(99) && !default(ProcessGeneration).Predates(101),
            "Only known processes from before the snapshot clock tick can bind its PID.");
        Require(AudioSourceMatcher.Match(player, processes, audio).Process == parent,
            "After a clock rollback a child can have an earlier FILETIME than its live parent.");

        processes[child.Id] = child with { CreatedAt = 350, Generation = new(100, 11) };
        Require(AudioSourceMatcher.Match(player, processes, audio).Process == parent,
            "Same-tick members only join the tree when the sequence and earlier FILETIME agree.");
        processes[parent.Id] = parent with { Generation = new(100, 12) };
        Require(AudioSourceMatcher.Match(player, processes, audio).State == MatchState.Waiting,
            "A reused parent PID in the same tick must not tie an old audio child to the new process.");
        processes[parent.Id] = parent with { CreatedAt = 0, Generation = default };
        Require(AudioSourceMatcher.Match(player, processes, audio).State == MatchState.Ambiguous,
            "A process with an unknown generation cannot establish ownership.");

        var browser = parent with { ImagePath = @"C:\Apps\Edge\msedge.exe", WindowAppIds = [] };
        processes[parent.Id] = browser;
        processes[child.Id] = child with { ImagePath = browser.ImagePath };
        var owner = new BrowserMediaOwner(browser.Id, browser.CreatedAt, 900, browser.ImagePath, browser.Generation);
        owner.Renew(Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
        Require(AudioSourceMatcher.Match("MSEdge", processes, audio, browserOwner: owner).Process == browser,
            "The current Edge owner stays valid after the clock rolls back.");
        processes[parent.Id] = browser with { Generation = new(100, 12) };
        Require(AudioSourceMatcher.Match("MSEdge", processes, audio, browserOwner: owner).Reason == MatchReason.UnverifiedBrowserOwner,
            "Reusing the browser PID and FILETIME cannot preserve old ownership.");
    }

    private static void Require(bool result, string message)
    {
        if (!result)
            throw new InvalidOperationException(message);
    }
}
