using Entity = dc.Entity;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.death;
using dc.en.mob.boss.giant;

namespace CoopFixes;

public sealed partial class Entry
{
    // Use the remote combat shell only for the duration of a targeting
    // decision. The vanilla threat tables and the saved nemesis stay local.
    private readonly struct Pursuit : IDisposable
    {
        private readonly Mob actor;
        private readonly Entity? previous;
        private readonly Entity? temporary;

        public Pursuit(Mob mob)
        {
            actor = mob;
            try
            {
                if (SelectedGuest(mob) is not { } guest || mob.aiLocked()) return;
                previous = mob.nemesisTarget;
                temporary = guest;
                mob.nemesisTarget = guest;
            }
            catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Setting pursuit"); }
        }

        public void Dispose()
        {
            try
            {
                if (temporary != null && !actor.destroyed &&
                    actor.nemesisTarget?.HashlinkPointer == temporary.HashlinkPointer)
                    actor.nemesisTarget = previous;
            }
            catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Restoring pursuit"); }
        }
    }

    private static void InstallPursuit()
    {
        // Overrides have distinct Hashlink functions. Hooking only Mob would
        // miss the native pathfinders which copy nemesisTarget back to aTarget.
        Hook_Behemoth.behaviourAi += (orig, boss) => { using var scope = new Pursuit(boss); orig(boss); };
        Hook_Beholder.behaviourAi += (orig, boss) => { using var scope = new Pursuit(boss); orig(boss); };
        Hook_TimeKeeper.behaviourAi += (orig, boss) => { using var scope = new Pursuit(boss); orig(boss); };
        Hook_GardenerBoss.behaviourAi += (orig, boss) => { using var scope = new Pursuit(boss); orig(boss); };
        Hook_KingsHand.behaviourAi += (orig, boss) => { using var scope = new Pursuit(boss); orig(boss); };
        Hook_Collector.behaviourAi += (orig, boss) => { using var scope = new Pursuit(boss); orig(boss); };
        Hook_Queen.behaviourAi += (orig, boss) => { using var scope = new Pursuit(boss); orig(boss); };
        Hook_DookuBeast.behaviourAi += (orig, boss) => { using var scope = new Pursuit(boss); orig(boss); };
        Hook_AmazonBrutal.behaviourAi += (orig, boss) => { using var scope = new Pursuit(boss); orig(boss); };
        Hook_AmazonSurvival.behaviourAi += (orig, boss) => { using var scope = new Pursuit(boss); orig(boss); };
        Hook_AmazonTactic.behaviourAi += (orig, boss) => { using var scope = new Pursuit(boss); orig(boss); };

        // These decisions read game.hero directly, even with a valid aTarget.
        // Adjust the specific aim point, never the Hero or its coordinates.
        dc.tool.skill.Hook_OldMobSkill.prepareOnOwnerTarget += (orig, skill, useTarget, data) =>
        {
            try
            {
                if (skill.owner is Death or Medusa && skill.owner is Mob boss &&
                    SelectedGuest(boss) is { } guest && boss.aTarget?.HashlinkPointer == guest.HashlinkPointer)
                    boss.lookAt(guest);
            }
            catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Facing attack target"); }
            return orig(skill, useTarget, data);
        };
        Hook_Medusa.medusaLookUpdate += (orig, medusa) =>
        {
            try
            {
                if (SelectedGuest(medusa) is { } guest && medusa.aTarget?.HashlinkPointer == guest.HashlinkPointer)
                    medusa.lookAt(guest);
            }
            catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Facing Medusa gaze"); }
            orig(medusa);
        };
        Hook_AmazonTactic.getShootingTarget += (orig, archer) =>
        {
            var point = orig(archer);
            try
            {
                if (point != null && archer.curTargetIsHero && archer.curTargetEntity is Hero &&
                    SelectedGuest(archer) is { } guest)
                {
                    var aim = new dc.tool.CPoint(guest.cx, guest.cy);
                    archer.curTargetEntity = guest;
                    return aim;
                }
            }
            catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Aiming Servant shot"); }
            return point!;
        };
        Hook_DookuBeast.startAction += (orig, boss, action, queued) =>
        {
            bool started = orig(boss, action, queued);
            try
            {
                if (started && action is DookuBeastAction.OnHeroHeadLaser && SelectedGuest(boss) is { } guest)
                {
                    boss.headlaserTargetX = guest.cx * 24;
                    boss.headlaserTargetY = guest.cy * 24;
                }
            }
            catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Aiming Dracula laser"); }
            return started;
        };
        Hook_Death.hoverHero += (orig, boss) =>
        {
            var dx = boss.dx;
            var dy = boss.dy;
            orig(boss);
            try
            {
                if (SelectedGuest(boss) is not { } guest) return;
                double clock = dc.pr.Game.Class.ME.framesToSec(dc.pr.Game.Class.ME.ftime);
                var impulse = CoopRules.AimImpulse(boss.dx - dx, boss.dy - dy,
                    (guest.cx + guest.xr - boss.cx - boss.xr) * 24 + Math.Cos(2 * clock) * 120,
                    (guest.cy + guest.yr - boss.cy - boss.yr) * 24 - guest.hei - 48 + boss.hei * .5);
                boss.dx = dx + impulse.X;
                boss.dy = dy + impulse.Y;
            }
            catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Steering Death"); }
        };
        Hook_HandBase.updateStomp += (orig, hand) =>
        {
            double dx = hand.dx, dy = hand.dy;
            orig(hand);
            try
            {
                // Update 35's tracking and dropping cooldowns are separate.
                // Redirect only the lateral tracking impulse before the slam.
                const int tracking = 1088421888, dropping = 144703488;
                if (SelectedGuest(hand) is not { } guest || !hand.cd.fastCheck.exists(tracking) ||
                    hand.cd.fastCheck.exists(dropping) || hand.giant is not { } giant) return;
                double goal = Math.Clamp(guest.cx + guest.xr, giant.combatZoneCXMin + 2, giant.combatZoneCXMax - 2);
                var impulse = CoopRules.AimImpulse(hand.dx - dx, hand.dy - dy, goal - hand.cx - hand.xr,
                    giant.combatZoneCYMax - 6 - hand.cy - hand.yr);
                hand.dx = dx + impulse.X;
                hand.dy = dy + impulse.Y;
            }
            catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Steering Giant hand"); }
        };
    }
}
