namespace DeadCellsMultiplayerMod.Ghost.Rendering;

// World pixels at the feet of a sprite. The local hero and previously placed
// players are fixed. Only the presentation of a remote body may move.
internal static class CinematicSpacing
{
    internal readonly record struct Spot(int Id, double X, double Y);
    internal const int Gap = 48;
    internal const int Reach = 3 * Gap;

    internal static bool Overlaps(Spot a, Spot b, int gap = Gap) =>
        Math.Abs(a.Y - b.Y) < 44 && Math.Abs(a.X - b.X) < gap;

    internal static double Place(Spot actor, ReadOnlySpan<Spot> occupied, double minX, double maxX)
    {
        // A nearest free point is either the current X or the edge of a
        // neighbour's exclusion interval. Narrow platforms get tighter spacing.
        for (int gap = Gap; gap >= 24; gap -= 8)
        {
            double left = actor.X, right = actor.X;
            int side = 0;
            for (int pass = 0; pass < occupied.Length; pass++)
            {
                bool changed = false;
                foreach (var other in occupied)
                {
                    if (Math.Abs(other.Y - actor.Y) >= 44) continue;
                    if (side == 0 && Overlaps(actor, other, gap))
                    {
                        // Subpixel differences between two replicas standing on
                        // the same mark must not flip their order every frame.
                        side = Math.Abs(actor.X - other.X) <= 8
                            ? actor.Id.CompareTo(other.Id) : Math.Sign(actor.X - other.X);
                    }
                    if (Math.Abs(left - other.X) < gap) { left = other.X - gap; changed = true; }
                    if (Math.Abs(right - other.X) < gap) { right = other.X + gap; changed = true; }
                }
                if (!changed) break;
            }
            if (left >= minX && right <= maxX)
            {
                var difference = (right - actor.X) - (actor.X - left);
                return Math.Abs(difference) <= 16 ? (side < 0 ? left : right)
                    : difference < 0 ? right : left;
            }
            if (left >= minX) return left;
            if (right <= maxX) return right;
        }
        return actor.X;
    }
}
