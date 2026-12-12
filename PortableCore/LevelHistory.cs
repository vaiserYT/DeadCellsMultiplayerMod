namespace DeadCellsMultiplayerMod.PortableCore;

/// <summary>
/// How much of a run's generated levels both sides remember, and when a layout is accepted.
/// </summary>
/// <remarks>
/// A player who joins late builds the first level of the run before travelling to the host, so the
/// oldest layout is the one that matters most. The old limits (12 on the host, 8 on the joiner)
/// were passed a few biomes into a run, after which nobody could join or come back.
/// </remarks>
internal static class LevelHistory
{
    /// <summary>A full run visits about thirty levels, passages and arenas included.</summary>
    public const int Limit = 64;

    /// <summary>
    /// Copies of what was already received are ignored, but only while that copy is still held:
    /// one that was dropped has to be accepted again when the host resends it.
    /// </summary>
    public static bool IsStale(long sequence, long lastReceived, bool stillHeld)
        => sequence < lastReceived || (sequence == lastReceived && stillHeld);
}
