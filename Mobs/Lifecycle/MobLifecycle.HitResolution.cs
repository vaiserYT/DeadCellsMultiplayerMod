using dc.en;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobLifecycle
    {
        private bool TryFinalizeHostMobDeath(Mob mob)
        {
            if (mob == null)
                return true;

            try
            {
                if (mob.destroyed)
                    return true;
            }
            catch
            {
            }

            var life = GetMobLifeOrFallback(mob, 1);
            if (life > 0)
                return false;

            try
            {
                mob.life = 0;
                mob.onDie();
            }
            catch
            {
            }

            try
            {
                return mob.destroyed || GetMobLifeOrFallback(mob, 1) <= 0;
            }
            catch
            {
                return true;
            }
        }

        private bool ShouldReplayIncomingHitWithoutLifeDelta(Mob mob)
        {
            if (mob == null)
                return false;

            var typeId = GetMobTypeIdSafe(mob);
            if (string.Equals(typeId, "mushroom", StringComparison.OrdinalIgnoreCase))
                return true;

            var runtimeClass = GetMobRuntimeClassKeySafe(mob);
            return string.Equals(runtimeClass, "Mushroom", StringComparison.OrdinalIgnoreCase);
        }

        private void TryReplayIncomingSpecialHitReaction(Mob mob, double damageHint = 1.0)
        {
            if (mob == null)
                return;

            // Cosmetic replay only: skip it on clients for mobs culled locally. Running vanilla
            // hit resolution on a sleeping, never-initialized mob is hazardous, and the reaction
            // is off-screen anyway. The authoritative life still arrives via state snapshots.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob))
                return;

            try
            {
                RunWithSuppressedMobHitSend(() =>
                {
                    var safeDamage = double.IsFinite(damageHint) && damageHint > 0.0
                        ? System.Math.Clamp(damageHint, 1.0, System.Math.Max(1.0, GetMobLifeOrFallback(mob, 1) * 8.0))
                        : 1.0;
                    Hero? replaySourceHero = null;
                    if (IsHost(LobbySession.NetRef))
                    {
                        replaySourceHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                        try
                        {
                            if (replaySourceHero != null && replaySourceHero.destroyed)
                                replaySourceHero = null;
                        }
                        catch
                        {
                            replaySourceHero = null;
                        }
                    }

                    var attackUtils = AttackUtils.Class;
                    var createFromHeroAndHit = attackUtils?.createFromHeroAndHit;
                    if (createFromHeroAndHit != null)
                    {
                        _ = createFromHeroAndHit(replaySourceHero, safeDamage, null, mob);
                        return;
                    }

                    var createFromHero = attackUtils?.createFromHero;
                    var hit = attackUtils?.hit;
                    if (createFromHero == null || hit == null)
                        return;

                    var attack = createFromHero(replaySourceHero, safeDamage, null);
                    if (attack != null)
                        hit(attack, mob);
                });
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Special incoming mob hit replay failed");
            }
        }

        internal void TryWakeMobForForcedSimulation(Mob mob)
        {
            if (mob == null)
                return;

            // The wake is required on the authoritative HOST (it must simulate mobs that remote
            // players are fighting). On clients it only served cosmetic hit/death replays; waking
            // a locally culled mob there runs vanilla behavior logic on uninitialized state and crashes.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob))
                return;

            session.Replication.PromoteMobToSyncVisibleState(mob);
        }

        private Mob? ResolveMobFromHitLocked(NetNode.MobHit hit)
        {
            var registryMob = session.Registry.ResolveMobBySyncIdLocked(hit.MobIndex);
            var typeMatchesRegistry = MobHitRegistryTypeMatchesLocked(registryMob, hit);

            if (registryMob != null && typeMatchesRegistry)
            {
                if (!MobHitRegistryStillTrustworthyLocked(registryMob, hit))
                {
                    MobSyncTrace.LogIncomingMappingMismatch(
                        "hit",
                        hit.MobIndex,
                        hit.Type ?? string.Empty,
                        BuildMobStateTypeSignature(registryMob),
                        "position_mismatch");
                    // The host DOES own this identity, so the client is not hitting a ghost - the
                    // two simulations have drifted apart far enough that the position no longer
                    // corroborates. Dropping and saying nothing left the client hitting a mob that
                    // could never take damage. Force an authoritative keyframe so the client snaps
                    // back onto the host's position and the NEXT hit corroborates.
                    RequestAuthoritativeHitReconcileLocked(registryMob, hit.MobIndex, "position_mismatch");
                    return null;
                }

                return registryMob;
            }

            // A type-signature disagreement on a sync id the host still owns is NOT proof that the
            // client is hitting the wrong thing. The sync id is the authoritative identity; the type
            // string is only a bind hint, and it legitimately changes under the host's feet when an
            // elite transforms, a boss swaps in a phase proxy, or a mob is replaced in place. Vetoing
            // the damage there produced exactly the reported symptom: an enemy the client can hit
            // forever and never kill, with the host seeing full HP.
            //
            // Position is what actually disambiguates, so require that instead and let the host's
            // native damage path decide the rest.
            if (registryMob != null && MobHitRegistryStillTrustworthyLocked(registryMob, hit))
            {
                MobSyncTrace.LogFallbackMatchResolved(
                    "hit_type_mismatch_accepted_by_position",
                    hit.MobIndex,
                    hit.Type ?? string.Empty,
                    hit.X,
                    hit.Y,
                    candidateCount: 1,
                    rebound: false);
                // The client's bind hint is stale; a fresh authoritative state carries the new
                // signature so later packets stop mismatching.
                RequestAuthoritativeHitReconcileLocked(registryMob, hit.MobIndex, "type_mismatch_accepted");
                return registryMob;
            }

            var missReason = registryMob == null ? "missing_sync_id" : "type_mismatch";
            session.Registry.RecordHitResolveFailure();
            MobSyncTrace.LogHitResolveFail(hit.MobIndex, missReason);
            MobSyncTrace.LogIncomingMappingMismatch(
                "hit",
                hit.MobIndex,
                hit.Type ?? string.Empty,
                registryMob != null ? BuildMobStateTypeSignature(registryMob) : string.Empty,
                missReason);

            // Host-side recovery: if the sync-id dictionary was pruned but the actual mob is
            // still alive in the current level, rebind by type + nearby position. This keeps
            // client kills authoritative without reviving a host-only ghost mob later.
            if (registryMob == null &&
                TryResolveHostMissingHitMobLocked(hit, out var fallbackMob, out var candidateCount) &&
                fallbackMob != null)
            {
                session.Registry.TryRebindTrackedMobSyncIdLocked(fallbackMob, hit.MobIndex);
                MobSyncTrace.LogFallbackMatchResolved(
                    "hit_missing_sync_id",
                    hit.MobIndex,
                    hit.Type ?? string.Empty,
                    hit.X,
                    hit.Y,
                    candidateCount,
                    rebound: true);
                return fallbackMob;
            }

            // Only unresolved missing_sync_id feeds the ghost despawn echo: the host tracks NO mob
            // and cannot find a live local candidate, so the client's same-generation mob at this
            // syncId can only be stale. (type_mismatch means the host DOES have a mob there —
            // echoing a death then could kill a legitimate mob.)
            if (registryMob == null)
            {
                // A dormant client tombstone means the host still owns this sync id and is pushing
                // hits for it. Recreate the replica from the hit's own identity instead of letting
                // missing_sync_id silently drop the damage forever.
                if (session.Registry.TryRecoverTombstonedSyncIdLocked(
                        hit.MobIndex,
                        hit.Type,
                        hit.X,
                        hit.Y,
                        out var tombstoneHitMob) &&
                    tombstoneHitMob != null)
                {
                    // The replica is bound to the sync id, so the incoming hit now resolves to it.
                    return tombstoneHitMob;
                }

                // The id is tombstoned (recovery still cooling down or creation pending). It is NOT
                // a ghost the host has abandoned — skip the death echo or the client would spook
                // itself into despawning the very mob the host is still fighting.
                if (session.Registry.HasClientMobTombstoneLocked(hit.MobIndex))
                    return null;

                RecordGhostHitMissLocked(hit);
            }
            else
                RequestAuthoritativeHitReconcileLocked(registryMob, hit.MobIndex, "type_and_position_mismatch");

            return null;
        }

        /// <summary>
        /// Host side: a client reported damage against a sync id we own but could not corroborate.
        /// Republish that mob's authoritative state so the client's mapping (position, type
        /// signature, HP) is repaired and its next hit resolves.
        /// </summary>
        /// <remarks>
        /// This is the missing half of the ghost-despawn echo. That echo covers "the host has
        /// nothing at this id, kill the client's ghost"; this covers "the host DOES have something,
        /// but the client's picture of it is stale". Without it, an unresolvable hit was a pure
        /// dead end and the mismatch persisted for the lifetime of the mob, which is what turns a
        /// transient desync into a permanently unkillable enemy. Rate-limited per sync id so a
        /// client spamming hits on a genuinely wrong id cannot amplify into a packet storm.
        /// </remarks>
        private void RequestAuthoritativeHitReconcileLocked(Mob? mob, int syncId, string reason)
        {
            if (mob == null || syncId < 0)
                return;
            if (!IsHost(LobbySession.NetRef))
                return;

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var minTicks = (long)(System.Diagnostics.Stopwatch.Frequency * HitReconcileMinIntervalSeconds);
            if (_lastHitReconcileTicksBySyncId.TryGetValue(syncId, out var last) &&
                last != 0 &&
                now - last < minTicks)
            {
                return;
            }

            _lastHitReconcileTicksBySyncId[syncId] = now;
            session.Replication.EnqueueHostMobDirtyLocked(syncId, MobReplication.HostMobDirtyFlags.State | MobReplication.HostMobDirtyFlags.ForceState);
            Log.Information(
                "[MobSync] host hit reconcile syncId={SyncId} reason={Reason}: republishing authoritative state",
                syncId,
                reason);
        }

        private bool TryResolveHostMissingHitMobLocked(NetNode.MobHit hit, out Mob? uniqueMob, out int candidateCount)
        {
            uniqueMob = null;
            candidateCount = 0;

            if (!IsHost(LobbySession.NetRef))
                return false;
            // Fence retired/sentinel ids. Rebinding onto 0 (or an id the host never issued) is what
            // reintroduced Spinner/Worm/Hurler ownership under syncId=0 on PrisonCourtyard.
            if (hit.MobIndex <= 0 || hit.MobIndex >= session.Registry.NextId)
                return false;
            if (string.IsNullOrWhiteSpace(hit.Type))
                return false;
            if (!double.IsFinite(hit.X) || !double.IsFinite(hit.Y))
                return false;

            var level = session.Registry.CurrentLevel;
            var entities = level?.entities;
            if (entities == null || entities.length <= 0)
                return false;

            var maxDistanceSq = MobHitMissingSyncIdRebindDistancePx * MobHitMissingSyncIdRebindDistancePx;
            var bestDistanceSq = double.MaxValue;
            var secondBestDistanceSq = double.MaxValue;
            var bestCellExact = false;
            var secondBestCellExact = false;
            Mob? bestMob = null;
            QuantizeWorldPositionToCells(hit.X, hit.Y, out var hitCx, out var hitCy);

            for (int i = 0; i < entities.length; i++)
            {
                if (entities.getDyn(i) is not Mob mob)
                    continue;
                if (!session.Registry.IsStateRebindCandidateLocked(mob))
                    continue;
                if (!DoesMobMatchStateType(mob, hit.Type))
                    continue;

                // Do not steal a HEALTHY sync id bound to another living mob: that is a host
                // wrapper duplicate of this enemy, still alive under its own id. This fallback
                // only reclaims mobs that are alive locally but lost/unbound in the host registry —
                // including a mob whose reverse mapping points at an id with no (or a stale)
                // forward entry, which is orphaned garbage and safe to rebind.
                if (session.Registry.TryGetMappedIdLocked(mob, out var existingSyncId) && existingSyncId != hit.MobIndex)
                {
                    if (session.Registry.TryGetMappedMobLocked(existingSyncId, out var forwardMob) &&
                        ReferenceEquals(forwardMob, mob))
                        continue;
                }

                double dx;
                double dy;
                try
                {
                    dx = GetWorldX(mob) - hit.X;
                    dy = GetWorldY(mob) - hit.Y;
                }
                catch
                {
                    continue;
                }

                if (!double.IsFinite(dx) || !double.IsFinite(dy))
                    continue;

                var distanceSq = dx * dx + dy * dy;
                if (distanceSq > maxDistanceSq)
                    continue;

                GetMobWorldCells(mob, out var mobCx, out var mobCy);
                var cellExact = mobCx == hitCx && mobCy == hitCy;

                candidateCount++;
                var prefer = bestMob == null ||
                             (cellExact && !bestCellExact) ||
                             (cellExact == bestCellExact && distanceSq < bestDistanceSq);
                if (prefer)
                {
                    if (bestMob != null)
                    {
                        secondBestDistanceSq = bestDistanceSq;
                        secondBestCellExact = bestCellExact;
                    }
                    bestDistanceSq = distanceSq;
                    bestCellExact = cellExact;
                    bestMob = mob;
                }
                else if (cellExact == bestCellExact && distanceSq < secondBestDistanceSq)
                {
                    secondBestDistanceSq = distanceSq;
                    secondBestCellExact = cellExact;
                }
            }

            if (bestMob == null || candidateCount <= 0)
                return false;

            if (candidateCount > 1 &&
                secondBestDistanceSq < double.MaxValue &&
                secondBestCellExact == bestCellExact &&
                System.Math.Sqrt(secondBestDistanceSq) - System.Math.Sqrt(bestDistanceSq) < MobFallbackMinimumScoreGap)
            {
                lock (Sync)
                {
                    var currentFrame = (int)session.Registry.GetCurrentFrame(null);
                    if (currentFrame - _lastAmbiguousFallbackLogFrame >= AmbiguousFallbackLogCooldownFrames)
                    {
                        MobSyncTrace.LogAmbiguousMatchRejected(
                            "hit_missing_sync_id",
                            hit.MobIndex,
                            hit.Type ?? string.Empty,
                            hit.X,
                            hit.Y,
                            candidateCount);
                        _lastAmbiguousFallbackLogFrame = currentFrame;
                    }
                }
                return false;
            }

            uniqueMob = bestMob;
            return true;
        }

        /// <summary>
        /// Called under <c>Sync</c>. Counts missing_sync_id hits per syncId; once the same syncId
        /// has missed at least <see cref="GhostHitMissMinCount"/> times spanning at least
        /// <see cref="GhostHitMissMinSeconds"/>, queues a life=0 state echo (rate-limited per
        /// syncId). Late hits on freshly killed mobs produce only 1-2 misses and never trigger.
        /// </summary>
        private void RecordGhostHitMissLocked(NetNode.MobHit hit)
        {
            // Never ghost-echo NetId 0 / negative: 0 is reserved and re-echoing it is what
            // re-seeded the courtyard syncId=0 type thrash after the real owner was gone.
            if (hit.MobIndex <= 0)
                return;

            if (_ghostHitMissGeneration != hit.Generation)
            {
                _ghostHitMissBySyncId.Clear();
                _ghostHitMissGeneration = hit.Generation;
            }

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!_ghostHitMissBySyncId.TryGetValue(hit.MobIndex, out var record))
            {
                record = new GhostHitMissRecord { FirstMissTicks = now };
                _ghostHitMissBySyncId[hit.MobIndex] = record;
            }

            record.Count++;
            if (record.Count < GhostHitMissMinCount)
                return;
            if (now - record.FirstMissTicks < (long)(System.Diagnostics.Stopwatch.Frequency * GhostHitMissMinSeconds))
                return;
            if (record.LastEchoTicks != 0 &&
                now - record.LastEchoTicks < (long)(System.Diagnostics.Stopwatch.Frequency * GhostHitEchoMinIntervalSeconds))
                return;

            record.LastEchoTicks = now;
            _ghostDespawnEchoScratch.Add(new NetNode.MobStateSnapshot(
                hit.MobIndex,
                hit.X,
                hit.Y,
                0,
                0,
                0,
                string.Empty,
                hit.Type ?? string.Empty,
                string.Empty,
                hit.Generation));
        }

        /// <summary>
        /// Sends queued ghost despawn echoes. Host only; discards silently on client role.
        /// </summary>
        private void FlushGhostDespawnEchoes(NetNode? net, bool isHost)
        {
            List<NetNode.MobStateSnapshot>? toSend = null;
            lock (Sync)
            {
                if (_ghostDespawnEchoScratch.Count == 0)
                    return;

                if (!isHost || net == null || !net.IsAlive)
                {
                    _ghostDespawnEchoScratch.Clear();
                    return;
                }

                toSend = new List<NetNode.MobStateSnapshot>(_ghostDespawnEchoScratch);
                _ghostDespawnEchoScratch.Clear();
            }

            for (int i = 0; i < toSend.Count; i++)
            {
                Log.Warning(
                    "[MobSync] ghost mob despawn echo syncId={SyncId} type={Type}",
                    toSend[i].Index,
                    toSend[i].Type);
            }

            try
            {
                net!.SendMobStates(toSend);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobsSync] Ghost despawn echo send failed");
            }
        }

        private bool MobHitRegistryTypeMatchesLocked(Mob? registryMob, NetNode.MobHit hit)
        {
            if (registryMob == null)
                return false;
            if (string.IsNullOrWhiteSpace(hit.Type))
                return true;
            return DoesMobMatchStateType(registryMob, hit.Type);
        }

        private bool MobHitQuantizedPositionCloseEnoughLocked(Mob mob, NetNode.MobHit hit)
        {
            QuantizeWorldPositionToCells(hit.X, hit.Y, out var hx, out var hy);
            GetMobWorldCells(mob, out var mx, out var my);
            return mx == hx && my == hy;
        }

        private bool MobHitQuantizedFallbackPositionMatchesLocked(Mob mob, NetNode.MobHit hit)
        {
            if (mob == null)
                return false;

            QuantizeWorldPositionToCells(hit.X, hit.Y, out var hx, out var hy);
            GetMobWorldCells(mob, out var mx, out var my);

            var grounded = true;
            try
            {
                grounded = mob.hasGravity;
            }
            catch
            {
            }

            return grounded ? mx == hx : (mx == hx && my == hy);
        }

        private bool MobHitRegistryStillTrustworthyLocked(Mob mob, NetNode.MobHit hit)
        {
            if (mob == null)
                return false;

            if (MobHitQuantizedPositionCloseEnoughLocked(mob, hit) ||
                MobHitQuantizedFallbackPositionMatchesLocked(mob, hit))
                return true;

            // Old code required exact quantized coordinates for client damage reports. That caused
            // valid hits to be rejected as position_mismatch once the same mob drifted even slightly
            // between host/client. If the sync id and type already match, accept the hit within a
            // generous same-room distance and let the normal host mob-state packets correct the drift.
            try
            {
                var dx = GetWorldX(mob) - hit.X;
                var dy = GetWorldY(mob) - hit.Y;
                if (double.IsFinite(dx) && double.IsFinite(dy))
                    return (dx * dx + dy * dy) <= (MobHitTrustedSyncIdDistancePx * MobHitTrustedSyncIdDistancePx);
            }
            catch
            {
            }

            return false;
        }

        private Mob? ResolveMobFromDieLocked(NetNode.MobDie die)
        {
            lock (Sync)
            {
                var mapped = session.Registry.ResolveMobBySyncIdLocked(die.MobIndex);
                if (mapped != null)
                {
                    if (string.IsNullOrWhiteSpace(die.Type) ||
                        DoesMobMatchStateType(mapped, die.Type) ||
                        (BossSyncHelpers.IsBossMob(mapped) && session.Registry.DoesBossMatchAuthoritativeType(mapped, die.Type)))
                    {
                        return mapped;
                    }

                    // MOBDIE is keyed by the host-owned NetId. An elite may have changed its
                    // native wrapper/type signature before the death packet arrives, and an
                    // elite teleport makes position corroboration unreliable. The mapping has
                    // already passed generation/level validation in ResolveMobBySyncIdLocked;
                    // preserve it and finish vanilla onDie instead of stranding the replica at
                    // zero HP.
                    if (session.Registry.IsStateRebindCandidateLocked(mapped) &&
                        session.Registry.MappingOwnsSyncIdLocked(mapped, die.MobIndex))
                    {
                        MobSyncTrace.LogFallbackMatchResolved(
                            "death_type_mismatch_accepted_by_authoritative_id",
                            die.MobIndex,
                            die.Type,
                            die.X,
                            die.Y,
                            candidateCount: 1,
                            rebound: false);
                        return mapped;
                    }

                    session.Registry.InvalidateTrackedSyncCacheLocked(die.MobIndex, "death_type_mismatch");
                    MobSyncTrace.LogIncomingMappingMismatch(
                        "death",
                        die.MobIndex,
                        die.Type,
                        BuildMobStateTypeSignature(mapped),
                        "type_mismatch");
                }

                // An untyped legacy MOBDIE packet must never let an
                // unrelated missing normal-mob death fall through and select the only boss.
                if (string.IsNullOrWhiteSpace(die.Type))
                    return null;

                // MOBEVENT deaths carry the host type signature.  This is the last-resort path for
                // a boss whose native phase rebuilt the local wrapper between its final HP state
                // and death packet.  Require one unique compatible boss; never guess among Boss
                // Rush encounters.
                Mob? uniqueBoss = null;
                var candidateCount = 0;
                for (var i = 0; i < session.Registry.Count; i++)
                {
                    var candidate = session.Registry.Mobs[i];
                    if (candidate == null || !session.Registry.IsStateRebindCandidateLocked(candidate) ||
                        !BossSyncHelpers.IsBossMob(candidate) ||
                        !session.Registry.DoesBossMatchAuthoritativeType(candidate, die.Type))
                    {
                        continue;
                    }

                    candidateCount++;
                    uniqueBoss = candidate;
                    if (candidateCount > 1)
                        return null;
                }

                if (uniqueBoss == null)
                    return null;

                session.Registry.TryRebindTrackedMobSyncIdLocked(uniqueBoss, die.MobIndex);
                return uniqueBoss;
            }
        }

        private bool IsKnownRemoteHitSenderOnHost(NetNode? net, int senderId)
        {
            if (!IsHost(net))
                return true;

            var localId = net?.id ?? 0;
            if (senderId <= 0 || senderId == localId)
                return false;

            if (!ModEntry.TryGetClientIndex(localId, senderId, out var index))
                return false;

            if (index < 0 || index >= ModEntry.clientIds.Length)
                return false;

            return ModEntry.clientIds[index] == senderId;
        }

        private int _lastAmbiguousFallbackLogFrame = -99999;
    }
}
