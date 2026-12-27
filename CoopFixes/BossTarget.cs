using System.Runtime.CompilerServices;
using Entity = dc.Entity;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace CoopFixes;

public sealed partial class Entry
{
    private static readonly Func<Entity, bool> IsDowned =
        Bind<Func<Entity, bool>>(typeof(ModEntry), "IsEntityDownedForCombat");
    private static readonly Func<bool> BossIntro =
        Bind<Func<bool>>(typeof(ModEntry), "IsLocalBossIntroCineActive");
    private static readonly ConditionalWeakTable<Mob, BossFocus> FocusByBoss = new();

    private sealed class BossFocus
    {
        public long Session;
        public int Attacker;
        public long HitUntil;
        public int Guest;
        public long ReviewAt;
        public Func<Mob, bool>? Charging;
    }

    // Servants inherit Mob directly. Each gets its own choice. Giant and
    // Conjunctivius share one choice with their damageable parts, without
    // turning the parts into bosses for health, phases or victory tracking.
    private static Mob? Owner(Mob mob) => mob switch
    {
        HandBase hand => hand.giant,
        Eye eye => eye.giant,
        BeholderTtcl tentacle => tentacle.bldr,
        AmazonBase or Boss => mob,
        _ => BossSyncHelpers.IsBossEncounterCombatant(mob) ? mob : null
    };

    private static BossFocus Focus(Mob owner)
    {
        var state = FocusByBoss.GetOrCreateValue(owner);
        long session = Generation();
        if (state.Session != session)
        {
            state.Session = session;
            state.Attacker = state.Guest = 0;
            state.HitUntil = state.ReviewAt = 0;
            state.Charging = null;
        }
        return state;
    }

