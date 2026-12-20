using System.Runtime.InteropServices;
using dc.en;
using dc.en.inter;
using DeadCellsMultiplayerMod.Tools;

namespace DeadCellsMultiplayerMod;

internal sealed record FusionAltar(int cx, int cy)
{
    // A stand-alone prop on the way out. Never borrow an interactable's
    // position or activation volume, even in a passage without the mutation shop.
    internal static FusionAltar? Locate(Hero hero)
    {
        var level = hero._level;
        var map = level.map;
        var grid = map.collisions;
        int w = map.wid, h = map.hei;
        if (w <= 0 || h <= 0 || (long)w * h > 2000000 || grid.length < w * h || grid.bytes == 0) return null;
        int[] cells = new int[w * h];
        Marshal.Copy(grid.bytes, cells, 0, cells.Length);
        var avoid = new List<(int x, int distance)>();
        foreach (var e in LevelEntityScan.OfType<dc.Entity>(level))
        {
            if (e.destroyed) continue;
            if (e is Examinable obj && obj.customId?.ToString() == "pile") avoid.Add((e.cx, 15));
            else if (e is Exit or dc.en.inter.door.BasicDoor) avoid.Add((e.cx, 4));
            else if (e is Interactive) avoid.Add((e.cx, 6));
        }
        // The final lighthouse stairway has a walk-in trigger instead of a
        // destination door. Objects on the floors below must not block the landing.
        var top = LevelEntityScan.OfType<ExitToQueenTrigger>(level).Find(e => !e.destroyed);
        if (top != null)
        {
            var props = LevelEntityScan.OfType<Interactive>(level);
            for (int y = top.cy + 5; y < Math.Min(h - 1, top.cy + 45); y++)
            {
                var sameFloor = props.Where(e => !e.destroyed && Math.Abs(e.cy - y) <= 3)
                    .Select(e => (e.cx, 4)).ToList();
                var spot = Find(cells, w, h, Math.Min(w - 1, top.cx + 20), y, top.cx, sameFloor) ??
                           Find(cells, w, h, Math.Max(0, top.cx - 20), y, top.cx, sameFloor);
                if (spot != null) return spot;
            }
        }
        var exits = LevelEntityScan.OfType<Exit>(level).Where(e => !e.destroyed).ToArray();
        var entrance = exits.FirstOrDefault(e => e.destLevel == null);
        int sx = entrance?.cx ?? hero.cx, sy = entrance?.cy ?? hero.cy;
        var exit = exits.Where(e => e.destLevel != null).MaxBy(e => Math.Abs(e.cx - sx))
            ?? exits.MaxBy(e => Math.Abs(e.cx - sx));
        return Find(cells, w, h, sx, sy, exit?.cx ?? w / 2, avoid, exit?.cy);
    }

    internal static FusionAltar? Find(int[] cells, int w, int h, int sx, int sy, int exit,
        List<(int x, int distance)> avoid, int? exitY = null)
    {
        bool Floor(int x, int y) => x >= 0 && x < w && y >= 2 && y + 1 < h &&
            (cells[(y + 1) * w + x] & 9) != 0 && (cells[y * w + x] & 25) == 0 &&
            (cells[(y - 1) * w + x] & 25) == 0 && (cells[(y - 2) * w + x] & 25) == 0;
        // Start four tiles in front of the outgoing gate, including reversed
        // layouts and passages where the entrance and exit are on different floors.
        int direction = exit < sx ? -1 : 1;
        int row = exitY ?? sy;
        ReadOnlySpan<int> rows = [row, row - 1, row + 1];
        for (int step = 4; step < Math.Abs(exit - sx); step++)
        {
            int x = exit - direction * step;
            if (avoid.Any(a => Math.Abs(x - a.x) < a.distance)) continue;
            foreach (int y in rows)
            {
                if (Floor(x, y) && Floor(x - 1, y) && Floor(x + 1, y) &&
                    Floor(x - 2, y) && Floor(x + 2, y)) return new(x, y);
            }
        }
        return null;
    }
}
