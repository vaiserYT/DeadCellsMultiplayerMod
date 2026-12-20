using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>
    /// Host-owned NetId registry. Native game entity ids and client entity-list indexes are never
    /// identities. The host assigns monotonic NetIds per level generation; clients only bind local
    /// <see cref="Mob"/> references to those NetIds via MOBREG or a one-shot type+spawn state bind.
    /// </summary>
    internal sealed partial class MobRegistry
    {
        /// <summary>One-shot bind radius for unbound locals matching a host registry/state entry.</summary>
        private const double ClientRegistryBindMaxDistancePx = 24.0 * 8.0;

        private readonly List<NetNode.MobRegistryEntry> _mobRegistryScratch = new();
        private readonly HashSet<Mob> _generatedClientMobs = new(ReferenceEqualityComparer.Instance);
        private WorldStamp? _confirmedRoster;
        private int _lastHostMobRegistryToken;
        private WorldBaseline? _world, _hostWorld;
        private string[]? _initialRows;
        private string? _firstDifference;
        private int _sequence, _lastSequence, _retiredExtras, _missing;
        private double _lastHostMobRegistrySendFrame = -99999.0;
        private int _hostMobRegistryResendsRemaining;

        private bool IsHostAuthorityForNetIds() =>
            LobbySession.NetRef?.IsHost == true;

        /// <summary>
        /// Host assigns NetIds in walk order (assignment order only). Clients track unbound mobs
        /// and wait for MOBREG / state packets — they never invent NetIds from list index.
        /// </summary>
        private void AssignHostNetIdsForRebuildLocked(IReadOnlyList<Mob> candidateTrackedMobs)
        {
            // Continue the session-monotonic allocator instead of restarting at 0. See the note in
            // ResetMobTrackingStateLocked: an id must never be reused for a different enemy, because
            // a same-level rebuild produces an identical wire generation and cannot fence the reuse.
            for (var i = 0; i < candidateTrackedMobs.Count; i++)
            {
                var mob = candidateTrackedMobs[i];
                if (mob == null)
                    continue;

                trackedMobs.Add(mob);
                trackedMobIndices[mob] = trackedMobs.Count - 1;

                if (!IsHostAuthorityForNetIds())
                {
                    if (mob._level is { isSubLevel: false } && !mob.elite && !BossSyncHelpers.IsBossMob(mob))
                        _generatedClientMobs.Add(mob);
                    continue;
                }

                if (nextRuntimeSyncId < 1)
                    nextRuntimeSyncId = 1;
                var netId = nextRuntimeSyncId++;
                MobToId[mob] = netId;
                IdToMob[netId] = mob;
                StampHostBossNetIdLocked(mob, netId);
            }
        }

        private void StampHostBossNetIdLocked(Mob mob, int netId)
        {
            if (mob == null || netId < 0)
                return;

            try
            {
                if (!BossSyncHelpers.IsBossMob(mob))
                    return;
            }
            catch
            {
                return;
            }

            // Fold boss bid into the same NetId space for this level generation.
            // EntityId is 1-based on the wire (0 = none). NetId remains 0-based in maps.
            var entityId = netId + 1;
            _hostBossIdentities.Remove(mob);
            _hostBossIdentities.Add(mob, new HostBossIdentity { EntityId = entityId });
            TrackHostPrimaryBossLocked(mob, entityId);
        }

        private void QueueHostMobRegistryAfterRebuild()
        {
            if (!IsHostAuthorityForNetIds())
                return;

            lock (Sync)
            {
                _hostMobRegistryResendsRemaining = HostAuthoritativeBootstrapResyncCount;
                _lastHostMobRegistryToken = _levelIdentityToken;
                _lastHostMobRegistrySendFrame = -99999.0;
            }
        }

        /// <summary>
        /// Re-arms the MOBREG broadcast after a runtime mob registration, without disturbing a
        /// bootstrap burst that is still in flight.
        /// </summary>
        /// <remarks>
        /// A single resend is not enough: a client that is mid-level-load (generation not ready yet)
        /// or that loses the packet ends up with a host-only mob forever — states for its NetId fail
        /// resolution and, being non-boss, are dropped without replica creation. MOBREG is
        /// idempotent on the client, so a short burst is cheap insurance.
        /// </remarks>
        internal void MarkHostMobRegistryDirtyForRuntimeSpawn()
        {
            if (!IsHostAuthorityForNetIds())
                return;

            lock (Sync)
            {
                if (_hostMobRegistryResendsRemaining < RuntimeSpawnRegistryResendCount)
                    _hostMobRegistryResendsRemaining = RuntimeSpawnRegistryResendCount;
            }
        }

        internal void FlushHostMobRegistry(NetNode net)
        {
            if (!IsHost(net) || IsSyncQuiescedForTransition())
                return;
            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            var frame = GetCurrentFrame(null);
            WorldStamp? stamp = null;
            lock (Sync)
            {
                if (_lastHostMobRegistryToken != identityToken)
                {
                    _lastHostMobRegistryToken = identityToken;
                    _hostMobRegistryResendsRemaining = HostAuthoritativeBootstrapResyncCount;
                    _lastHostMobRegistrySendFrame = -99999.0;
                }

                var interval = _hostMobRegistryResendsRemaining > 0
                    ? HostAuthoritativeBootstrapResyncIntervalFrames
                    : HostMobRegistryHeartbeatIntervalFrames;
                if (frame - _lastHostMobRegistrySendFrame < interval)
                    return;

                _lastHostMobRegistrySendFrame = frame;
                if (_hostMobRegistryResendsRemaining > 0)
                    _hostMobRegistryResendsRemaining--;
                var complete = BuildHostMobRegistryEntriesLocked(identityToken, _mobRegistryScratch);
                if (complete && _world is { } baseline && currentLevel?.isSubLevel == false &&
                    _levelIdentityToken == identityToken)
                    stamp = new(++_sequence, _mobRegistryScratch.Count, baseline);
            }

            if (_mobRegistryScratch.Count == 0 && !stamp.HasValue) return;
            net.SendMobRegistry(identityToken, _mobRegistryScratch, stamp);
            _mobRegistryScratch.Clear();
        }

        private bool BuildHostMobRegistryEntriesLocked(int generation, List<NetNode.MobRegistryEntry> dst)
        {
            var complete = true;
            dst.Clear();
            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var mob = trackedMobs[i];
                if (mob == null) continue;

                double x;
                double y;
                int life, maxLife;
                try
                {
                    if (mob.destroyed || (life = mob.life) <= 0)
                        continue;
                    maxLife = mob.maxLife;
                    x = GetWorldX(mob);
                    y = GetWorldY(mob);
                }
                catch
                {
                    complete = false;
                    continue;
                }
                if (!MobToId.TryGetValue(mob, out var netId) || netId <= 0)
                {
                    complete = false;
                    continue;
                }
                var type = BuildMobStateTypeSignature(mob);
                dst.Add(new NetNode.MobRegistryEntry(netId, generation, type, x, y, life, maxLife));
            }
            return complete;
        }

        // Sleeping mobs may not receive a full state until a player approaches.
        // Never replay the initial HP on heartbeat, after a hit, or over an active target.
        private readonly HashSet<int> _seededHealth = new();

        private void SeedHealthLocked(Mob mob, NetNode.MobRegistryEntry entry)
        {
            if (!entry.HasHealth || mob.destroyed || mob.life <= 0) return;
            // A sleeping enemy may never run the interpolation step. A target
            // in the cache does not mean it has actually moved. Correct only
            // offscreen generation offsets, never a live fight or a boss.
            if (!mob.isOnScreen && mob.onScreenRecent <= 0 && !mob.elite &&
                (Math.Abs(GetWorldX(mob) - entry.X) > PixelsPerCase ||
                 Math.Abs(GetWorldY(mob) - entry.Y) > PixelsPerCase) &&
                !IsRoomSpawn(entry.Type) && !IsBossRelatedEntity(entry.Type) &&
                !BossSyncHelpers.IsBossMob(mob) && mob._level?.map is { } map &&
                entry.X >= 0 && entry.X < map.wid * PixelsPerCase &&
                entry.Y > 0 && entry.Y <= map.hei * PixelsPerCase)
                mob.setPosPixel(entry.X, entry.Y);

            if (!_seededHealth.Add(entry.NetId) || mob.life < mob.maxLife ||
                session.Replication.TryGetTargetLocked(mob, out _)) return;
            session.Lifecycle.ApplyAuthoritativeLifeState(mob, entry.Life, entry.MaxLife);
        }

        internal void ConsumeIncomingMobRegistry(NetNode net)
        {
            if (!net.TryConsumeMobRegistry(out var entries, out var generation, out var stamp))
                return;

            var active = dc.pr.Game.Class.ME?.hero?._level;
            if (active?.map == null) return;
            var inRoom = active.isSubLevel;
            var rejectedCount = 0;
            var rejectedGeneration = 0;
            lock (Sync)
            {
                if (stamp.HasValue && !inRoom && IsPacketGenerationCurrentLocked(generation) &&
                    stamp.Value.Sequence <= _lastSequence) return;
                // Reserved set: group-spawned mobs (Flies, Bats) sit at identical coordinates.
                // Binding must consume each local candidate at most once per batch, otherwise
                // two registry entries grab the same mob and its twin stays unbound forever
                // ("mob exists only for one player"). With consumption in place the ambiguity
                // gap check is also relaxed inside TryBind (see reservedMobs handling there):
                // identical-position same-type candidates are interchangeable.
                _registryBindReservedScratch.Clear();
                for (var i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    if (IsRoomSpawn(entry.Type) != inRoom) continue;
                    if (entry.NetId <= 0 || !double.IsFinite(entry.X) || !double.IsFinite(entry.Y))
                        continue;
                    if (!ShouldAcceptPacketGenerationLocked(entry.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    // A delayed registry must never resurrect an already completed host death.
                    if (session.Lifecycle.IsDeadLocked(entry.Generation, entry.NetId))
                        continue;

                    if (TryGetTrackedMobBySyncIdLocked(entry.NetId, out var already) &&
                        already != null &&
                        DoesMobMatchStateType(already, entry.Type))
                    {
                        _registryBindReservedScratch.Add(already);
                        SeedHealthLocked(already, entry);
                        continue;
                    }

                    if (TryBindUnboundMobByTypeAndSpawnLocked(
                            entry.NetId,
                            entry.Type,
                            entry.X,
                            entry.Y,
                            reservedMobs: _registryBindReservedScratch,
                            out var bound,
                            out var duplicateTwin) &&
                        bound != null)
                    {
                        _registryBindReservedScratch.Add(bound);
                        SeedHealthLocked(bound, entry);
                        MobSyncTrace.LogBindSyncId(
                            "mobreg_bind",
                            entry.NetId,
                            entry.Type ?? string.Empty,
                            entry.X,
                            entry.Y);
                        continue;
                    }

                    if (duplicateTwin)
                    {
                        // A same-cell same-type mob already holds a different NetId for this
                        // enemy (host wrapper/proxy duplication). Never build a duplicate
                        // replica — the enemy is already present locally under the other id.
                        MobSyncTrace.LogIncomingMappingMismatch(
                            "registry_duplicate_twin",
                            entry.NetId,
                            entry.Type ?? string.Empty,
                            string.Empty,
                            "same_enemy_already_bound");
                        continue;
                    }

                    // No local mob to bind. For level-bootstrap mobs this means the packet was
                    // early and a later resync repairs it, but for a host runtime spawn (malaise
                    // wave, summon, elite replacement) the mob simply does not exist here and
                    // never will. Build the replica so the second player can see and fight it.
                    //
                    // Duplicate guard: if an UNBOUND same-type candidate still sits near this
                    // entry, a later MOBREG burst can bind it — spawning a replica now would
                    // double the enemy on this client. Defer instead.
                    if (HasUnboundSameTypeCandidateNearLocked(entry.Type, entry.X, entry.Y))
                    {
                        MobSyncTrace.LogBindSyncId(
                            "mobreg_defer_unbound_candidate",
                            entry.NetId,
                            entry.Type ?? string.Empty,
                            entry.X,
                            entry.Y);
                        continue;
                    }

                    var spawned = TryCreateClientMobReplica(entry.Type, entry.X, entry.Y);
                    if (spawned != null)
                    {
                        MobToId[spawned] = entry.NetId;
                        IdToMob[entry.NetId] = spawned;
                        if (FindTrackedMobIndexLocked(spawned) < 0)
                        {
                            trackedMobs.Add(spawned);
                            trackedMobIndices[spawned] = trackedMobs.Count - 1;
                        }
                        _registryBindReservedScratch.Add(spawned);
                        SeedHealthLocked(spawned, entry);

                        MobSyncTrace.LogBindSyncId(
                            "mobreg_spawn",
                            entry.NetId,
                            entry.Type ?? string.Empty,
                            entry.X,
                            entry.Y);
                        Tools.GameTrace.Event("mob", "client spawned replica netId={NetId} type={Type} x={X:F0} y={Y:F0}", entry.NetId, entry.Type, entry.X, entry.Y);
                    }
                }
                if (!inRoom && rejectedCount == 0 && !session.Ai.HostAbsent && !session.Ai.HostInOtherLevel &&
                    active.HashlinkPointer == currentLevel?.HashlinkPointer &&
                    IsPacketGenerationCurrentLocked(generation) && stamp is { } received &&
                    received.Complete(entries, generation))
                    CompareWorldLocked(received, entries);
                else
                    _confirmedRoster = null;
                _registryBindReservedScratch.Clear();
            }
        }

        internal object WorldProbeLocked()
        {
            var live = new List<string>();
            var actors = new List<object>();
            foreach (var mob in trackedMobs)
            {
                if (mob.destroyed || mob.life <= 0) continue;
                int id = MobToId.GetValueOrDefault(mob, -1);
                live.Add(FormattableString.Invariant($"{id} {BuildMobStateTypeSignature(mob)}"));
                if (id > 0)
                {
                    var hasTarget = session.Replication.TryGetTargetLocked(mob, out var target);
                    actors.Add(new { id, x = mob.cx, y = mob.cy, hp = mob.life, maxHp = mob.maxLife,
                        px = GetWorldX(mob), py = GetWorldY(mob), frame = GetCurrentFrame(mob),
                        visible = mob.isOnScreen, asleep = mob.isOutOfGame,
                        interested = session.Replication.IsMobClientVisibleForSync(id),
                        motion = hasTarget ? new { target.X, target.Y, target.Time, target.ReceivedFrame } : null });
                }
            }
            live.Sort(StringComparer.Ordinal);
            return new
            {
                generation = _levelIdentityToken, local = _world, host = _hostWorld,
                first = _firstDifference, sequence = _lastSequence, missing = _missing,
                retired = _retiredExtras, initial = _initialRows, live, actors, inRoom = dc.pr.Game.Class.ME?.hero?._level?.isSubLevel
            };
        }

        private void CompareWorldLocked(WorldStamp stamp, List<NetNode.MobRegistryEntry> entries)
        {
            _lastSequence = stamp.Sequence;
            _hostWorld = stamp.Baseline;
            if (_world is not { } local) return;

            var first = local.FirstDifference(stamp.Baseline);
            if (_firstDifference != first)
            {
                _firstDifference = first;
                if (first == "objects")
                    Serilog.Log.Debug("[WorldConsistency] generation={Gen} interactive objects differ", _levelIdentityToken);
                else if (first != "match")
                    Serilog.Log.Warning("[WorldConsistency] generation={Gen} first={First} host={Host} local={Local}",
                        _levelIdentityToken, first, stamp.Baseline, local);
            }

            int missing = 0;
            foreach (var e in entries)
            {
                if (IsRoomSpawn(e.Type) || session.Lifecycle.IsDeadLocked(e.Generation, e.NetId)) continue;
                if (!IdToMob.TryGetValue(e.NetId, out var actor) || actor.destroyed ||
                    !DoesMobMatchStateType(actor, e.Type)) missing++;
            }
            if (missing != _missing)
                Tools.GameTrace.Event("world", $"generation={_levelIdentityToken} missing={missing} sequence={stamp.Sequence}");
            _missing = missing;
            if (missing != 0 || !local.OnlyEnemiesAndObjectsDiffer(stamp.Baseline))
            {
                _confirmedRoster = null;
                return;
            }

            // An extra species may never occur on the host. Its absence is
            // meaningful only after two complete, consecutive, resolved rosters.
            // Only consider actors recorded at generation, never runtime spawns.
            // This set can only shrink until the next rebuild resets both fields.
            bool confirmed = stamp.Confirms(_confirmedRoster);
            _confirmedRoster = stamp;
            List<Mob>? extras = null;
            _generatedClientMobs.RemoveWhere(mob =>
            {
                if (mob.destroyed || mob.elite || mob.life <= 0 || MobToId.ContainsKey(mob) ||
                    mob._level?.HashlinkPointer != currentLevel?.HashlinkPointer ||
                    mob.parent != null || IsBossRelatedEntity(BuildMobStateTypeSignature(mob)) ||
                    !IsMobHostileToPlayers(mob) || mob.hasImportantLoot() ||
                    mob.life < mob.maxLife || mob.aTarget != null)
                    return true;
                if (!confirmed) return false;
                (extras ??= new()).Add(mob);
                return true;
            });
            if (extras == null) return;
            // Native destroy callbacks may modify the registry.
            foreach (var mob in extras)
            {
                if (mob.destroyed || MobToId.ContainsKey(mob)) continue;
                Tools.GameTrace.Event("world", $"retire unbound {BuildMobStateTypeSignature(mob)} at {mob.cx},{mob.cy}");
                mob.destroy();
                _retiredExtras++;
            }
        }

        private readonly HashSet<Mob> _registryBindReservedScratch = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// True when an unbound, type-matching tracked mob sits within the registry bind radius of
        /// (x,y) — i.e. a future MOBREG bind can still claim this entry without a replica spawn.
        /// </summary>
        private bool HasUnboundSameTypeCandidateNearLocked(string? type, double x, double y)
        {
            if (string.IsNullOrWhiteSpace(type) || !double.IsFinite(x) || !double.IsFinite(y))
                return false;

            var maxDistanceSq = ClientRegistryBindMaxDistancePx * ClientRegistryBindMaxDistancePx;
            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var mob = trackedMobs[i];
                if (mob == null || _registryBindReservedScratch.Contains(mob))
                    continue;
                if (MobToId.ContainsKey(mob))
                    continue;
                if (!DoesMobMatchStateType(mob, type))
                    continue;

                try
                {
                    var dx = GetWorldX(mob) - x;
                    var dy = GetWorldY(mob) - y;
                    if (dx * dx + dy * dy <= maxDistanceSq)
                        return true;
                }
                catch
                {
                }
            }

            return false;
        }

        /// <summary>
        /// One-shot bind for an unbound local mob: matching type + nearest spawn within distance.
        /// Never steals a healthy NetId mapping from another living mob.
        /// </summary>
        private bool TryBindUnboundMobByTypeAndSpawnLocked(
            int netId,
            string? type,
            double x,
            double y,
            HashSet<Mob>? reservedMobs,
            out Mob? bound)
        {
            return TryBindUnboundMobByTypeAndSpawnLocked(netId, type, x, y, reservedMobs, out bound, out _);
        }

        /// <summary>
        /// One-shot bind for an unbound local mob: matching type + nearest spawn within distance.
        /// Never steals a healthy NetId mapping from another living mob.
        /// </summary>
        /// <param name="duplicateTwin">
        /// True when no unbound candidate exists but a same-cell same-type mob that is ALREADY
        /// bound to a different NetId was found. That means the host handed one native enemy two
        /// NetIds (wrapper/proxy duplication); the enemy already exists locally, so the caller must
        /// NOT build a replica for this entry.
        /// </param>
        private bool TryBindUnboundMobByTypeAndSpawnLocked(
            int netId,
            string? type,
            double x,
            double y,
            HashSet<Mob>? reservedMobs,
            out Mob? bound,
            out bool duplicateTwin)
        {
            bound = null;
            duplicateTwin = false;
            if (netId <= 0 || string.IsNullOrWhiteSpace(type))
                return false;
            if (!double.IsFinite(x) || !double.IsFinite(y))
                return false;

            var maxDistanceSq = ClientRegistryBindMaxDistancePx * ClientRegistryBindMaxDistancePx;
            QuantizeWorldPositionToCells(x, y, out var entryCx, out var entryCy);
            var bestDistanceSq = double.MaxValue;
            var secondBestDistanceSq = double.MaxValue;
            Mob? best = null;
            var bestCellExact = false;
            var secondBestCellExact = false;
            var candidateCount = 0;
            var twinCount = 0;
            // Native tentacles spread across the arena before a delayed registry arrives.
            // Match the nearest free one in this level even outside the usual spawn radius.
            var nativeWave = IsBeholderTentacle(type) || IsRoomSpawn(type);

            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var mob = trackedMobs[i];
                if (mob == null || (reservedMobs != null && reservedMobs.Contains(mob)))
                    continue;
                if (!IsStateRebindCandidateLocked(mob))
                    continue;
                if (!DoesMobMatchStateType(mob, type))
                    continue;

                double dx;
                double dy;
                try
                {
                    dx = GetWorldX(mob) - x;
                    dy = GetWorldY(mob) - y;
                }
                catch
                {
                    continue;
                }

                if (!double.IsFinite(dx) || !double.IsFinite(dy))
                    continue;

                var distanceSq = dx * dx + dy * dy;
                if (!nativeWave && distanceSq > maxDistanceSq)
                    continue;

                GetMobWorldCells(mob, out var mobCx, out var mobCy);
                var cellExact = mobCx == entryCx && mobCy == entryCy;

                var isBound = MobToId.TryGetValue(mob, out _);
                if (isBound)
                {
                    // Already owned by another NetId. A same-cell same-type "twin" means the host
                    // gave one native enemy two ids; the enemy is already present, so remember the
                    // twin for the caller instead of spawning a duplicate replica.
                    if (cellExact)
                        twinCount++;
                    continue;
                }

                candidateCount++;
                var prefer = best == null ||
                             (cellExact && !bestCellExact) ||
                             (cellExact == bestCellExact && distanceSq < bestDistanceSq);
                if (prefer)
                {
                    if (best != null)
                    {
                        secondBestDistanceSq = bestDistanceSq;
                        secondBestCellExact = bestCellExact;
                    }
                    bestDistanceSq = distanceSq;
                    bestCellExact = cellExact;
                    best = mob;
                }
                else if (cellExact == bestCellExact && distanceSq < secondBestDistanceSq)
                {
                    secondBestDistanceSq = distanceSq;
                    secondBestCellExact = cellExact;
                }
            }

            if (best == null)
            {
                duplicateTwin = twinCount > 0;
                return false;
            }

            if (candidateCount > 1 &&
                secondBestDistanceSq < double.MaxValue &&
                secondBestCellExact == bestCellExact)
            {
                var gap = Math.Sqrt(secondBestDistanceSq) - Math.Sqrt(bestDistanceSq);
                // Registry batch binds pass a reservation set: identical-position same-type
                // candidates (group spawns like Flies) are interchangeable, and the reservation
                // guarantees each local mob is consumed by at most one NetId in the batch. The
                // ambiguity gap check would otherwise permanently refuse both entries.
                if (reservedMobs == null && !IsBossRelatedEntity(type) && gap < ClientStateRebindMinimumGapPx)
                    return false;
            }

            TryRebindTrackedMobSyncIdLocked(best, netId);
            bound = best;
            return true;
        }

        /// <summary>
        /// Client: make a mob that the local game spawned after level build available for binding.
        /// </summary>
        /// <remarks>
        /// Only mobs present when the level was built were ever entered into the tracked list on a
        /// client. Anything the local game created afterwards - an elite summoned by a shrine, a
        /// minion from a replayed summon skill, zombies rising from graves - was invisible to the
        /// binder, so when the host registered its own copy the client built a second replica and
        /// kept the local one as an unbound, frozen, immortal duplicate. Entering it as an unbound
        /// candidate lets MOBREG or the next full state bind the mob that already exists.
        /// </remarks>
        private void TrackUnboundClientMobLocked(Mob mob)
        {
            if (mob == null || FindTrackedMobIndexLocked(mob) >= 0 || MobToId.ContainsKey(mob))
                return;

            trackedMobs.Add(mob);
            trackedMobIndices[mob] = trackedMobs.Count - 1;
            _trackedMobValidationPending = true;

            TryAdoptSyntheticReplicaIdentityLocked(mob);
        }

        /// <summary>Non-zero while this client is itself constructing a stand-in replica.</summary>
        private int _clientCreatingReplicaDepth;

        /// <summary>Stand-ins this client built for a host enemy it had no local copy of, with their creation time.</summary>
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob, System.Runtime.CompilerServices.StrongBox<long>> _clientSyntheticReplicaCreatedTicks = new();

        private const double ClientSyntheticTwinWindowSeconds = 3.0;
        private const double ClientSyntheticTwinMaxDistancePx = 24.0 * 6.0;

        /// <summary>
        /// Resolves the ordering race between the host's registration and the local game's own spawn.
        /// </summary>
        /// <remarks>
        /// When the host spawns an enemy at runtime, two things reach the client in no fixed order:
        /// the host's registration, and the client's own game producing the same enemy (a replayed
        /// summon, a shrine, a spawner). If the local spawn comes first the registration simply binds
        /// it. If the registration comes first the client has already built a stand-in, and the real
        /// local enemy that appears a moment later would be left over - unbound, frozen and standing
        /// in the same spot. In that case the genuine game-spawned enemy takes over the host identity
        /// and the freshly built stand-in is retired, so one enemy remains either way.
        /// </remarks>
        private void TryAdoptSyntheticReplicaIdentityLocked(Mob newcomer)
        {
            if (newcomer == null || System.Threading.Volatile.Read(ref _clientCreatingReplicaDepth) > 0)
                return;

            string type;
            double x;
            double y;
            try
            {
                type = BuildMobStateTypeSignature(newcomer);
                x = GetWorldX(newcomer);
                y = GetWorldY(newcomer);
            }
            catch
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(type))
                return;

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            Mob? standIn = null;
            var standInSyncId = -1;
            var bestDistanceSq = ClientSyntheticTwinMaxDistancePx * ClientSyntheticTwinMaxDistancePx;
            foreach (var pair in MobToId)
            {
                var candidate = pair.Key;
                if (candidate == null || ReferenceEquals(candidate, newcomer) || pair.Value <= 0)
                    continue;
                if (!_clientSyntheticReplicaCreatedTicks.TryGetValue(candidate, out var created))
                    continue;
                if (System.Diagnostics.Stopwatch.GetElapsedTime(created.Value, now).TotalSeconds > ClientSyntheticTwinWindowSeconds)
                    continue;

                try
                {
                    if (candidate.destroyed || !DoesMobMatchStateType(candidate, type))
                        continue;

                    var dx = GetWorldX(candidate) - x;
                    var dy = GetWorldY(candidate) - y;
                    var distanceSq = dx * dx + dy * dy;
                    if (distanceSq > bestDistanceSq)
                        continue;

                    bestDistanceSq = distanceSq;
                    standIn = candidate;
                    standInSyncId = pair.Value;
                }
                catch
                {
                }
            }

            if (standIn == null || standInSyncId <= 0)
                return;

            TryRebindTrackedMobSyncIdLocked(newcomer, standInSyncId);
            _clientSyntheticReplicaCreatedTicks.Remove(standIn);
            MobSyncTrace.LogBindSyncId("native_spawn_replaces_stand_in", standInSyncId, type, x, y);

            // destroy() only flags the entity for the level's own cleanup pass; it runs no death
            // logic, so the stand-in leaves without loot, effects or a kill credit.
            try { standIn.destroy(); } catch { }
        }
    }
}
