namespace DeadCellsMultiplayerMod.PortableCore;

internal static class InteractionState
{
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
