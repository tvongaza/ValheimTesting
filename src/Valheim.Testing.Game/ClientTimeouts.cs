namespace Valheim.Testing.Game;

/// <summary>The client's start and world-entry limits; the join limits are the one home for a plan's <c>joinSeconds</c> and for <c>--join-seconds</c>.</summary>
internal static class ClientTimeouts
{
    internal const int DefaultStartSeconds = 300;
    internal const int DefaultJoinSeconds = 180;
    internal const int MinimumJoinSeconds = 10;
    // A world that generates its content on load (a roads network over a whole map) can take 20 to 40 minutes to become
    // joinable on a fast PC and many hours on a 16 GB Mac; twelve hours covers an overnight run on a slow machine. The wait reads the game
    // all along, so a client that exits or whose ValheimCLI stops answering ends it at once; the cap only ends a game
    // whose thread stays blocked.
    internal const int MaximumJoinSeconds = 43200;

    internal static bool IsJoinSeconds(int seconds) => seconds is >= MinimumJoinSeconds and <= MaximumJoinSeconds;

    internal static void RequireStartAndJoin(int startSeconds, int joinSeconds)
    {
        if (startSeconds is < 10 or > 1800 || !IsJoinSeconds(joinSeconds))
            throw new ArgumentException("Client start/join timeouts are out of range.");
    }
}
