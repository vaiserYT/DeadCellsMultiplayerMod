namespace DeadCellsMultiplayerMod.AdvancedCoop;

/// <summary>Tracks the provenance of unlocks on one live user. Never serialized.</summary>
internal sealed class RuneProgress
{
    private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _borrowed = new(StringComparer.OrdinalIgnoreCase);
    private bool _started;

    internal bool HasBorrowed => _borrowed.Count != 0;
    internal bool IsBorrowed(string id) => _borrowed.Contains(id);

    internal void ObserveSnapshot(string id, bool added)
    {
        _known.Add(id);
        if (added) _borrowed.Add(id);
    }

    internal void RestoreLocal(string id)
    {
        _known.Add(id);
        _borrowed.Remove(id);
    }

    // Seed only once the actual run has a hero, including after Continue. A snapshot
    // can arrive before that, or repeat after a reward. Neither is a local pickup.
    internal List<string>? ObserveLocal(IEnumerable<string> ids, int limit)
    {
        if (!_started)
        {
            _known.UnionWith(ids);
            _started = true;
            return null;
        }

        List<string>? gains = null;
        foreach (var id in ids)
        {
            if (!_known.Add(id))
                continue;
            (gains ??= new()).Add(id);
            if (gains.Count == limit)
                break;
        }
        return gains;
    }
}
