using System.Runtime.InteropServices;
using dc.en;
using dc.en.inter;
using DeadCellsMultiplayerMod.Tools;

namespace DeadCellsMultiplayerMod;

internal sealed record FusionAltar(int cx, int cy)
{
    // A stand-alone prop on the entrance walkway. Never borrow an interactable's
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
            else if (e is Interactive) avoid.Add((e.cx, 6));
        }
        var exits = LevelEntityScan.OfType<Exit>(level).Where(e => !e.destroyed).ToArray();
        var entrance = exits.FirstOrDefault(e => e.destLevel == null);
        int sx = entrance?.cx ?? hero.cx, sy = entrance?.cy ?? hero.cy;
        var exit = exits.MaxBy(e => Math.Abs(e.cx - sx));
        return Find(cells, w, h, sx, sy, exit?.cx ?? w / 2, avoid, exit?.cy);
    }

    internal static FusionAltar? Find(int[] cells, int w, int h, int sx, int sy, int exit,
        List<(int x, int distance)> avoid, int? exitY = null)
    {
        bool Floor(int x, int y) => x >= 0 && x < w && y >= 2 && y + 1 < h &&
            (cells[(y + 1) * w + x] & 9) != 0 && (cells[y * w + x] & 25) == 0 &&
            (cells[(y - 1) * w + x] & 25) == 0 && (cells[(y - 2) * w + x] & 25) == 0;
        int direction = exit < sx ? -1 : 1;
        foreach (var dy in new[] { 0, 1, -1 })
        {
            int y = sy + dy;
            if (!Floor(sx, y)) continue;
            // Derive the center from the ledge ends, independent of fractional spawn offsets.
            int left = sx, right = sx;
            while (Floor(left - 1, y)) left--;
            while (Floor(right + 1, y)) right++;
            int entrance = direction < 0 ? right : left;
            for (int step = 0; step <= right - left; step++)
            {
                int x = entrance + direction * (12 + step);
                if (x < left + 2 || x > right - 2) break;
                if (avoid.All(a => Math.Abs(x - a.x) >= a.distance)) return new(x, y);
            }
            for (int step = 11; step >= 3; step--)
            {
                int x = entrance + direction * step;
                if (x >= left + 2 && x <= right - 2 && avoid.All(a => Math.Abs(x - a.x) >= a.distance)) return new(x, y);
            }
        }
        // Sewer passages start on a tiny shelf above a long drop. Look for
        // a level stretch of the main corridor below, along the path to the exit.
        if (exitY is int row && row >= 2 && row + 1 < h)
        {
            for (int step = 12; step < Math.Abs(exit - sx); step++)
            {
                int x = sx + direction * step;
                if (!Floor(x, row) || !Floor(x - 1, row) || !Floor(x + 1, row) ||
                    !Floor(x - 2, row) || !Floor(x + 2, row)) continue;
                if (avoid.All(a => Math.Abs(x - a.x) >= a.distance)) return new(x, row);
            }
        }
        return null;
    }
}
