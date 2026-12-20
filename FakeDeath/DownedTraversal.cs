using dc.en;
using dc.en.inter;
using dc.en.inter.zdoor;
using DeadCellsMultiplayerMod.Tools;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private long _lastHeadUse;

    private static bool ReturnDoor(ZDoor door) =>
        door._level.isSubLevel && !door.lockZDoor && door.destMap != null && (door switch
        {
            RunicZDoor rune => rune.isArrival && !rune.isSealed,
            ChallengeZDoor challenge => challenge.isArrival,
            ConditionalZDoor conditional => conditional.isArrival,
            TeleportZDoor teleport => teleport.isExit,
            // A plain exit in Stilt Village is unvisited until its first use.
            // Some rooms have no "from" level. Only infer the return route
            // when there is a single door, never for a locked/special door.
            _ => door.visited || (door.GetType() == typeof(ZDoor) &&
                (door._level.from?.map?.HashlinkPointer == door.destMap.HashlinkPointer ||
                 LevelEntityScan.OfType<ZDoor>(door._level).TrueForAll(other =>
                     other.destroyed || other.HashlinkPointer == door.HashlinkPointer)))
        });

    private void RegisterReturnStones()
    {
        // Stones fire on press, before the revive hold can finish. Only
        // reserve the input while a revive is actually possible.
        bool Reviving(Hero hero) => hero != null && !_localFakeDead && _net?.IsAlive == true &&
            _remoteDowned.Count != 0 && me?.HashlinkPointer == hero.HashlinkPointer &&
            HasReviveCharge() && FindNearestReviveTarget() != null;

        Hook_SubTeleporter.onActivate += (orig, stone, hero, held) =>
        {
            if (!Reviving(hero)) orig(stone, hero, held);
        };
        Hook_EntranceTeleporter.onActivate += (orig, stone, hero, held) =>
        {
            if (!Reviving(hero)) orig(stone, hero, held);
        };
    }

    // The corpse never operates switches remotely. Only inspect nearby return
    // paths on a fresh press by the free head, outside the possession UI.
    private bool TryDownedTraversal(Hero hero)
    {
        if (_bodySelector != null || _hasBodyHint || _localDeadCine?.Head is not { } head ||
            hero._level.game.wasModalPause || Environment.TickCount64 < _lastHeadUse ||
            !LobbySession.BodyInteract(head.controller, true)) return false;

        Interactive? nearest = null;
        double limit = 2.25 * 2.25;
        foreach (var item in LevelEntityScan.OfType<Interactive>(hero._level))
        {
            if (item.destroyed || item is not (VineLadder or SubTeleporter or EntranceTeleporter or ZDoor)) continue;
            double dx = head.cx + head.xr - item.cx - .5, dy = head.cy + head.yr - item.cy - 1;
            double distance = dx * dx + dy * dy;
            if (distance > limit || item is VineLadder { used: true } ||
                item is ZDoor door && !ReturnDoor(door)) continue;
            nearest = item;
            limit = distance;
        }
        if (nearest == null) return false;
        _lastHeadUse = Environment.TickCount64 + 350;
        try
        {
            switch (nearest)
            {
                case VineLadder vine when vine.canBeActivated(hero):
                    vine.activate();
                    break;
                case EntranceTeleporter back:
                    // Return stones in side rooms point at the entrance room.
                    // Use its actual doorway, never its geometric centre (wall).
                    var room = back.getTargetRoom();
                    if (room == null) break;
                    var arrival = LevelEntityScan.OfType<ZDoor>(hero._level).Find(d =>
                        !d.destroyed && ReturnDoor(d) && d.cx >= room.x && d.cx < room.x + room.wid &&
                        d.cy >= room.y && d.cy < room.y + room.hei);
                    if (arrival != null)
                    {
                        head.cancelVelocities();
                        head.setPosCase(arrival.cx, arrival.cy, .5, 1);
                    }
                    break;
                case SubTeleporter pad:
                    bool flag = false;
                    var pt = pad.getTarget(ref flag)?.pt;
                    if (pt != null && pt.cx >= 0 && pt.cy >= 0 &&
                        pt.cx < hero._level.map.wid && pt.cy < hero._level.map.hei)
                    {
                        head.cancelVelocities();
                        head.setPosCase(pt.cx, pt.cy, .5, 1);
                    }
                    break;
                case ZDoor exit:
                    // Leave the runtime-only death cinematic before switching
                    // maps. Never checkpoint a half-transitioned hero.
                    var game = hero._level.game;
                    var map = exit.destMap;
                    int link = exit.linkId;
                    PrepareDownedExit(exit, walkIn: true);
                    bool save = false, animate = false;
                    game.activateSubLevel(map, link, ref save, ref animate);
                    return true;
            }
        }
        catch (Exception ex)
        {
            _walkUntil = 0;
            Logger.Warning(ex, "[Revival] Could not use {Object}", nearest.GetType().Name);
        }
        return false;
    }
}
