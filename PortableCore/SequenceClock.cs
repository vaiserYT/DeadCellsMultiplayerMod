namespace DeadCellsMultiplayerMod.PortableCore;

/// <summary>Where a sender starts numbering the messages whose order matters.</summary>
/// <remarks>
/// Receivers ignore a number that is not higher than the last one. A player who reconnects under
/// the same id used to count from one again, so their movement, elevator rides and button presses
/// were all thrown away as old. Wall-clock milliseconds outrun any of these counters, so a later
/// session always starts above an earlier one.
/// </remarks>
internal static class SequenceClock
{
    public static long Start() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
