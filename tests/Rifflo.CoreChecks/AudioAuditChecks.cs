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
    }

    private static void Require(bool result, string message)
    {
        if (!result)
            throw new InvalidOperationException(message);
    }
}
