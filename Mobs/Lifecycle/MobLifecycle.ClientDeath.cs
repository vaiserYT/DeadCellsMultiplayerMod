using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobLifecycle
    {
        /// <summary>
        /// Delay vanilla onDie only while the client replica is sleeping.
        /// The frame flush and postUpdate share the same single-consumer path.
        /// </summary>
        private bool TryDeferCulledClientMobDeath(Mob mob)
        {
            if (mob == null)
                return false;
            if (IsHost(LobbySession.NetRef))
                return false;

            // Only defer truly culled/sleeping mobs. Visible or locally awake mobs can run the
            // authoritative death immediately; deferring those is what created 0-HP frozen ghosts
            // on the client after the host had already removed the enemy.
            if (!IsMobCulledLocally(mob))
                return false;

            try { mob.life = 0; } catch { }
            lock (Sync)
                _pendingCulledMobDeaths.Add(mob);
            return true;
        }

        /// <summary>
        /// Return true only when this call consumed a pending death.
        /// </summary>
        internal bool TryRunPendingCulledMobDeath(Mob mob)
        {
            if (mob == null)
                return false;

            lock (Sync)
            {
                if (_pendingCulledMobDeaths.Count == 0 || !_pendingCulledMobDeaths.Contains(mob))
                    return false;
            }

            if (!SafeDestroyed(mob) && IsMobCulledLocally(mob))
                return false;

            lock (Sync)
            {
                if (!_pendingCulledMobDeaths.Remove(mob))
                    return false;
            }
            RunAuthoritativeClientDeathNow(mob);
            return true;
        }

        internal void ApplyAuthoritativeLifeState(Mob mob, int targetLife, int targetMaxLife)
        {
            if (mob == null)
                return;

            if (targetMaxLife > 0 && mob.maxLife != targetMaxLife)
                mob.maxLife = targetMaxLife;

            var isReplica = IsClient(LobbySession.NetRef);
            if (isReplica)
                targetLife = FilterClientPredictedLife(mob, targetLife);

            var clampedLife = ClientMobState.ReplicaLife(targetLife, mob.maxLife, fromHost: isReplica);

            if (mob.life == clampedLife)
            {
                // Host may report life=0 after the local client already lost the HP bar but never ran
                // the death/despawn branch. Force that branch once for non-boss mobs so rune elites and
                // normal mobs do not stay as invisible/unkillable ghosts.
                if (clampedLife <= 0 && !BossSyncHelpers.IsBossMob(mob))
                    ForceNonBossAuthoritativeDeath(mob);
                else if (clampedLife <= 0)
                    MarkClientBossAuthoritativeZeroLife(mob);
                return;
            }

            var wasAlive = mob.life > 0;
            mob.life = clampedLife;

            if (mob.life > 0 && BossSyncHelpers.IsBossMob(mob))
            {
                // Positive authoritative HP means the encounter continues (multi-phase rebuild):
                // cancel any pending zero-life force-death before granting the presentation lease.
                ClearClientBossAuthoritativeZeroLife(mob);
                session.Ai.MarkClientBossPresentationLease(mob);
            }

            if (mob.life <= 0 && wasAlive)
            {
                if (BossSyncHelpers.IsBossMob(mob))
                {
                    // The MOBDIE packet remains the preferred completion path; the watchdog only
                    // steps in if that packet never resolves within the grace window.
                    MarkClientBossAuthoritativeZeroLife(mob);
                    return;
                }

                if (TryDeferCulledClientMobDeath(mob))
                    return;

                try
                {
                    if (!mob.destroyed)
                    {
                        RunWithAuthoritativeClientMobDie(mob, () =>
                        {
                            RunWithSuppressedMobDieSend(() =>
                            {
                                mob.life = 0;
                                mob.onDie();
                            });
                        });
                    }

                    var animManager = session.Replication.GetMobAnimManager(mob);
                    if (animManager?.stack != null)
                    {
                        while (animManager.stack.length > 0)
                            animManager.stack.pop();
                    }
                }
                catch
                {
                }
            }
        }

        private void ForceNonBossAuthoritativeDeath(Mob mob)
        {
            if (mob == null)
                return;

            try
            {
                if (mob.destroyed)
                    return;
            }
            catch
            {
            }

            if (TryDeferCulledClientMobDeath(mob))
                return;

            try
            {
                TryWakeMobForForcedSimulation(mob);
                RunWithAuthoritativeClientMobDie(mob, () =>
                {
                    RunWithSuppressedMobDieSend(() =>
                    {
                        mob.life = 0;
                        mob.onDie();
                    });
                });
            }
            catch
            {
                try
                {
                    mob.isOutOfGame = true;
                    mob.isOnScreen = false;
                }
                catch
                {
                }
            }
        }
    }
}
