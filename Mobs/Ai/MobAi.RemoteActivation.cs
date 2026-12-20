using dc;
using dc.en;
using Serilog;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>
    /// Host-side activation pass for enemies that are near a REMOTE player but far from the host's
    /// own hero.
    /// </summary>
    /// <remarks>
    /// Dead Cells culls entities against <c>game.hero</c>. On the host that is the host's character,
    /// so an enemy standing next to the second player - but off the host's screen - is marked
    /// <c>isOutOfGame</c> and vanilla stops driving its behaviour tree.
    ///
    /// Every host-side targeting and wake routine the mod had was invoked from
    /// <c>Hook_Mob_preUpdate</c> (<c>TryApplyHostClientVisibilityInterest</c>,
    /// <c>TryAssignHostAttackTarget</c>, <c>TryMaintainHostBossSurvivorTarget</c>), and
    /// <c>TryRepairHostMobAfterPlayerCombatStateChange</c> additionally skips any mob matching
    /// <c>isOutOfGame &amp;&amp; !isOnScreen</c>. In other words the remedy for "this mob is culled"
    /// only ran for mobs that were not culled. That is the shared root cause behind three reported
    /// symptoms at once:
    ///   - malaise/dynamic mobs that appear on the client but stand still and do nothing,
    ///   - enemies that never aggro the second player when the host is elsewhere,
    ///   - bosses that stop fighting a survivor because the host's character walked away or died.
    /// A dormant mob never acquires a target, so <c>HasValidLivingPlayerCombatTarget</c> stays false,
    /// <c>ResolveHostMobSyncPriority</c> reports Dormant, and almost no state is streamed for it.
    ///
    /// This pass gives those routines a driver that does not depend on vanilla choosing to update
    /// the mob. It only ever runs on the host, only while a living remote player exists, and only
    /// promotes mobs inside a bounded box around that player - so ordinary distance culling is left
    /// intact everywhere else. The host stays the sole authority: the mob is handed to the same
    /// shared <see cref="TryAssignHostAttackTarget"/> path used by every other enemy, with all of its
    /// guards (AI lock, queued/charging skill, retention envelope, switch cooldown) unchanged.
    /// </remarks>
    internal sealed partial class MobAi
    {
        /// <summary>
        /// Roughly one screen around the remote player. Wide enough that a mob is simulated before
        /// the second player is in weapon range, narrow enough that the host is not forced to run
        /// the whole level.
        /// </summary>
        private const double HostRemoteActivationRangeXPx = 24.0 * 32.0;

        private const double HostRemoteActivationRangeYPx = 24.0 * 18.0;

        /// <summary>Tracked mobs examined per frame. The cursor wraps, so every mob is revisited.</summary>
        private const int HostRemoteActivationScanBudgetPerFrame = 96;

        private const long HostRemoteActivationLogIntervalMs = 5000;
        private int _hostRemoteActivationCursor;
        private long _hostRemoteActivationLastLogMs;
        private readonly List<Entity> _hostRemoteActivationPlayers = new();
        private readonly List<Mob> _hostRemoteActivationMobs = new();

        /// <summary>
        /// Collects remote players that are alive, not downed and on this host's current level.
        /// Returns false when there is nobody to activate for, which is the common single-player and
        /// "client is on another floor" case and costs nothing.
        /// </summary>
        private bool TryCollectLivingRemotePlayers(List<Entity> destination)
        {
            destination.Clear();

            var clients = ModEntry.clients;
            var clientIds = ModEntry.clientIds;
            if (clients == null || clientIds == null)
                return false;

            var count = System.Math.Min(clients.Length, clientIds.Length);
            for (var i = 0; i < count; i++)
            {
                if (clientIds[i] <= 0)
                    continue;

                var client = clients[i];
                if (client == null)
                    continue;

                // IsHardInvalidPlayerTargetEntity already folds together destroyed/dead/untargetable,
                // the downed state and the "is this entity even on our level" identity check.
                try
                {
                    if (IsHardInvalidPlayerTargetEntity(client))
                        continue;
                }
                catch
                {
                    continue;
                }

                destination.Add(client);
            }

            return destination.Count > 0;
        }

        private bool IsMobNearAnyRemotePlayer(Mob mob, List<Entity> remotePlayers)
        {
            for (var i = 0; i < remotePlayers.Count; i++)
            {
                if (IsWithinRangeBox(mob, remotePlayers[i], HostRemoteActivationRangeXPx, HostRemoteActivationRangeYPx))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Runs once per host frame from the mob-sync frame loop, before the dirty queue is flushed
        /// so anything activated here streams out on the same frame.
        /// </summary>
        internal void RunHostRemotePlayerActivationPass(NetNode net)
        {
            if (!IsHost(net) || session.Registry.IsSyncQuiescedForTransition())
                return;
            if (!session.Registry.IsIncomingMobIdentityReady())
                return;
            if (!TryCollectLivingRemotePlayers(_hostRemoteActivationPlayers))
                return;

            uint scanInterval;
            lock (Sync)
            {
                var total = session.Registry.Count;
                if (total <= 0)
                {
                    _hostRemoteActivationCursor = 0;
                    _hostRemoteActivationMobs.Clear();
                    return;
                }

                if (_hostRemoteActivationCursor >= total)
                    _hostRemoteActivationCursor = 0;

                _hostRemoteActivationMobs.Clear();
                // Skipping a frame between scans of a large biome is not a new wake.
                scanInterval = (uint)((total + HostRemoteActivationScanBudgetPerFrame - 1)
                    / HostRemoteActivationScanBudgetPerFrame);
                var budget = System.Math.Min(HostRemoteActivationScanBudgetPerFrame, total);
                for (var scanned = 0; scanned < budget; scanned++)
                {
                    var mob = session.Registry.Mobs[_hostRemoteActivationCursor];
                    _hostRemoteActivationCursor++;
                    if (_hostRemoteActivationCursor >= total)
                        _hostRemoteActivationCursor = 0;

                    if (mob != null)
                        _hostRemoteActivationMobs.Add(mob);
                }
            }

            // Target selection reads game state and takes Sync internally; never call it under lock.
            var activated = 0;
            for (var i = 0; i < _hostRemoteActivationMobs.Count; i++)
                activated += TryActivateHostMobForRemotePlayer(_hostRemoteActivationMobs[i], scanInterval) ? 1 : 0;

            _hostRemoteActivationMobs.Clear();

            if (activated <= 0)
                return;

            var now = Environment.TickCount64;
            if (now - _hostRemoteActivationLastLogMs < HostRemoteActivationLogIntervalMs)
                return;

            _hostRemoteActivationLastLogMs = now;
            Log.Information(
                "[MobAI] host activated mobs near remote player count={Count} remotePlayers={Players}",
                activated,
                _hostRemoteActivationPlayers.Count);
        }

        /// <summary>
        /// Un-culls a single mob that the host would otherwise not simulate and lets the shared
        /// target-selection path consider both players for it. Returns true when the mob actually
        /// needed waking, so the caller can report a meaningful rate rather than a per-frame count.
        /// </summary>
        private bool TryActivateHostMobForRemotePlayer(Mob mob, uint scanInterval)
        {
            if (mob == null || !session.Registry.IsSyncMob(mob) || !IsMobHostileToPlayers(mob))
                return false;

            bool wasDormant;
            try
            {
                if (mob.destroyed || mob.life <= 0)
                    return false;

                wasDormant = mob.isOutOfGame || !mob.isOnScreen;
            }
            catch
            {
                return false;
            }

            if (!IsMobNearAnyRemotePlayer(mob, _hostRemoteActivationPlayers))
                return false;

            if (wasDormant)
            {
                // Bring the mob back into vanilla simulation so its own behaviour tree runs. The
                // host owns AI either way - this only restores the simulation that proximity culling
                // took away because the measurement was made against the host's character.
                session.Replication.PromoteMobToSyncVisibleState(mob);

                if (session.Registry.TryGetMobSyncId(mob, out var id) && id > 0)
                {
                    lock (Sync)
                    {
                        if (activity.BeginWake(id, scanInterval))
                            session.Replication.EnqueueHostMobDirtyLocked(id, MobReplication.HostMobDirtyFlags.State | MobReplication.HostMobDirtyFlags.ForceState);
                        else if (!session.Replication.IsMobClientVisibleForSync(id))
                            session.Replication.QueueRemotePatrolMoveLocked(mob, id);
                    }
                }
            }

            // Shared path, same guards as every other enemy: it no-ops when the mob already holds a
            // relevant target, has a queued/charging skill, or has its AI locked by a script.
            TryAssignHostAttackTarget(mob);

            return wasDormant;
        }
    }
}
