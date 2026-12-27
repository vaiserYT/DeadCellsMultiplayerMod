using dc.en.inter;
using dc.en.inter.elevator;
using dc.en.inter.door;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;

namespace CoopFixes;

public sealed partial class Entry
{
    private static readonly Func<string> LevelKey =
        Bind<Func<string>>(typeof(InteractionSync), "GetFixtureLevelKey");
    private static bool replaying;
    private const string LiftEvent = "coopfix_lift";
    private const string ThroneEvent = "coopfix_throne";

    // onStep runs while the car is already moving. Only a floor request should
    // start a new trip. Keep the native acceleration and rider collision code.
    private static void InstallLifts()
    {
        Hook_SimpleElevator.onActivate += (orig, car, hero, hold) =>
        {
            orig(car, hero, hold);
            SendTrip(car);
        };
        Hook_SimpleElevator.onDistantTrigger += (orig, car, button, actor) =>
        {
            orig(car, button, actor);
            SendTrip(car);
        };
        Hook_MultiFloorElevator.onActivate += (orig, car, hero, hold) =>
        {
            orig(car, hero, hold);
            SendTrip(car);
        };
        Hook_MultiFloorElevator.onDistantTrigger += (orig, car, button, actor) =>
        {
            orig(car, button, actor);
            SendTrip(car);
        };
    }

    private static void SendTrip(Elevator car)
    {
        if (replaying || ModEntry._net is not { IsAlive: true, HasRemote: true } net) return;
        try
        {
            if (car.destroyed || !car.isMoving() || car._level?.HashlinkPointer != ModEntry.me?._level?.HashlinkPointer) return;
            var floor = (int)Math.Round(car.ty / 24) - 1;
            var kind = car is MultiFloorElevator ? "m" : "s";
            var level = LevelKey();
            if (string.IsNullOrEmpty(level)) return;
            net.SendInterFixture(LiftEvent, car.cx, car.yTop, $"{kind}:{car.yBottom}:{floor}", level);
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Sending lift destination"); }
    }

    // An echoed step can knock a rider down. An isolated position write
    // bypasses the update that carries the hero and moves collision rows.
    private static bool AllowPlatformStep(Elevator __0) =>
        __0 is not (SimpleElevator or MultiFloorElevator) && AllowPlatformCorrection(__0);

    private static bool AllowPlatformCorrection(Elevator __0)
    {
        try
        {
            if (__0 == null || __0.destroyed || __0.isMoving()) return false;
            var hero = ModEntry.me;
            if (hero == null || hero._level?.HashlinkPointer != __0._level?.HashlinkPointer) return true;
            if (__0.isSnapping(hero) || CoopRules.Riding(__0.cx, __0.cWid, (__0.cy + __0.yr) * 24,
                    hero.cx, (hero.cy + hero.yr) * 24)) return false;
            // Do not let an old in-flight sample undo a completed trip.
            return __0 is not (SimpleElevator or MultiFloorElevator);
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Checking lift state"); return false; }
    }

    private static IEnumerable<T> Entities<T>(dc.pr.Level level) where T : dc.Entity
    {
        var seen = new HashSet<nint>();
        foreach (var list in new[] { level.entities, level.qTreeEntities })
        {
            if (list == null) continue;
            for (int i = 0; i < list.length; i++)
                if (list.getDyn(i) is T e && !e.destroyed && seen.Add(e.HashlinkPointer))
                    yield return e;
        }
    }

    private static void ReceiveFixtures(List<InterFixtureEvent> __0)
    {
        if (ModEntry.me is not { _level: { } level } hero ||
            ModEntry._net is not { IsAlive: true } net || __0 == null) return;
        for (int i = 0; i < __0.Count;)
        {
            var ev = __0[i];
            if (ev.Kind is not (LiftEvent or ThroneEvent)) { i++; continue; }
            // These are transient actions, never add them to the world's replay ledger.
            __0.RemoveAt(i);
            try
            {
                if (ev.UserId <= 0 || ev.UserId == net.id || ev.LevelId.Length == 0 || ev.LevelId != LevelKey()) continue;
                if (ev.Kind == ThroneEvent) { ReceiveRune(net, level, ev); continue; }
                foreach (var car in Entities<Elevator>(level))
                {
                    if (car.cx != ev.Cx || car.yTop != ev.Cy || car is not (SimpleElevator or MultiFloorElevator) ||
                        !CoopRules.TryTrip(ev.Action, car.yBottom, car.yTop, car is MultiFloorElevator, out int dest))
                        continue;
                    if (car.isMoving() || car.cy == dest) break;
                    replaying = true;
                    if (car is MultiFloorElevator multi && multi.elevatorDoors is { } doors)
                    {
                        for (int d = 0; d < doors.length; d++)
                            if (doors.getDyn(d) is ElevatorDoor door && !door.destroyed && door.cy == dest)
                            {
                                multi.onDistantTrigger(door, hero);
                                break;
                            }
                    }
                    else if (car is SimpleElevator simple && (car.cy == car.yTop || car.cy == car.yBottom))
                        simple.onActivate(hero, false);
                    break;
                }
            }
            catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Receiving {Kind}", ev.Kind); }
            finally { replaying = false; }
        }
    }
}
