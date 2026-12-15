using dc.hl.types;
using dc.pr;

namespace DeadCellsMultiplayerMod.Tools;

/// <summary>
/// Finds a level's entities by C# proxy type.
/// </summary>
/// <remarks>
/// <c>Level.entitiesByClass</c> is NOT keyed by <c>T.Class.__clid</c>: the game files an entity
/// under the ids from <c>getEntityCLIDS()</c>, and only under ids it pre-created a list for, so a
/// lookup by <c>__clid</c> silently returns nothing (checked live: HiddenTrigger __clid=261 has no
/// list). Entities live in either <c>entities</c> or <c>qTreeEntities</c>, so both are scanned.
/// </remarks>
internal static class LevelEntityScan
{
    internal static List<T> OfType<T>(Level? level) where T : class
    {
        var result = new List<T>();
        if (level == null)
            return result;

        Collect(SafeEntities(level), result);
        Collect(SafeQTreeEntities(level), result);
        return result;
    }

    private static ArrayObj? SafeEntities(Level level)
    {
        try { return level.entities; } catch { return null; }
    }

    private static ArrayObj? SafeQTreeEntities(Level level)
    {
        try { return level.qTreeEntities; } catch { return null; }
    }

    private static void Collect<T>(ArrayObj? entries, List<T> result) where T : class
    {
        if (entries == null)
            return;

        for (var i = 0; i < entries.length; i++)
        {
            object? item;
            try { item = entries.getDyn(i); } catch { continue; }
            if (item is T typed && !result.Contains(typed))
                result.Add(typed);
        }
    }
}
