namespace DeadCellsMultiplayerMod.PortableCore;

/// <summary>Permanent world changes of one run, the latest per fixture, grouped by level.</summary>
internal sealed class WorldChangeLedger
{
    internal readonly record struct Change(string Kind, int Cx, int Cy, string Action);

    private readonly int _limitPerLevel;
    private readonly Dictionary<string, Dictionary<(string Kind, int Cx, int Cy), string>> _byLevel = new(StringComparer.Ordinal);
    private (int Seed, int Start)? _run;

    public WorldChangeLedger(int limitPerLevel) => _limitPerLevel = limitPerLevel;

    /// <summary>Forgets everything when the run changes: the same level id is then a new place.</summary>
    public void EnsureRun(int seed, int runStart)
    {
        if (_run == (seed, runStart))
            return;
        _run = (seed, runStart);
        _byLevel.Clear();
    }

    public void Clear() => _byLevel.Clear();

    public void Record(string levelKey, string kind, int cx, int cy, string action)
    {
        if (string.IsNullOrWhiteSpace(levelKey))
            return;
        if (!_byLevel.TryGetValue(levelKey, out var changes))
            _byLevel[levelKey] = changes = new();

        var key = (kind, cx, cy);
        if (changes.TryGetValue(key, out var known))
        {
            // "open" already implies "unlock"; a late "unlock" must not weaken it.
            if (!(known == "open" && action == "unlock"))
                changes[key] = action;
        }
        else if (changes.Count < _limitPerLevel)
        {
            changes[key] = action;
        }
    }

    public List<Change> ForLevel(string levelKey)
    {
        var result = new List<Change>();
        if (_byLevel.TryGetValue(levelKey, out var changes))
        {
            foreach (var pair in changes)
                result.Add(new Change(pair.Key.Kind, pair.Key.Cx, pair.Key.Cy, pair.Value));
        }
        return result;
    }
}