    private static void RememberHit(Mob __0, int __1, int __2, int __3)
    {
        // DCMM calls this after applying the hit on the host. A predicted hit,
        // a rejected packet or an invulnerable phase must not change aggro.
        if (__0 == null || __1 <= 0 || __3 < 0 || __3 >= __2 ||
            ModEntry._net is not { IsHost: true, HasRemote: true } net || __1 == net.id) return;
        try
        {
            if (Owner(__0) is not { destroyed: false, life: > 0 } owner) return;
            var state = Focus(owner);
            state.Attacker = __1;
            state.HitUntil = Environment.TickCount64 + 2500;
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Reading boss hit"); }
    }

    private static bool LiveGuest(Mob boss, Entity? entity) =>
        entity is KingSkin { destroyed: false, life: > 0, _targetable: true } &&
        entity._level?.HashlinkPointer == boss._level?.HashlinkPointer && !IsDowned(entity);

    private static double Tiles(Mob boss, Entity actor)
    {
        double x = actor.cx + actor.xr - boss.cx - boss.xr;
        double y = actor.cy + actor.yr - boss.cy - boss.yr;
        return Math.Sqrt(x * x + y * y);
    }

    private static bool PlayerTargets(Mob mob) =>
        mob.aTarget is null or Hero or KingSkin && mob.nemesisTarget is null or Hero or KingSkin;

    // Called in DCMM's host pre-update, after its network and cinematic guards.
    private static bool ChooseBossTarget(object __instance, Mob __0)
    {
        var actor = __0;
        if (actor == null || actor is Eye ||
            ModEntry._net is not { IsHost: true, IsAlive: true, HasRemote: true } net) return true;
        try
        {
            if (Owner(actor) is not { destroyed: false, life: > 0 } boss || actor.destroyed || actor.life <= 0 ||
                ModEntry.me is not { destroyed: false } hero || boss._level == null ||
                hero._level?.HashlinkPointer != boss._level.HashlinkPointer ||
                Restarting() || BossIntro() || actor.aiLocked() || !PlayerTargets(actor)) return true;

            var state = Focus(boss);
            state.Charging ??= Method(__instance.GetType(), "HasLocalQueuedOrChargingSkill")
                .CreateDelegate<Func<Mob, bool>>(__instance);
            if (state.Charging(actor)) return true;
            // A stationary owner can be AI-locked for the whole fight while
            // the arms still run combat AI. Let a free arm refresh the same
            // decision, but never interrupt a currently charging owner.
            if (actor.HashlinkPointer != boss.HashlinkPointer && state.Charging(boss)) return true;
            long now = Environment.TickCount64;
            int id = 0;
            Entity? guest = null;
            double distance = double.PositiveInfinity;
            bool hit = false;
            for (int i = 0; i < Math.Min(ModEntry.clients.Length, ModEntry.clientIds.Length); i++)
            {
                int candidateId = ModEntry.clientIds[i];
                var candidate = ModEntry.clients[i];
                if (candidateId <= 0 || candidateId == net.id || !LiveGuest(boss, candidate)) continue;
                double d = Tiles(boss, candidate);
                bool attacked = candidateId == state.Attacker && now < state.HitUntil;
                if (!double.IsFinite(d) || d > 96 || (!attacked && d >= distance)) continue;
                (guest, id, distance, hit) = (candidate, candidateId, d, attacked);
                if (hit) break;
            }
            bool hostUp = !Down() && hero.life > 0 && !IsDowned(hero);
            if (state.ReviewAt == 0) state.ReviewAt = now + CoopRules.ReviewMs;
            bool preferGuest = CoopRules.FocusGuest(hostUp, guest != null, hit, state.Guest == id,
                Tiles(boss, hero), distance, now >= state.ReviewAt);
            int next = preferGuest ? id : 0;
            if (next != state.Guest)
            {
                state.ReviewAt = now + CoopRules.ReviewMs;
                Log.Information("[CoopFixes] {Boss} focus {Target}, host down={Down}, guest hit={Hit}",
                    boss.GetType().Name, next == 0 ? "local" : "guest", !hostUp, hit);
            }
            bool lostGuest = state.Guest != 0 && guest == null;
            state.Guest = next;
            if (guest == null && !lostGuest) return true;
            Entity? target = preferGuest ? guest : hostUp ? hero : null;
            if (target == null) return true;
            if (actor.aTarget?.HashlinkPointer != target.HashlinkPointer) actor.setAttackTarget(target);
            return false;
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Choosing boss target"); return true; }
    }

    private static Entity? SelectedGuest(Mob actor)
    {
        try
        {
            if (ModEntry._net is not { IsHost: true, IsAlive: true, HasRemote: true } ||
                Owner(actor) is not { destroyed: false, life: > 0 } owner ||
                !FocusByBoss.TryGetValue(owner, out var state) || state.Guest <= 0 || state.Session != Generation() ||
                actor.destroyed || actor.life <= 0 || !PlayerTargets(actor) || BossIntro() || Restarting()) return null;
            int index = Array.IndexOf(ModEntry.clientIds, state.Guest);
            if (index >= 0 && index < ModEntry.clients.Length && LiveGuest(actor, ModEntry.clients[index]))
                return ModEntry.clients[index];
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Reading boss target"); }
        return null;
    }

    // On the host, preserve this decision if a native callback tries to
    // reacquire the local Hero. Allow scripted clears, decoys and replicas.
    private static bool KeepBossTarget(Hook_Mob.orig_setAttackTarget __0, Mob __1, Entity __2)
    {
        if (__2 is not (Hero or KingSkin) || __1 == null ||
            ModEntry._net is not { IsHost: true, HasRemote: true }) return true;
        if (SelectedGuest(__1) is { } guest)
        {
            __0(__1, guest);
            return false;
        }
        // The normal non-boss retention rule would otherwise prevent a
        // Servant or a hand from handing aggro back to the host.
        if (__1 is AmazonBase or HandBase or BeholderTtcl && __2 is Hero &&
            __1.aTarget is KingSkin && !Down() && Owner(__1) is { } owner &&
            FocusByBoss.TryGetValue(owner, out var state) && state.Guest == 0 &&
            state.Session == Generation() && PlayerTargets(__1))
        {
            __0(__1, __2);
            return false;
        }
        return true;
    }

    private static void SendBossTarget(Mob __0, ref Entity? __4)
    {
        if (__0 != null && __4 is null or Hero or KingSkin && SelectedGuest(__0) is { } guest &&
            __0.aTarget?.HashlinkPointer == guest.HashlinkPointer) __4 = guest;
    }
}
