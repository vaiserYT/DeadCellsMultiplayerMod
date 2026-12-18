namespace DeadCellsMultiplayerMod.PortableCore;

internal static class InteractionState
{
    // A plate-operated gate remains locked against manual interaction even
    // when the grate is physically raised. Boss seals are never in this group.
    internal static string DoorState(bool locked, bool closed, bool triggered, int dir)
    {
        if (locked && (!triggered || closed)) return "state_closed_locked";
        if (closed) return "state_closed";
        if (locked) return dir < 0 ? "state_open_locked:-1" : "state_open_locked:1";
        return dir < 0 ? "state_open:-1" : "state_open:1";
    }

    internal static bool SameDoorAnchor(double x, double y, double remoteX, double remoteY, double tileSize) =>
        Math.Abs(x - remoteX) < tileSize / 2 && Math.Abs(y - remoteY) < tileSize / 2;

    public static string ContextKey(string? levelId, int branchToken) =>
        string.IsNullOrWhiteSpace(levelId) ? string.Empty :
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{levelId}#{branchToken}");

    public static bool MatchesContext(string current, string? incoming) =>
        !string.IsNullOrWhiteSpace(current) && !string.IsNullOrWhiteSpace(incoming) &&
        string.Equals(current, incoming.Trim(), StringComparison.Ordinal);

    // Read the game's latch on every delivery. A timer replays effects indefinitely, and a
    // separate 'applied' set can suppress retries after a failed native activation.
    public static bool ApplyLatched(Func<bool> isActive, Action activate)
    {
        if (isActive())
            return false;
        activate();
        return true;
    }
}
