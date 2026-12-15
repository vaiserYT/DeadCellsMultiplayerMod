using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using DeadCellsMultiplayerMod.Tools;

namespace DeadCellsMultiplayerMod.Mobs.Bosses;

/// <summary>Some bosses start their outro on lethal damage and stay at 1 HP
/// until the cinematic calls onDie. Replicating HP alone skips that callback.</summary>
internal static class BossFinaleSync
{
    private static readonly ConditionalWeakTable<Mob, object> Started = new();
    private static readonly object Marker = new();

    internal static bool IsFinale(string type, string scene, int life)
        => life == 1 && (type, scene) switch
        {
            ("Queen", "QueenDefeated" or "EndQueenPreSmash") => true,
            ("Beholder", "BeholderDeath") => true,
            ("Collector", "EndCollectorPreSmash") => true,
            ("KingsHand" or "TimeKeeper" or "MamaTick" or "Behemoth" or "GardenerBoss", "GameCinematic") => true,
            _ => false
        };

    internal static bool IsPlaying(Mob mob) =>
        mob is Boss && mob.life == 1 &&
        dc.pr.Game.Class.ME?.curCine is { destroyed: false } cine &&
        IsFinale(mob.GetType().Name, cine.GetType().Name, mob.life);

    internal static bool HasMarker(string payload)
    {
        var index = payload.IndexOf(".bf:1", StringComparison.Ordinal);
        return index >= 0 && (index + 5 == payload.Length || payload[index + 5] == '.');
    }

    internal static bool TryStart(Mob mob, string payload)
    {
        if (mob is not (Queen or Beholder or Collector or KingsHand or TimeKeeper or MamaTick or Behemoth or GardenerBoss)
            || mob.life != 1 || !HasMarker(payload)) return false;
        if (Started.TryGetValue(mob, out _)) return true;

        var game = dc.pr.Game.Class.ME;
        if (game?.hero == null || game.curLevel != mob._level || mob.destroyed) return false;
        if (game.curCine is { destroyed: false })
        {
            if (IsPlaying(mob)) Started.AddOrUpdate(mob, Marker);
            return true;
        }

        // Do not hit the replica or send damage back to the host. Only run
        // the native pre-death script. MOBDIE still owns the actual death.
        var hit = dc.tool.atk.AttackUtils.Class.createFromHero(game.hero, 1.0, null);
        if (hit == null) return false;
        Started.AddOrUpdate(mob, Marker);
        try
        {
            mob.tryToPreventDeath(hit, 1.0);
            GameTrace.Event("mob", "client boss finale started type={Type} scene={Scene}",
                mob.GetType().Name, game.curCine?.GetType().Name ?? "-");
        }
        catch (Exception ex) { HookGuard.Report("BossFinale.start", ex); }
        return true;
    }
}
