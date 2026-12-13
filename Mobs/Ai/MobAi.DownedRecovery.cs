using dc;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobAi
    {
        private int _playerCombatStateRevision;
        private int _lastProcessedPlayerCombatStateRevision;
        private string _lastPlayerCombatStateReason = string.Empty;
        private readonly List<Mob> _playerCombatRepairMobsScratch = new();
        private const double HostDownedRetargetMaxDistancePx = 24.0 * 45.0;
        private const double HostBossSurvivorRetargetMaxDistancePx = 24.0 * 96.0;

        /// <summary>
        /// Called only when a player actually enters/leaves the downed state. It deliberately does
        /// not run for the periodic down-state heartbeat, so a long revive wait cannot repeatedly
        /// disturb legitimate elite/boss phases.
        /// </summary>
        internal void NotifyPlayerCombatStateChanged(string reason)
        {
            // Do not sweep, wake, unlock or rewrite every enemy when a player goes down/revives.
            // Vanilla and the conservative post-update aTarget repair handle reacquisition safely.
            lock (Sync)
            {
                _lastPlayerCombatStateReason = reason ?? string.Empty;
                unchecked
                {
                    _playerCombatStateRevision++;
                }
                clientCachedAttackTargetByMob.Clear();
                hostLastSentContactTargetUserIdByMob.Clear();
            }
        }

        private void ResetPlayerCombatStateRepairLocked()
        {
            _playerCombatRepairMobsScratch.Clear();
            _lastProcessedPlayerCombatStateRevision = Volatile.Read(ref _playerCombatStateRevision);
            _lastPlayerCombatStateReason = string.Empty;
        }

        internal void RunHostPlayerCombatStateRepairIfPending()
        {
            if (!IsHost(LobbySession.NetRef))
                return;

            var revision = Volatile.Read(ref _playerCombatStateRevision);
            if (revision == Volatile.Read(ref _lastProcessedPlayerCombatStateRevision))
                return;

            string reason;
            lock (Sync)
            {
                revision = Volatile.Read(ref _playerCombatStateRevision);
                if (revision == _lastProcessedPlayerCombatStateRevision)
                    return;

                _lastProcessedPlayerCombatStateRevision = revision;
                reason = _lastPlayerCombatStateReason;
                _playerCombatRepairMobsScratch.Clear();
                for (var i = 0; i < session.Registry.Count; i++)
                {
                    var mob = session.Registry.Mobs[i];
                    if (mob != null)
                        _playerCombatRepairMobsScratch.Add(mob);
                }
            }

            var repaired = 0;
            for (var i = 0; i < _playerCombatRepairMobsScratch.Count; i++)
            {
                if (TryRepairHostMobAfterPlayerCombatStateChange(_playerCombatRepairMobsScratch[i]))
                    repaired++;
            }
            _playerCombatRepairMobsScratch.Clear();

            if (repaired > 0)
            {
                Log.Information(
                    "[MobSync] repaired host mob targets after player state change reason={Reason} count={Count}",
                    reason,
                    repaired);
            }
        }

        private bool TryRepairHostMobAfterPlayerCombatStateChange(Mob mob)
        {
            if (mob == null || !session.Registry.IsSyncMob(mob) || !IsMobHostileToPlayers(mob))
                return false;

            try
            {
                if (mob.destroyed || mob.life <= 0 || (mob.isOutOfGame && !mob.isOnScreen))
                    return false;
            }
            catch
            {
                return false;
            }

            var cleared = TryClearHostMobInvalidPlayerTargets(mob);
            if (TryGetCurrentHostAttackTarget(mob, out var current))
            {
                ResetHostMobStallRecoveryMotion(mob);
                return cleared;
            }

            Entity? selected = null;
            if (TryGetCurrentHostNemesisTarget(mob, out var nemesis))
                selected = nemesis;
            else if (TryResolveDetectedHostCombatTarget(mob, out var detected))
                selected = detected;
            else
                selected = ResolveClosestLivingHostCombatTarget(mob, HostDownedRetargetMaxDistancePx);

            if (selected == null)
                return cleared;

            var allowUnlock = !BossSyncHelpers.IsBossMob(mob) &&
                              (cleared || ModEntry.HasAnyPlayerDownedForCombat());
            return TrySetHostCombatTargetExact(mob, selected, allowUnlockStaleAi: allowUnlock);
        }

        /// <summary>
        /// A boss can keep a scripted AI lock after its current player becomes downed.  Native
        /// boss code may then clear the one-shot repaired aTarget again while retaining the stale
        /// phase lock.  While (and only while) a teammate is down, keep the surviving player as
        /// the immediate attack target before vanilla updates.  We intentionally do not rewrite
        /// boss threat/nemesis containers and never unlock or cancel a real boss skill/phase.
        /// </summary>
        internal void TryMaintainHostBossSurvivorTarget(Mob mob)
        {
            if (mob == null || !IsHost(LobbySession.NetRef) || !BossSyncHelpers.IsBossMob(mob) ||
                !ModEntry.HasAnyPlayerDownedForCombat() || !IsMobHostileToPlayers(mob))
            {
                return;
            }

            try
            {
                if (mob.destroyed || mob.life <= 0 || (mob.isOutOfGame && !mob.isOnScreen))
                    return;
            }
            catch
            {
                return;
            }

            TryClearHostMobInvalidPlayerTargets(mob);
            if (TryGetCurrentHostAttackTarget(mob, out _))
                return;
            if (HasLocalQueuedOrChargingSkill(mob))
                return;

            Entity? survivor = null;
            if (TryResolveDetectedHostCombatTarget(mob, out var detected))
                survivor = detected;
            else
                survivor = ResolveClosestLivingHostCombatTarget(mob, HostBossSurvivorRetargetMaxDistancePx);

            if (survivor == null)
                return;

            try
            {
                mob.setAttackTarget(survivor);
                session.Lifecycle.TryWakeMobForForcedSimulation(mob);
            }
            catch
            {
            }
        }

        private const long HostBossAggroReviewIntervalMs = 2500;
        private const double HostBossAggroSwitchMarginPx = 24.0 * 6.0;
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob, System.Runtime.CompilerServices.StrongBox<long>> _hostBossAggroReview = new();

        // The player each boss is committed to between reviews. Vanilla boss AI resets aTarget to
        // the host's hero within moments (measured: switched to the client, back on the host by the
        // next sample), so the choice is re-applied every frame until the next review.
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob, Entity> _hostBossChosenTarget = new();

        /// <summary>
        /// Host: lets a boss turn on whichever player is clearly closer.
        /// </summary>
        /// <remarks>
        /// Vanilla boss AI only knows the host's hero, so in co-op a boss chased the host forever:
        /// measured on Time Keeper, with the client next to it and the host across the arena, the
        /// host's boss kept tgt=host in 8/8 samples. Reviewed every 2.5 s and never mid-skill, with
        /// a 6-tile margin so the boss does not flip between two players standing together.
        /// </remarks>
        internal void TryBalanceHostBossAggro(Mob mob)
        {
            if (mob == null || !IsHost(LobbySession.NetRef) || !BossSyncHelpers.IsBossMob(mob) ||
                !IsMobHostileToPlayers(mob) || ModEntry.HasAnyPlayerDownedForCombat())
                return;

            EnforceHostBossChosenTarget(mob);

            var now = Environment.TickCount64;
            var review = _hostBossAggroReview.GetValue(mob, _ => new System.Runtime.CompilerServices.StrongBox<long>(0));
            if (now - review.Value < HostBossAggroReviewIntervalMs)
                return;
            if (HasLocalQueuedOrChargingSkill(mob))
                return;
            review.Value = now;

            try
            {
                if (mob.destroyed || mob.life <= 0)
                    return;

                var closest = ResolveClosestLivingHostCombatTarget(mob, HostBossSurvivorRetargetMaxDistancePx);
                if (closest == null)
                    return;
                var current = _hostBossChosenTarget.TryGetValue(mob, out var committed) ? committed : mob.aTarget;
                if (ReferenceEquals(current, closest))
                    return;

                if (current != null && IsKnownPlayerEntity(current))
                {
                    double Dist(Entity e)
                    {
                        var dx = GetWorldX(e) - GetWorldX(mob);
                        var dy = GetWorldY(e) - GetWorldY(mob);
                        return System.Math.Sqrt(dx * dx + dy * dy);
                    }

                    if (Dist(closest) + HostBossAggroSwitchMarginPx >= Dist(current))
                        return;
                }

                _hostBossChosenTarget.AddOrUpdate(mob, closest);
                mob.setAttackTarget(closest);
            }
            catch
            {
            }
        }

        private void EnforceHostBossChosenTarget(Mob mob)
        {
            if (!_hostBossChosenTarget.TryGetValue(mob, out var chosen))
                return;
            try
            {
                if (ReferenceEquals(mob.aTarget, chosen))
                    return;
                if (!IsAcquirablePlayerCombatTargetForMob(mob, chosen, requireDetectArea: false))
                {
                    _hostBossChosenTarget.Remove(mob);
                    return;
                }
                mob.setAttackTarget(chosen);
            }
            catch
            {
            }
        }

        /// <summary>Test harness: why a host boss does or does not switch targets.</summary>
        private string SafeDiag(Func<string> read)
        {
            try { return read(); } catch { return "?"; }
        }

        internal string DescribeHostBossAggro(Mob mob)
        {
            string Name(Entity? e) => e == null ? "none" : ReferenceEquals(e, ModEntry.me) ? "host" : e.GetType().Name;
            var queued = false;
            try { queued = HasLocalQueuedOrChargingSkill(mob); } catch { }
            Entity? closest = null, current = null;
            try { closest = ResolveClosestLivingHostCombatTarget(mob, HostBossSurvivorRetargetMaxDistancePx); } catch { }
            try { current = mob.aTarget; } catch { }
            var acq = new System.Text.StringBuilder();
            void Acq(string label, Entity? e)
            {
                if (e == null) return;
                bool a = false, ident = false;
                try { a = IsAcquirablePlayerCombatTargetForMob(mob, e, requireDetectArea: false); } catch { }
                try { ident = IsEntityOnCurrentCombatIdentity(e); } catch { }
                acq.Append(' ').Append(label).Append(":acq=").Append(a ? 1 : 0).Append(",ident=").Append(ident ? 1 : 0)
                   .Append(",life=").Append(SafeDiag(() => e.life.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                   .Append(",targ=").Append(SafeDiag(() => e._targetable ? "1" : "0"))
                   .Append(",opp=").Append(SafeDiag(() => mob.isOpponent(e) ? "1" : "0"))
                   .Append(",down=").Append(SafeDiag(() => ModEntry.IsEntityDownedForCombat(e) ? "1" : "0"))
                   .Append(",dest=").Append(SafeDiag(() => e.destroyed ? "1" : "0"))
                   .Append(",shell=").Append(SafeDiag(() => IsRemotePlayerCombatShell(e) ? "1" : "0"))
                   .Append(",pres=").Append(SafeDiag(() => IsPreservablePlayerCombatTargetEntity(e) ? "1" : "0"))
                   .Append(",hard=").Append(SafeDiag(() => IsHardInvalidPlayerTargetEntity(e) ? "1" : "0"))
                   .Append(",corpse=").Append(SafeDiag(() => IsCorpseLikeCombatTargetEntity(e) ? "1" : "0"))
                   .Append(",type=").Append(e.GetType().Name)
                   .Append(",dist=").Append(((int)System.Math.Abs(GetWorldX(e) - GetWorldX(mob))).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            Acq("host", ModEntry.me);
            for (var i = 0; i < ModEntry.clients.Length; i++) Acq("client" + i, ModEntry.clients[i]);
            return $"queued={(queued ? 1 : 0)} current={Name(current)} closest={Name(closest)} downedAny={(ModEntry.HasAnyPlayerDownedForCombat() ? 1 : 0)}{acq}";
        }

        private Entity? ResolveClosestLivingHostCombatTarget(Mob mob, double maxDistancePx)
        {
            if (mob == null)
                return null;

            var mx = GetWorldX(mob);
            var my = GetWorldY(mob);
            var maxDistSq = maxDistancePx * maxDistancePx;
            var bestDistSq = maxDistSq;
            Entity? best = null;

            void Consider(Entity? candidate)
            {
                if (candidate == null || !IsAcquirablePlayerCombatTargetForMob(mob, candidate, requireDetectArea: false))
                    return;

                try
                {
                    if (!IsEntityOnCurrentCombatIdentity(candidate))
                        return;
                }
                catch
                {
                    return;
                }

                var dx = GetWorldX(candidate) - mx;
                var dy = GetWorldY(candidate) - my;
                var distSq = dx * dx + dy * dy;
                if (!double.IsFinite(distSq) || distSq > bestDistSq)
                    return;

                bestDistSq = distSq;
                best = candidate;
            }

            Consider(ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance);
            for (var i = 0; i < ModEntry.clients.Length; i++)
            {
                if (ModEntry.clientIds[i] > 0)
                    Consider(ModEntry.clients[i]);
            }

            return best;
        }

        private bool TrySetHostCombatTargetExact(Mob mob, Entity target, bool allowUnlockStaleAi)
        {
            if (mob == null || target == null || !IsPreservablePlayerCombatTargetForMob(mob, target))
                return false;

            var changed = false;
            try
            {
                if (!ReferenceEquals(mob.aTarget, target))
                {
                    mob.setAttackTarget(target);
                    changed = true;
                }
            }
            catch { }

            try
            {
                if (!ReferenceEquals(mob.nemesisTarget, target))
                {
                    TrySetNemesisTargetExact(mob, target);
                    changed = true;
                }
            }
            catch { }

            if (allowUnlockStaleAi && !HasLocalQueuedOrChargingSkill(mob))
            {
                try
                {
                    if (mob.aiLocked())
                    {
                        mob.unlockAi();
                        changed = true;
                    }
                }
                catch { }
            }

            // Only force visibility when an actual repair was made. Re-waking every tracked mob on
            // every down/revive transition can pull sleeping enemies into simulation prematurely.
            if (changed)
                session.Lifecycle.TryWakeMobForForcedSimulation(mob);
            ResetHostMobStallRecoveryMotion(mob);
            return changed;
        }
    }
}
