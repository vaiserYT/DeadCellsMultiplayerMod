namespace DeadCellsMultiplayerMod.Tools;

// Nodes represent feet on a floor, a pass-through platform or a ladder.
// The native collision flags come from _CollisionData_Impl_.fromColType.
internal sealed class PlatformRoute(int width, int height, int[] tiles)
{
    internal readonly record struct Cell(int X, int Y)
    {
        public int Distance(Cell b) => Math.Abs(X - b.X) + Math.Abs(Y - b.Y);
    }
    internal enum Move { Walk, Jump, Fall, Drop, Climb, Roll }
    // Native trigger search weights horizontal distance 20 times more than vertical.
    internal static int PlateDistance(Cell plate, Cell door) =>
        20 * Math.Abs(plate.X - door.X) + Math.Abs(plate.Y - door.Y);
    internal readonly record struct Step(Cell From, Cell To, Move Action, int Cost);
    internal readonly HashSet<(Cell, Cell)> Blocked = new();
    private int At(int x, int y) => (uint)x < width && (uint)y < height ? tiles[y * width + x] : 3;
    private bool Clear(int x, int y) => (At(x, y) & 1) == 0 || (At(x, y) & (8 | 64)) != 0;
    internal bool OnLadder(Cell p) => Ladder(p.X, p.Y);
    internal bool WallBetween(Cell a, Cell b)
    {
        for (int i = Math.Min(a.X, b.X) + 1; i < Math.Max(a.X, b.X); i++)
            if (!Clear(i, a.Y) && !Clear(i, a.Y - 1)) return true;
        return false;
    }
    private bool Ladder(int x, int y) => (At(x, y) & 16) != 0;
    private bool Floor(int x, int y) => (At(x, y + 1) & 513) != 0;
    private int JumpCost(int x, int top, int rise, int span)
    {
        // Prefer a lower launch platform or a chain to an extreme ledge grab.
        // Keep room to clear the underside of an overhang before steering in.
        int penalty = rise >= 6 ? 110 : rise == 5 ? 24 : 0;
        if (rise >= 4 && span < 2 && (At(x, top + 1) & 8) == 0) penalty += 55;
        if (rise >= 4 && span == 0) penalty += 40;
        return 25 + 10 * span + 9 * rise + penalty;
    }
    private bool Stand(int x, int y) => Clear(x, y) && (Floor(x, y) || Ladder(x, y) || Ladder(x, y + 1));
    internal Cell? Snap(Cell point, int radius)
    {
        if ((uint)point.X >= width || (uint)point.Y >= height) return null;
        for (int d = 0; d <= radius; d++)
            for (int x = -d; x <= d; x++)
            {
                int y = d - Math.Abs(x);
                if (Stand(point.X + x, point.Y + y)) return new(point.X + x, point.Y + y);
                if (Stand(point.X + x, point.Y - y)) return new(point.X + x, point.Y - y);
            }
        return null;
    }

    private IEnumerable<Step> Edges(Cell c)
    {
        var (x, y) = c;
        if (Ladder(x, y) && Clear(x, y - 1)) yield return new(c, new(x, y - 1), Move.Climb, 14);
        if (Ladder(x, y + 1) && (At(x, y) & 8) != 0 && Clear(x, y - 1))
            yield return new(c, new(x, y - 1), Move.Climb, 14);
        if (Ladder(x, y + 1)) yield return new(c, new(x, y + 1), Move.Climb, 14);
        if ((At(x, y + 1) & 8) != 0)
            for (int j = y + 1; j < height && Clear(x, j); j++)
                if (Floor(x, j)) { yield return new(c, new(x, j), Move.Drop, 20 + 6 * (j - y)); break; }
        foreach (int dir in new[] { -1, 1 })
        {
            int next = x + dir;
            if (Stand(next, y)) yield return new(c, new(next, y), Move.Walk, 10);
            if (!Clear(next, y) && Stand(next, y - 1) && Clear(x, y - 1))
                yield return new(c, new(next, y - 1), Move.Jump, 27);
            if ((At(next, y) & 64) != 0 || (Clear(next, y) && !Clear(next, y - 1)))
            {
                for (int d = 2; d <= 5 && Clear(x + d * dir, y); d++)
                    if (Stand(x + d * dir, y) && Clear(x + d * dir, y - 1))
                    { yield return new(c, new(x + d * dir, y), Move.Roll, 10 * d + 7); break; }
            }
            if (Floor(x, y) && Clear(next, y) && !Floor(next, y))
                for (int j = y + 1; j < height && Clear(next, j); j++)
                    if (Floor(next, j)) { yield return new(c, new(next, j), Move.Fall, 12 + 6 * (j - y)); break; }
        }
        if (!Floor(x, y)) yield break;
        // Ascend before moving over a lip. Reject jumps through ceilings.
        for (int up = 0; up <= 6; up++)
        {
            int top = y - Math.Max(1, up);
            if (!Clear(x, top)) break;
            int reach = up >= 5 ? 4 : 7;
            if (up > 0 && Floor(x, top)) yield return new(c, new(x, top), Move.Jump, JumpCost(x, top, up, 0));
            foreach (int dir in new[] { -1, 1 })
            {
                bool gap = false;
                for (int d = 1; d <= reach; d++)
                {
                    int xx = x + d * dir;
                    if (!Clear(xx, top)) break;
                    if (!Floor(xx, y)) gap = true;
                    if (up == 0 && !gap) continue;
                    if (!Clear(xx, y - up) || !Floor(xx, y - up)) continue;
                    yield return new(c, new(xx, y - up), Move.Jump, JumpCost(xx, y - up, up, d));
                    break;
                }
            }
        }
    }

    internal List<Step>? Plan(Cell start, Cell goal)
    {
        var todo = new PriorityQueue<(Cell point, int cost), int>();
        var paths = new Dictionary<Cell, Step>();
        var costs = new Dictionary<Cell, int> { [start] = 0 };
        todo.Enqueue((start, 0), 0);
        while (todo.TryDequeue(out var entry, out _))
        {
            var (point, cost) = entry;
            if (point == goal)
            {
                var result = new List<Step>();
                while (point != start) { var s = paths[point]; result.Add(s); point = s.From; }
                result.Reverse();
                return result;
            }
            if (costs[point] != cost) continue;
            foreach (var edge in Edges(point))
            {
                int next = cost + edge.Cost;
                if (Blocked.Contains((point, edge.To)) || costs.TryGetValue(edge.To, out var old) && old <= next) continue;
                costs[edge.To] = next;
                paths[edge.To] = edge;
                todo.Enqueue((edge.To, next), next + 6 * edge.To.Distance(goal));
            }
        }
        return null;
    }
}
