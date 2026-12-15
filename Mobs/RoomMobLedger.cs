using System.Globalization;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

// There is no host NetId until the host has visited this room. Match a later
// native spawn by level generation, door, kind and its original cell. The
// ordinal distinguishes multiple spawns of the same kind at the same cell.
internal readonly record struct RoomMobKey(int Generation, int Branch, string Kind, int Cx, int Cy, int Ordinal);

internal readonly record struct RoomMobFrame(RoomMobKey Key, int Life, int MaxLife, double X, double Y, int Dir)
{
    internal string Encode() => FormattableString.Invariant(
        $"ROOMMOB|{Key.Generation}|{Key.Branch}|{Key.Kind}|{Key.Cx}|{Key.Cy}|{Key.Ordinal}|{Life}|{MaxLife}|{X:R}|{Y:R}|{Dir}");

    internal static bool TryDecode(string line, out RoomMobFrame state)
    {
        state = default;
        if (line.Length > 320) return false;
        var p = line.Split('|');
        if (p.Length != 12 || p[0] != "ROOMMOB" ||
            !int.TryParse(p[1], out var gen) || gen < 1 ||
            !int.TryParse(p[2], out var branch) || branch < 1 ||
            p[3].Length is 0 or > 120 || p[3].Any(char.IsControl) ||
            !int.TryParse(p[4], out var cx) || cx is < 0 or > 16000 ||
            !int.TryParse(p[5], out var cy) || cy is < 0 or > 16000 ||
            !int.TryParse(p[6], out var ordinal) || ordinal is < 0 or > 1024 ||
            !int.TryParse(p[7], out var life) || life < 0 ||
            !int.TryParse(p[8], out var maxLife) || maxLife is < 1 or > 100000000 || life > maxLife ||
            !double.TryParse(p[9], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !double.TryParse(p[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !double.IsFinite(x) || !double.IsFinite(y) || x is < 0 or > 384000 || y is < 0 or > 384000 ||
            !int.TryParse(p[11], out var dir) || dir is < -1 or > 1) return false;
        state = new(new(gen, branch, p[3], cx, cy, ordinal), life, maxLife, x, y, dir);
        return true;
    }
}

// One per connection. No proxy objects cross the network thread boundary.
internal sealed class RoomMobLedger
{
    private readonly Dictionary<RoomMobKey, RoomMobFrame> _latest = new();

    private readonly HashSet<RoomMobKey> _claimed = new();

    // Once the host has spawned its own copy, network damage and death
    // confirmation go through the ordinary host registry exclusively.
    internal void Claim(RoomMobKey key)
    {
        lock (_latest) _claimed.Add(key);
    }

    internal void Receive(string line, int? senderBranch = null)
    {
        if (!RoomMobFrame.TryDecode(line, out var next) ||
            (senderBranch.HasValue && senderBranch != next.Key.Branch)) return;
        lock (_latest)
        {
            if (_claimed.Contains(next.Key)) return;
            if (_latest.TryGetValue(next.Key, out var prev))
            {
                if (prev.Life == 0) return;
            }
            else if (_latest.Count >= 4096) return;
            _latest[next.Key] = next;
        }
    }

    internal bool TryRead(RoomMobKey key, out RoomMobFrame frame)
    {
        lock (_latest) return _latest.TryGetValue(key, out frame);
    }
}
