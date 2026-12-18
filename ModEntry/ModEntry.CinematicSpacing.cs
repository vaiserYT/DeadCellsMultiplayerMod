using dc.en;
using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod.Ghost.Rendering;
using Spot = DeadCellsMultiplayerMod.Ghost.Rendering.CinematicSpacing.Spot;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // Run after KingActions: the native scene can set an absolute X even when
    // Hero.update is suspended. The offset never goes into setPosPixel or POSE.
    private static void SpaceCinematicPlayers(int localId, Hero hero, HSprite body, bool localScene, int peers)
    {
        int moving = localScene ? peers : 0;
        if (!localScene)
            for (int i = 0; i < clients.Length; i++)
                if ((peers & (1 << i)) != 0 && clients[i].Actions.InScene)
                    moving |= 1 << i;
        if (moving == 0 || hero._level?.map is not { } map) return;

        Span<Spot> occupied = stackalloc Spot[clients.Length + 1];
        int count = 0;
        if (hero.visible && body.visible && body.alpha > .01)
            occupied[count++] = new(localId, body.x, body.y);

        // Reserve players outside the scene first. Slot order follows player
        // IDs, so equal positions give stable results with three or four peers.
        Span<Spot> candidates = stackalloc Spot[clients.Length];
        candidates.Clear();
        for (int i = 0; i < clients.Length; i++)
        {
            if ((peers & (1 << i)) == 0) continue;
            var ghost = clients[i];
            if (!ghost.visible || ghost._level?.HashlinkPointer != hero._level.HashlinkPointer ||
                ghost.spr is not { destroyed: false, visible: true, alpha: > .01 } sprite) continue;
            var spot = new Spot(clientIds[i], sprite.x, sprite.y);
            if ((moving & (1 << i)) == 0) occupied[count++] = spot;
            else candidates[i] = spot;
        }
        for (int i = 0; i < clients.Length; i++)
        {
            if ((moving & (1 << i)) == 0 || candidates[i].Id <= 0) continue;
            var spot = candidates[i];
            for (int j = 0; j < count; j++)
            {
                if (!CinematicSpacing.Overlaps(spot, occupied[j])) continue;
                var (left, right) = SceneBounds(map, spot);
                var x = CinematicSpacing.Place(spot, occupied[..count], left, right);
                if (x != spot.X) clients[i].Actions.SpaceBody(clients[i].spr, x);
                spot = spot with { X = x };
                break;
            }
            occupied[count++] = spot;
        }
    }

    private static (double, double) SceneBounds(dc.level.LevelMap map, Spot actor)
    {
        int width = map.wid, height = map.hei;
        int cx = (int)Math.Floor(actor.X / 24), cy = (int)Math.Floor((actor.Y - 1) / 24);
        var grid = map.collisions;
        if (cx < 0 || cx >= width || cy < 1 || cy + 1 >= height ||
            grid == null || grid.length < (long)width * height) return (actor.X, actor.X);

        int Tile(int x, int y) => (int)grid.getDyn(y * width + x);
        static bool Wall(int tile) => (tile & 1) != 0 && (tile & (8 | 64)) == 0;
        bool grounded = (Tile(cx, cy + 1) & 513) != 0;
        double Limit(int dir)
        {
            for (int step = 1; step <= CinematicSpacing.Reach / 24 + 1; step++)
            {
                int x = cx + step * dir;
                if (x < 0 || x >= width || Wall(Tile(x, cy)) || Wall(Tile(x, cy - 1)) ||
                    (grounded && (Tile(x, cy + 1) & 513) == 0))
                {
                    double edge = dir < 0 ? (x + 1) * 24 + 10 : x * 24 - 10;
                    return actor.X + dir * Math.Clamp(dir * (edge - actor.X), 0, CinematicSpacing.Reach);
                }
            }
            return actor.X + dir * CinematicSpacing.Reach;
        }
        return (Limit(-1), Limit(1));
    }
}
