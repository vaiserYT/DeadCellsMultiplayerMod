using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

internal sealed partial class MobReplication
{
    private readonly HashSet<Mob> _freshMoves = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Mob, DriftWindow> _drift = new(ReferenceEqualityComparer.Instance);
    private readonly List<Mob> _checkMoves = new();
    internal int DriftRepairs { get; private set; }

    internal struct DriftWindow
    {
        private double _first, _last;
        private int _samples;

        internal bool Observe(double frame, double dx, double dy)
        {
            if (!double.IsFinite(frame) || frame <= 0 || !double.IsFinite(dx) || !double.IsFinite(dy) ||
                dx*dx + dy*dy < 96*96)
            {
                this = default;
                return false;
            }
            if (frame <= _last) return false;
            if (_samples == 0 || frame - _last > 60)
            {
                _first = frame;
                _samples = 0;
            }
            _last = frame;
            if (++_samples < 3 || frame - _first < 24) return false;
            this = default;
            return true;
        }
    }

    // Keep sleeping replicas at the last accepted host position without waking AI.
    // Ground actors stay on their own floor. Leave jumps, warps and large errors
    // to the existing collision-aware landing and multi-sample recovery paths.
    internal static bool CanFollowSleepingSample(bool gravity, double dx, double dy, double velocityY)
    {
        var distance = dx * dx + dy * dy;
        return distance is >= 1 and < 96 * 96 &&
               (!gravity || (Math.Abs(dy) <= 1 && Math.Abs(velocityY) <= .05));
    }

    // A culled entity may miss fixedUpdate altogether. Check once after consuming
    // both streams and only for fresh, generation-checked host samples.
    internal void RecoverDivergedReplicas()
    {
        lock (Sync)
        {
            if (_freshMoves.Count == 0) return;
            _checkMoves.Clear();
            _checkMoves.AddRange(_freshMoves);
            _freshMoves.Clear();
        }
        foreach (var mob in _checkMoves)
        {
            try
            {
                ClientMobState target;
                lock (Sync)
                    if (!clientMobTargets.TryGetValue(mob, out target)) continue;
                if (mob.destroyed || mob.life <= 0 || target.Life <= 0 || BossSyncHelpers.IsBossMob(mob) ||
                    GiantArenaSync.OwnsActor(mob) || session.Ai.IsClientLocalAuthority(mob) || session.Lifecycle.IsClientLocalKnockbackActive(mob))
                {
                    _drift.Remove(mob);
                    continue;
                }
                var dx = target.X - GetWorldX(mob);
                var dy = target.Y - GetWorldY(mob);
                if (dx*dx + dy*dy < 96*96)
                {
                    _drift.Remove(mob);
                    if (mob.isOutOfGame && !mob.isOnScreen && target.Time > 0 &&
                        !target.ForcePositionSnap && !target.ForceVerticalPositionSnap &&
                        CanFollowSleepingSample(mob.hasGravity, dx, dy, target.Dy) &&
                        ModEntry.me?._level?.HashlinkPointer == mob._level?.HashlinkPointer &&
                        !session.Ai.IsClientNetworkAttackActive(mob))
                    {
                        if (mob.hasGravity) SetWorldXKeepingY(mob, target.X);
                        else mob.setPosPixel(target.X, target.Y);
                    }
                    continue;
                }
                if (ModEntry.me is not { } hero || hero._level != mob._level ||
                    (!mob.isOnScreen && (System.Math.Abs(target.X - GetWorldX(hero)) > 960 ||
                                         System.Math.Abs(target.Y - GetWorldY(hero)) > 540)))
                {
                    _drift.Remove(mob);
                    continue;
                }
                _drift.TryGetValue(mob, out var window);
                if (!window.Observe(target.Time, dx, dy))
                {
                    _drift[mob] = window;
                    continue;
                }
                _drift.Remove(mob);
                if (mob.hasGravity && System.Math.Abs(target.Dy) > .05) continue;
                // Lift slightly above the authoritative floor. Do not force a
                // grounded mob through collision or cancel its current skill.
                var y = mob.hasGravity ? target.Y - 1 : target.Y;
                mob.setPosPixel(target.X, y);
                DriftRepairs++;
            }
            catch (Exception ex) { Tools.HookGuard.Report("MobSync.DriftRecovery", ex); }
        }
        _checkMoves.Clear();
    }
}
