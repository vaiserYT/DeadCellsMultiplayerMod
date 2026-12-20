using System.Buffers.Text;
using System.Globalization;
using dc;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using Serilog;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobReplication
    {
        [Flags]
        internal enum HostMobDirtyFlags
        {
            None = 0,
            Move = 1 << 0,
            State = 1 << 1,
            ForceState = 1 << 2
        }

        [Flags]
        private enum ClientMobDirtyFlags
        {
            None = 0,
            Draw = 1 << 0,
            Affect = 1 << 1,
            ForceDraw = 1 << 2,
            ForceAffect = 1 << 3
        }

        private readonly struct HostMobObservedState
        {
            public readonly double X;
            public readonly double Y;
            public readonly int Dir;
            public readonly int Life;
            public readonly int MaxLife;
            public readonly string AnimPayload;
            public readonly string MobType;
            public readonly string StatePayload;
            public readonly bool VisibleForSync;
            public readonly double StatePayloadFrame;
            // The managed registration the state was observed from. Mob.type and the runtime class
            // are immutable for a mob instance, so while the same registration keeps the syncId we
            // reuse the previous MobType instead of rebuilding the signature every frame.
            public readonly Mob MobRef;

            public HostMobObservedState(
                double x,
                double y,
                int dir,
                int life,
                int maxLife,
                string animPayload,
                string mobType,
                string statePayload,
                bool visibleForSync,
                double statePayloadFrame,
                Mob mobRef)
            {
                X = x;
                Y = y;
                Dir = dir;
                Life = life;
                MaxLife = maxLife;
                AnimPayload = animPayload ?? string.Empty;
                MobType = mobType ?? string.Empty;
                StatePayload = statePayload ?? string.Empty;
                VisibleForSync = visibleForSync;
                StatePayloadFrame = statePayloadFrame;
                MobRef = mobRef;
            }
        }

        private readonly struct ClientDrawObservedState
        {
            public readonly bool IsOutOfGame;
            public readonly bool IsOnScreen;

            public ClientDrawObservedState(bool isOutOfGame, bool isOnScreen)
            {
                IsOutOfGame = isOutOfGame;
                IsOnScreen = isOnScreen;
            }
        }

        private readonly Dictionary<int, HostMobObservedState> hostObservedMobStatesBySyncId = new();
        private readonly HashSet<int> hostStatePayloadDirtySyncIds = new();
        private readonly Dictionary<int, HostMobDirtyFlags> hostDirtyFlagsBySyncId = new();
        private readonly Queue<int> hostDirtyMobQueue = new();
        private readonly HashSet<int> hostDirtyQueuedSyncIds = new();
        private readonly Dictionary<int, double> hostLastSendFrameBySyncId = new();
        private readonly Dictionary<int, ClientDrawObservedState> clientObservedDrawStateBySyncId = new();
        private readonly Dictionary<int, double> clientDrawHeartbeatFrameBySyncId = new();
        private readonly Dictionary<int, ClientMobDirtyFlags> clientDirtyFlagsBySyncId = new();
        private readonly Queue<int> clientDirtyMobQueue = new();
        private readonly HashSet<int> clientDirtyQueuedSyncIds = new();

        internal void ObserveHostMobForDirtyQueue(Mob mob)
        {
            if (mob == null || !session.Registry.IsSyncMob(mob))
                return;
            if (!session.Registry.TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                return;

            // Phase 16 relevance-before-observation gate. When no connected client has registered
            // interest in this mob (MOBDRAW IsOutOfGame=false), skip the snapshot build and dirty
            // detection entirely: O(1) lock + TryGetValue + Count, no allocations, no per-client
            // enumeration. Interest is re-established by TryApplyHostDrawRequestLocked, which
            // re-opens the set AND enqueues State|ForceState on the same frame, so the client still
            // receives a current authoritative state (the existing re-interest mechanism - no second
            // resync added). SetHostClientInterestLocked invalidates the observed/last-sent caches
            // when the last interested client leaves, so that ForceState rebuild is guaranteed fresh.
            //
            // Lifecycle and repair traffic deliberately bypasses this gate: MOBREG/MOBUNREG go
            // through the registry flush, MOBDIE goes through Hook_Mob_onDie/SendMobDie, and every
            // forced repair (boss phase, stall recovery, remote activation, rebind) enqueues dirty
            // directly via QueueHostMobDirty/EnqueueHostMobDirtyLocked. The periodic resync
            // scheduler (FlushHostPriorityResync) also iterates all tracked mobs unconditionally,
            // which is what bootstraps a freshly connecting client before it can send any MOBDRAW.
            if (!IsMobClientVisibleForSync(syncId))
                return;

            double x;
            double y;
            int dir;
            int life;
            int maxLife;
            try
            {
                x = GetWorldX(mob);
                y = GetWorldY(mob);
                dir = NormalizeDir(mob.dir);
                life = mob.life;
                maxLife = mob.maxLife;
            }
            catch
            {
                return;
            }

            var visibleForSync = IsMobOnScreenForSync(mob);
            var observationFrame = session.Registry.GetCurrentFrame(mob);

            // Skip heavy state-payload builds for idle off-screen mobs. Anim still rebuilds whenever
            // the mob is visible so in-place attack cycles keep syncing. PrisonCourtyard (~100
            // tracked) previously built BOTH payloads every postUpdate — main-thread stall, idle CPU.
            HostMobObservedState previous;
            var hasPrevious = false;
            var payloadDirty = false;
            lock (Sync)
            {
                hasPrevious = hostObservedMobStatesBySyncId.TryGetValue(syncId, out previous);
                payloadDirty = hostStatePayloadDirtySyncIds.Contains(syncId);
            }

            var needsAnim = visibleForSync;
            var needsStatePayload = true;
            var lifeChanged = false;
            var visibilityChanged = false;
            var moveChanged = false;
            if (hasPrevious)
            {
                lifeChanged = life != previous.Life || maxLife != previous.MaxLife;
                visibilityChanged = visibleForSync != previous.VisibleForSync;
                moveChanged = visibleForSync && (
                    !previous.VisibleForSync ||
                    !IsApproximatelyEqual(previous.X, x, MobStatePositionEpsilon) ||
                    !IsApproximatelyEqual(previous.Y, y, MobStatePositionEpsilon) ||
                    previous.Dir != dir);

                var refreshDue = observationFrame - previous.StatePayloadFrame >= HostStatePayloadRefreshIntervalFrames;
                // Affect hooks mark the payload immediately. Otherwise visible metadata is rebuilt
                // on a short cadence instead of once per mob per frame. Off-screen unchanged mobs
                // continue to reuse the cached payload until the reliable resync path covers them.
                needsStatePayload = payloadDirty || lifeChanged || visibilityChanged ||
                                    (visibleForSync && refreshDue);

                if (!visibleForSync && !lifeChanged && !visibilityChanged && !moveChanged && !payloadDirty)
                    needsStatePayload = false;
            }

            var animPayload = needsAnim ? BuildAnimPayload(mob) : string.Empty;
            // BuildMobStateTypeSignature allocates (type string + runtime-class FullName + joined
            // string) and runs per tracked host mob per frame. The previous signature can only be
            // stale when a different mob took over the syncId, so reuse it while the same managed
            // registration owns the slot and only rebuild for first observation / rebind.
            var mobType = hasPrevious &&
                          !string.IsNullOrEmpty(previous.MobType) &&
                          ReferenceEquals(previous.MobRef, mob)
                ? previous.MobType
                : BuildMobStateTypeSignature(mob);
            var statePayload = needsStatePayload
                ? BuildHostMobStatePayload(mob)
                : (hasPrevious ? previous.StatePayload : string.Empty);
            MobSyncTrace.RecordHostObservation(visibleForSync, needsAnim, needsStatePayload);

            lock (Sync)
            {
                var flags = HostMobDirtyFlags.None;
                if (!hostObservedMobStatesBySyncId.TryGetValue(syncId, out previous))
                {
                    if (!needsStatePayload)
                        statePayload = BuildHostMobStatePayload(mob);
                    flags = HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState;
                }
                else
                {
                    if (life != previous.Life || maxLife != previous.MaxLife)
                        flags |= HostMobDirtyFlags.State;

                    if (!string.Equals(previous.MobType, mobType, StringComparison.Ordinal) ||
                        (needsStatePayload &&
                         !string.Equals(previous.StatePayload, statePayload, StringComparison.Ordinal)))
                        flags |= HostMobDirtyFlags.State;

                    if (visibleForSync)
                    {
                        var snapshotMoveChanged =
                            !previous.VisibleForSync ||
                            !IsApproximatelyEqual(previous.X, x, MobStatePositionEpsilon) ||
                            !IsApproximatelyEqual(previous.Y, y, MobStatePositionEpsilon) ||
                            previous.Dir != dir ||
                            !string.Equals(previous.AnimPayload, animPayload, StringComparison.Ordinal);

                        if (snapshotMoveChanged)
                            flags |= previous.VisibleForSync ? HostMobDirtyFlags.Move : HostMobDirtyFlags.ForceState;
                    }
                    else if (previous.VisibleForSync)
                    {
                        flags |= HostMobDirtyFlags.State;
                    }
                }

                hostObservedMobStatesBySyncId[syncId] = new HostMobObservedState(
                    x,
                    y,
                    dir,
                    life,
                    maxLife,
                    animPayload,
                    mobType,
                    statePayload,
                    visibleForSync,
                    needsStatePayload ? observationFrame : previous.StatePayloadFrame,
                    mob);

                if (needsStatePayload)
                    hostStatePayloadDirtySyncIds.Remove(syncId);

                if (flags != HostMobDirtyFlags.None)
                    EnqueueHostMobDirtyLocked(syncId, flags);
            }
        }

        internal void ObserveClientMobForDirtyQueue(Mob mob)
        {
            if (mob == null || !session.Registry.IsSyncMob(mob))
                return;
            if (!session.Registry.TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
            {
                // Start the "no host counterpart" clock from when the mob is first seen unbound,
                // not from the first lethal hit, so the grace window has usually elapsed already
                // by the time a player is actually fighting it.
                session.Lifecycle.ObserveUnbound(mob);
                return;
            }

            bool isOutOfGame;
            bool isOnScreen;
            try
            {
                isOutOfGame = mob.isOutOfGame;
                isOnScreen = mob.isOnScreen;
            }
            catch
            {
                return;
            }

            lock (Sync)
            {
                var current = new ClientDrawObservedState(isOutOfGame, isOnScreen);
                var frame = session.Registry.GetCurrentFrame(mob);
                if (!clientObservedDrawStateBySyncId.TryGetValue(syncId, out var previous))
                {
                    clientObservedDrawStateBySyncId[syncId] = current;
                    clientDrawHeartbeatFrameBySyncId[syncId] = frame;
                    EnqueueClientMobDirtyLocked(syncId, ClientMobDirtyFlags.Draw | ClientMobDirtyFlags.ForceDraw);
                    return;
                }

                clientObservedDrawStateBySyncId[syncId] = current;
                if (previous.IsOutOfGame != current.IsOutOfGame || previous.IsOnScreen != current.IsOnScreen)
                {
                    clientDrawHeartbeatFrameBySyncId[syncId] = frame;
                    EnqueueClientMobDirtyLocked(syncId, ClientMobDirtyFlags.Draw);
                    return;
                }

                // Interest heartbeat. MOBDRAW travels unreliable and the change-gate above dedupes
                // against the last sent value: if the draw that granted interest is lost and the
                // visibility state never changes again, the host relevance gate stays closed
                // forever and the mob freezes for this client (states/moves stop streaming).
                // Re-assert interest on a slow cadence so a lost draw self-heals.
                if (!current.IsOutOfGame)
                {
                    clientDrawHeartbeatFrameBySyncId.TryGetValue(syncId, out var lastBeatFrame);
                    if (frame - lastBeatFrame >= ClientDrawHeartbeatIntervalFrames)
                    {
                        clientDrawHeartbeatFrameBySyncId[syncId] = frame;
                        EnqueueClientMobDirtyLocked(syncId, ClientMobDirtyFlags.ForceDraw);
                    }
                }
            }
        }

        internal void QueueInitialMobSync(Mob mob)
        {
            if (mob == null || !session.Registry.IsSyncMob(mob))
                return;

            var net = LobbySession.NetRef;
            if (IsHost(net))
            {
                QueueHostMobDirty(mob, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);

                // The MOBREG broadcast is a burst that only refills when the level identity token
                // changes, so once the post-rebuild bootstrap is spent the client is never told
                // about anything spawned afterwards — burrowing Worms, summons, malaise waves,
                // elite replacements. The host allocates a NetId, the client never learns it, and
                // every hit on that mob fails as missing_sync_id. Re-arm the broadcast here so a
                // runtime registration reaches the client.
                //
                // MOBREG is idempotent (the client skips ids it has already bound), so re-sending
                // the whole registry is safe; FlushHostMobRegistry's interval gate keeps a burst of
                // spawns from turning into a packet per mob.
                session.Registry.MarkHostMobRegistryDirtyForRuntimeSpawn();
                return;
            }

            if (IsClient(net))
                QueueClientMobDirty(mob, ClientMobDirtyFlags.Draw | ClientMobDirtyFlags.Affect | ClientMobDirtyFlags.ForceDraw | ClientMobDirtyFlags.ForceAffect);
        }

        internal void QueueHostMobDirty(Mob mob, HostMobDirtyFlags flags)
        {
            if (mob == null || flags == HostMobDirtyFlags.None)
                return;
            if (!session.Registry.TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                return;

            lock (Sync)
            {
                EnqueueHostMobDirtyLocked(syncId, flags);
            }
        }

        private void QueueClientMobDirty(Mob mob, ClientMobDirtyFlags flags)
        {
            if (mob == null || flags == ClientMobDirtyFlags.None)
                return;
            if (!session.Registry.TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                return;

            lock (Sync)
            {
                EnqueueClientMobDirtyLocked(syncId, flags);
            }
        }

        internal void EnqueueHostMobDirtyLocked(int syncId, HostMobDirtyFlags flags)
        {
            if (syncId < 0 || flags == HostMobDirtyFlags.None)
                return;

            if (hostDirtyFlagsBySyncId.TryGetValue(syncId, out var existing))
                hostDirtyFlagsBySyncId[syncId] = existing | flags;
            else
                hostDirtyFlagsBySyncId[syncId] = flags;

            if (hostDirtyQueuedSyncIds.Add(syncId))
                hostDirtyMobQueue.Enqueue(syncId);
        }

        private void EnqueueClientMobDirtyLocked(int syncId, ClientMobDirtyFlags flags)
        {
            if (syncId < 0 || flags == ClientMobDirtyFlags.None)
                return;

            if (clientDirtyFlagsBySyncId.TryGetValue(syncId, out var existing))
                clientDirtyFlagsBySyncId[syncId] = existing | flags;
            else
                clientDirtyFlagsBySyncId[syncId] = flags;

            if (clientDirtyQueuedSyncIds.Add(syncId))
                clientDirtyMobQueue.Enqueue(syncId);
        }

        private bool TryDequeuePendingHostDirtyMob(out Mob? mob, out int syncId, out HostMobDirtyFlags flags)
        {
            while (true)
            {
                syncId = -1;
                flags = HostMobDirtyFlags.None;
                mob = null;

                // Single lock acquisition: flags removal and mob resolution used to happen under
                // two separate locks, which let a concurrent RemoveTrackedMobLocked slip between
                // them and silently drop the pending update (only the 8-frame keyframe healed it).
                lock (Sync)
                {
                    if (hostDirtyMobQueue.Count <= 0)
                        return false;

                    syncId = hostDirtyMobQueue.Dequeue();
                    hostDirtyQueuedSyncIds.Remove(syncId);
                    if (!hostDirtyFlagsBySyncId.TryGetValue(syncId, out flags))
                        continue;

                    hostDirtyFlagsBySyncId.Remove(syncId);
                    mob = session.Registry.ResolveMobBySyncIdLocked(syncId);
                }

                if (mob != null)
                    return true;
            }
        }

        private bool TryDequeuePendingClientDirtyMob(out Mob? mob, out int syncId, out ClientMobDirtyFlags flags)
        {
            while (true)
            {
                syncId = -1;
                flags = ClientMobDirtyFlags.None;
                mob = null;

                lock (Sync)
                {
                    if (clientDirtyMobQueue.Count <= 0)
                        return false;

                    syncId = clientDirtyMobQueue.Dequeue();
                    clientDirtyQueuedSyncIds.Remove(syncId);
                    if (!clientDirtyFlagsBySyncId.TryGetValue(syncId, out flags))
                        continue;

                    clientDirtyFlagsBySyncId.Remove(syncId);
                    mob = session.Registry.ResolveMobBySyncIdLocked(syncId);
                }

                if (mob != null)
                    return true;
            }
        }

        internal void FlushHostDirtyMobQueue(NetNode net)
        {
            if (session.Registry.IsSyncQuiescedForTransition())
                return;

            if (!IsHost(net))
                return;

            _batchSnapshotsScratch.Clear();
            _moveSnapshotsScratch.Clear();
            var stateBytes = GetWireLineBaseBytes("MOBSTATE|");
            var moveBytes = GetWireLineBaseBytes("MOBMOVE|");

            // Process only the entries that existed when this frame's flush began. A move that is
            // not due yet is intentionally re-queued for a later frame. The old unbounded while
            // loop immediately dequeued that same re-queued id again, which could spin on the game
            // thread for mid-range/dormant mobs and make vanilla AI look frozen under real play.
            int entriesToProcess;
            lock (Sync)
                entriesToProcess = hostDirtyMobQueue.Count;

            for (var processed = 0; processed < entriesToProcess; processed++)
            {
                if (!TryDequeuePendingHostDirtyMob(out var mob, out var syncId, out var flags))
                    break;
                if (mob == null)
                    continue;
                if (!TryBuildHostDirtySnapshotForQueue(mob, syncId, flags, out var sendState, out var stateSnapshot, out var moveSnapshot))
                    continue;

                if (sendState)
                {
                    var entryBytes = EstimateMobStateWireBytes(stateSnapshot, _batchSnapshotsScratch.Count);
                    if (_batchSnapshotsScratch.Count > 0 && stateBytes + entryBytes > MobWirePacketByteBudget)
                    {
                        TrySendHostStatesBatchAsync(net, _batchSnapshotsScratch);
                        _batchSnapshotsScratch.Clear();
                        stateBytes = GetWireLineBaseBytes("MOBSTATE|");
                    }

                    RecordHostMobSendFrame(syncId);
                    _batchSnapshotsScratch.Add(stateSnapshot);
                    stateBytes += entryBytes;
                    continue;
                }

                var moveEntryBytes = EstimateMobMoveWireBytes(moveSnapshot, _moveSnapshotsScratch.Count);
                if (_moveSnapshotsScratch.Count > 0 && moveBytes + moveEntryBytes > MobMoveWirePacketByteBudget)
                {
                    TrySendHostMovesBatchAsync(net, _moveSnapshotsScratch);
                    _moveSnapshotsScratch.Clear();
                    moveBytes = GetWireLineBaseBytes("MOBMOVE|");
                }

                RecordHostMobSendFrame(syncId);
                _moveSnapshotsScratch.Add(moveSnapshot);
                moveBytes += moveEntryBytes;
            }

            if (_batchSnapshotsScratch.Count > 0)
            {
                TrySendHostStatesBatchAsync(net, _batchSnapshotsScratch);
                _batchSnapshotsScratch.Clear();
            }

            if (_moveSnapshotsScratch.Count > 0)
            {
                TrySendHostMovesBatchAsync(net, _moveSnapshotsScratch);
                _moveSnapshotsScratch.Clear();
            }
        }

        internal void TrySendHostStatesBatchAsync(NetNode net, List<NetNode.MobStateSnapshot> batch)
        {
            MobSyncTrace.LogSendStatesBatch("host", batch);
            try
            {
                // Test build: keep host authority packets on the game/network frame path instead
                // of scheduling background sends. It removes one source of stale old-level packets
                // racing with level disposal/rebuild while keeping the existing wire protocol.
                net.SendMobStates(batch);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobSync] host state batch send failed");
            }
        }

        private void TrySendHostMovesBatchAsync(NetNode net, List<NetNode.MobMoveSnapshot> batch)
        {
            MobSyncTrace.LogSendMovesBatch("host", batch);
            try
            {
                net.SendMobMoves(batch);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MobSync] host move batch send failed");
            }
        }

        // Vanilla can put the client copy to sleep just outside its camera,
        // even though the host is still simulating it near the remote player.
        internal void QueueRemotePatrolMoveLocked(Mob mob, int id)
        {
            if (hostLastSendFrameBySyncId.TryGetValue(id, out var last) &&
                session.Registry.GetCurrentFrame(mob) - last < 3) return;
            if (hostLastSentMobStatesBySyncId.TryGetValue(id, out var sent) &&
                System.Math.Abs(sent.X - GetWorldX(mob)) < 1 && System.Math.Abs(sent.Y - GetWorldY(mob)) < 1) return;
            EnqueueHostMobDirtyLocked(id, HostMobDirtyFlags.Move);
        }

        private bool IsHostMobMoveDue(Mob mob, int syncId)
        {
            var interval = GetHostMobMoveInterval(mob);
            if (interval <= 0)
                return true;

            lock (Sync)
            {
                if (hostLastSendFrameBySyncId.TryGetValue(syncId, out var lastFrame))
                {
                    var frame = session.Registry.GetCurrentFrame(mob);
                    return frame - lastFrame >= interval;
                }

                return true;
            }
        }

        private void RecordHostMobSendFrame(int syncId)
        {
            lock (Sync)
            {
                hostLastSendFrameBySyncId[syncId] = session.Registry.GetCurrentFrame(null);
            }
        }

        private double GetHostMobMoveInterval(Mob mob)
        {
            if (mob == null)
                return 1.0;

            var priority = GetHostMobSyncPriority(mob);
            return priority switch
            {
                HostMobSyncPriority.Active => 1.0,
                HostMobSyncPriority.MidRange => 3.0,
                HostMobSyncPriority.Dormant => 10.0,
                _ => 1.0
            };
        }

        private bool TryBuildHostDirtySnapshotForQueue(
            Mob mob,
            int syncId,
            HostMobDirtyFlags flags,
            out bool sendStateSnapshot,
            out NetNode.MobStateSnapshot stateSnapshot,
            out NetNode.MobMoveSnapshot moveSnapshot)
        {
            sendStateSnapshot = true;
            stateSnapshot = default;
            moveSnapshot = default;
            if (mob == null || syncId < 0 || flags == HostMobDirtyFlags.None)
                return false;

            var forceState = (flags & HostMobDirtyFlags.ForceState) != 0;
            var wantsState = forceState || (flags & HostMobDirtyFlags.State) != 0;
            var wantsMove = (flags & HostMobDirtyFlags.Move) != 0;
            if (!wantsState && !wantsMove)
                return false;

            if (!wantsState && !IsMobOnScreenForSync(mob))
                return false;

            return TryBuildHostMobDeltaSnapshot(
                mob,
                syncId,
                forceFullState: forceState,
                out sendStateSnapshot,
                out stateSnapshot,
                out moveSnapshot);
        }

        /// <summary>
        /// Single priority resync scheduler: bosses first, then active/visible mobs, then budgeted
        /// catch-up for the rest. Replaces the old boss-2f / active-6f / full-30f triple flush.
        /// </summary>
        internal void FlushHostPriorityResync(NetNode net)
        {
            if (!IsHost(net) || session.Registry.IsSyncQuiescedForTransition())
                return;
            if (!session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                return;

            var frame = session.Registry.GetCurrentFrame(null);
            var sendBoss = false;
            var sendActive = false;
            var sendCatchUp = false;
            var bootstrapping = false;
            lock (Sync)
            {
                if (_lastHostBossReliableKeyframeToken != identityToken)
                {
                    _lastHostBossReliableKeyframeToken = identityToken;
                    _lastHostBossReliableKeyframeFrame = -99999.0;
                }

                if (_lastHostActiveReliableKeyframeToken != identityToken)
                {
                    _lastHostActiveReliableKeyframeToken = identityToken;
                    _lastHostActiveReliableKeyframeFrame = -99999.0;
                }

                if (_lastHostAuthoritativeFullResyncToken != identityToken)
                {
                    _lastHostAuthoritativeFullResyncToken = identityToken;
                    _lastHostAuthoritativeFullResyncFrame = -99999.0;
                    _hostCatchUpResyncCursor = 0;
                    _hostAuthoritativeBootstrapResyncsRemaining = session.Registry.Count > 0
                        ? HostAuthoritativeBootstrapResyncCount
                        : 0;
                }

                if (frame - _lastHostBossReliableKeyframeFrame >= HostBossReliableKeyframeIntervalFrames)
                {
                    _lastHostBossReliableKeyframeFrame = frame;
                    sendBoss = true;
                }

                if (frame - _lastHostActiveReliableKeyframeFrame >= HostActiveReliableKeyframeIntervalFrames)
                {
                    _lastHostActiveReliableKeyframeFrame = frame;
                    sendActive = true;
                }

                bootstrapping = _hostAuthoritativeBootstrapResyncsRemaining > 0;
                var catchUpInterval = bootstrapping
                    ? HostAuthoritativeBootstrapResyncIntervalFrames
                    : HostAuthoritativeFullResyncIntervalFrames;
                if (frame - _lastHostAuthoritativeFullResyncFrame >= catchUpInterval)
                {
                    _lastHostAuthoritativeFullResyncFrame = frame;
                    if (_hostAuthoritativeBootstrapResyncsRemaining > 0)
                        _hostAuthoritativeBootstrapResyncsRemaining--;
                    sendCatchUp = true;
                }

                if (!sendBoss && !sendActive && !sendCatchUp)
                    return;

                _batchMobsScratch.Clear();
                for (var i = 0; i < session.Registry.Count; i++)
                {
                    var mob = session.Registry.Mobs[i];
                    if (mob != null)
                        _batchMobsScratch.Add(mob);
                }
            }

            if (_batchMobsScratch.Count == 0)
                return;

            // Pass 1: bosses
            if (sendBoss)
                FlushHostPriorityResyncPass(net, preferBoss: true, preferActive: false, includeAll: false, bootstrap: false);

            // Pass 2: active/visible non-boss
            if (sendActive)
                FlushHostPriorityResyncPass(net, preferBoss: false, preferActive: true, includeAll: false, bootstrap: false);

            // Pass 3: budgeted catch-up for remaining tracked mobs
            if (sendCatchUp)
            {
                FlushHostPriorityResyncPass(net, preferBoss: false, preferActive: false, includeAll: true, bootstrap: bootstrapping);
            }

            _batchMobsScratch.Clear();
        }

        private void FlushHostPriorityResyncPass(
            NetNode net,
            bool preferBoss,
            bool preferActive,
            bool includeAll,
            bool bootstrap)
        {
            _batchSnapshotsScratch.Clear();
            var stateBytes = GetWireLineBaseBytes("MOBSTATE|");
            var sent = 0;

            // The catch-up pass is budgeted, and it used to restart at index 0 every time. On any
            // level with more tracked mobs than the budget, everything past the first 48 was never
            // refreshed at all, so a far-away enemy whose one-off packets were missed stayed wrong
            // for the rest of the level. Resume where the previous pass stopped instead.
            var count = _batchMobsScratch.Count;
            var start = 0;
            if (includeAll)
            {
                start = _hostCatchUpResyncCursor;
                if (start < 0 || start >= count)
                    start = 0;
            }

            var nextCursor = 0;
            for (var step = 0; step < count; step++)
            {
                var i = (start + step) % count;
                var mob = _batchMobsScratch[i];
                if (mob == null)
                    continue;

                if (includeAll && sent >= HostPriorityResyncCatchUpBudgetPerFlush)
                {
                    nextCursor = i;
                    break;
                }

                if (!session.Registry.TryGetMobSyncId(mob, out var syncId) || syncId < 0)
                    continue;

                // Steady-state catch-up is repair traffic for mobs clients actually track. A mob
                // with no registered client interest is already skipped by the dirty queue
                // (Phase 16 relevance gate); force-rebuilding its full state payload here was
                // the dominant HostFlush cost (~35ms median per catch-up with 80+ tracked mobs)
                // for packets nobody consumes. Bootstrap bursts stay ungated so a freshly
                // connected client is covered before it can send any MOBDRAW.
                if (includeAll && !bootstrap && !IsMobClientVisibleForSync(syncId))
                    continue;

                var priority = GetHostMobSyncPriority(mob);
                var isBoss = BossSyncHelpers.IsBossMob(mob);
                if (preferBoss && !isBoss)
                    continue;
                if (preferActive)
                {
                    if (isBoss)
                        continue;
                    if (priority != HostMobSyncPriority.Active)
                        continue;
                }
                else if (!preferBoss && !includeAll)
                {
                    continue;
                }

                if (!TryBuildHostMobDeltaSnapshot(
                        mob,
                        syncId,
                        forceFullState: true,
                        out var sendState,
                        out var stateSnapshot,
                        out _,
                        priorityHint: priority) || !sendState)
                {
                    continue;
                }

                var entryBytes = EstimateMobStateWireBytes(stateSnapshot, _batchSnapshotsScratch.Count);
                if (_batchSnapshotsScratch.Count > 0 && stateBytes + entryBytes > MobWirePacketByteBudget)
                {
                    TrySendHostStatesBatchAsync(net, _batchSnapshotsScratch);
                    _batchSnapshotsScratch.Clear();
                    stateBytes = GetWireLineBaseBytes("MOBSTATE|");
                }

                RecordHostMobSendFrame(syncId);
                _batchSnapshotsScratch.Add(stateSnapshot);
                stateBytes += entryBytes;
                sent++;
            }

            if (includeAll)
                _hostCatchUpResyncCursor = nextCursor;

            if (_batchSnapshotsScratch.Count > 0)
            {
                TrySendHostStatesBatchAsync(net, _batchSnapshotsScratch);
                _batchSnapshotsScratch.Clear();
            }
        }

        // Main-thread only (host frame flush).
        private int _hostCatchUpResyncCursor;

        internal void FlushClientDirtyMobQueue(NetNode net)
        {
            if (session.Registry.IsSyncQuiescedForTransition())
                return;

            if (!IsClient(net))
                return;

            _drawsScratch.Clear();
            _batchSnapshotsScratch.Clear();
            var drawBytes = GetWireLineBaseBytes("MOBDRAW|");
            var stateBytes = GetWireLineBaseBytes("MOBSTATE|");
            while (TryDequeuePendingClientDirtyMob(out var mob, out var syncId, out var flags))
            {
                if (mob == null)
                    continue;

                if ((flags & (ClientMobDirtyFlags.Draw | ClientMobDirtyFlags.ForceDraw)) != 0 &&
                    TryBuildClientDrawUpdate(net, mob, syncId, flags, out var draw))
                {
                    var drawEntryBytes = EstimateMobDrawWireBytes(draw, _drawsScratch.Count);
                    if (_drawsScratch.Count > 0 && drawBytes + drawEntryBytes > MobWirePacketByteBudget)
                    {
                        MobSyncTrace.LogSendDrawBatch("client", _drawsScratch);
                        net.SendMobDrawBatch(_drawsScratch);
                        _drawsScratch.Clear();
                        drawBytes = GetWireLineBaseBytes("MOBDRAW|");
                    }

                    _drawsScratch.Add(draw);
                    drawBytes += drawEntryBytes;
                }

                if ((flags & (ClientMobDirtyFlags.Affect | ClientMobDirtyFlags.ForceAffect)) != 0 &&
                    TryBuildClientAffectStateUpdate(mob, syncId, flags, out var affectSnapshot))
                {
                    var affectEntryBytes = EstimateMobStateWireBytes(affectSnapshot, _batchSnapshotsScratch.Count);
                    if (_batchSnapshotsScratch.Count > 0 && stateBytes + affectEntryBytes > MobWirePacketByteBudget)
                    {
                        MobSyncTrace.LogSendStatesBatch("client", _batchSnapshotsScratch);
                        net.SendMobStates(_batchSnapshotsScratch);
                        _batchSnapshotsScratch.Clear();
                        stateBytes = GetWireLineBaseBytes("MOBSTATE|");
                    }

                    _batchSnapshotsScratch.Add(affectSnapshot);
                    stateBytes += affectEntryBytes;
                }
            }

            if (_drawsScratch.Count > 0)
            {
                MobSyncTrace.LogSendDrawBatch("client", _drawsScratch);
                net.SendMobDrawBatch(_drawsScratch);
                _drawsScratch.Clear();
            }

            if (_batchSnapshotsScratch.Count > 0)
            {
                MobSyncTrace.LogSendStatesBatch("client", _batchSnapshotsScratch);
                net.SendMobStates(_batchSnapshotsScratch);
                _batchSnapshotsScratch.Clear();
            }
        }

        private bool TryBuildClientDrawUpdate(
            NetNode net,
            Mob mob,
            int syncId,
            ClientMobDirtyFlags flags,
            out NetNode.MobDraw draw)
        {
            draw = default;
            if (mob == null || syncId < 0 || net == null || net.id <= 0)
                return false;
            if (!session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                return false;

            bool isOutOfGame;
            bool isOnScreen;
            try
            {
                isOutOfGame = mob.isOutOfGame;
                isOnScreen = mob.isOnScreen;
            }
            catch
            {
                return false;
            }

            var forceDraw = (flags & ClientMobDirtyFlags.ForceDraw) != 0;
            lock (Sync)
            {
                if (!forceDraw &&
                    clientLastSentDrawStateBySyncId.TryGetValue(syncId, out var lastDraw) &&
                    lastDraw.IsOutOfGame == isOutOfGame &&
                    lastDraw.IsOnScreen == isOnScreen)
                {
                    return false;
                }

                clientLastSentDrawStateBySyncId[syncId] = new ClientDrawSentState(isOutOfGame, isOnScreen);
            }

            draw = new NetNode.MobDraw(net.id, syncId, isOutOfGame, isOnScreen, identityToken);
            return true;
        }

        private bool TryBuildClientAffectStateUpdate(
            Mob mob,
            int syncId,
            ClientMobDirtyFlags flags,
            out NetNode.MobStateSnapshot snapshot)
        {
            snapshot = default;
            if (mob == null || syncId < 0)
                return false;
            if (!session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                return false;

            var payload = BuildMobAffectPresencePayload(mob);
            var forceAffect = (flags & ClientMobDirtyFlags.ForceAffect) != 0;
            lock (Sync)
            {
                if (!forceAffect &&
                    clientLastSentAffectPayloadBySyncId.TryGetValue(syncId, out var lastPayload) &&
                    string.Equals(lastPayload, payload, StringComparison.Ordinal))
                {
                    return false;
                }

                clientLastSentAffectPayloadBySyncId[syncId] = payload;
            }

            snapshot = new NetNode.MobStateSnapshot(
                syncId,
                0.0,
                0.0,
                0,
                0,
                0,
                string.Empty,
                string.Empty,
                EncodeStatePayloadForWire(payload),
                identityToken);
            return true;
        }

        internal void Hook_Entity_setAffectS_MobSync(
            Hook_Entity.orig_setAffectS orig,
            Entity self,
            int id,
            double sec,
            Ref<double> ignoreResist,
            bool? allowResist)
        {
            orig(self, id, sec, ignoreResist, allowResist);
            TryMarkMobAffectDirty(self);
        }

        internal void Hook_Entity_addTimeToAffect_MobSync(
            Hook_Entity.orig_addTimeToAffect orig,
            Entity self,
            virtual_a_t_uniqId_val_ affect,
            double frames)
        {
            orig(self, affect, frames);
            TryMarkMobAffectDirty(self);
        }

        internal void Hook_Entity_removeAffects_MobSync(
            Hook_Entity.orig_removeAffects orig,
            Entity self,
            virtual_a_t_uniqId_val_ list)
        {
            orig(self, list);
            TryMarkMobAffectDirty(self);
        }

        internal void Hook_Entity_removeAllAffects_MobSync(
            Hook_Entity.orig_removeAllAffects orig,
            Entity self,
            int list)
        {
            orig(self, list);
            TryMarkMobAffectDirty(self);
        }

        private void TryMarkMobAffectDirty(Entity? entity)
        {
            if (entity is not Mob mob || !session.Registry.IsSyncMob(mob))
                return;

            var net = LobbySession.NetRef;
            if (IsHost(net))
            {
                if (session.Registry.TryGetMobSyncId(mob, out var syncId) && syncId > 0)
                {
                    lock (Sync)
                        hostStatePayloadDirtySyncIds.Add(syncId);
                }

                QueueHostMobDirty(mob, HostMobDirtyFlags.State);
                return;
            }

            if (IsClient(net))
            {
                if (System.Threading.Volatile.Read(ref suppressClientAffectDirtyDepth) > 0)
                    return;

                QueueClientMobDirty(mob, ClientMobDirtyFlags.Affect);
            }
        }

        private void ClearQueuedDirtyStateLocked()
        {
            hostObservedMobStatesBySyncId.Clear();
            hostStatePayloadDirtySyncIds.Clear();
            hostDirtyFlagsBySyncId.Clear();
            hostDirtyQueuedSyncIds.Clear();
            hostLastSendFrameBySyncId.Clear();
            while (hostDirtyMobQueue.Count > 0)
                hostDirtyMobQueue.Dequeue();

            clientObservedDrawStateBySyncId.Clear();
            clientDrawHeartbeatFrameBySyncId.Clear();
            clientDirtyFlagsBySyncId.Clear();
            clientDirtyQueuedSyncIds.Clear();
            while (clientDirtyMobQueue.Count > 0)
                clientDirtyMobQueue.Dequeue();
        }

        internal int GetWireLineBaseBytes(string prefix)
        {
            return prefix.Length + 1;
        }

        private int EstimateMobStateWireBytes(NetNode.MobStateSnapshot snapshot, int currentCount)
        {
            return (currentCount > 0 ? 1 : 0) +
                   GetInvariantWireLength(snapshot.Index) + 1 +
                   GetInvariantWireLength(snapshot.X) + 1 +
                   GetInvariantWireLength(snapshot.Y) + 1 +
                   GetInvariantWireLength(snapshot.Dir) + 1 +
                   GetInvariantWireLength(snapshot.Life) + 1 +
                   GetInvariantWireLength(snapshot.MaxLife) + 1 +
                   GetInvariantWireLength(snapshot.Generation) + 1 +
                   GetUtf8WireLength(snapshot.AnimPayload) + 1 +
                   GetUtf8WireLength(snapshot.Type) + 1 +
                   GetUtf8WireLength(snapshot.StatePayload);
        }

        private int EstimateMobMoveWireBytes(NetNode.MobMoveSnapshot snapshot, int currentCount)
        {
            // Must match the encoder exactly: this figure is what keeps a MOBMOVE line inside one
            // unreliable datagram. The old estimate left out time/dx/dy entirely, so real lines
            // ran well past the budget they were supposedly held to.
            return MobWireCodec.MeasureMobMoveEntryBytes(snapshot, currentCount > 0);
        }

        private int EstimateMobDrawWireBytes(NetNode.MobDraw draw, int currentCount)
        {
            return (currentCount > 0 ? 1 : 0) +
                   GetInvariantWireLength(draw.UserId) + 1 +
                   GetInvariantWireLength(draw.MobIndex) + 1 +
                   1 + 1 +
                   1 +
                   GetInvariantWireLength(draw.Generation);
        }

        private int GetUtf8WireLength(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return 0;

            // Payloads are wire-encoded ASCII except for URI-escaped type/anim tokens, whose
            // non-ASCII bytes are already percent-encoded (3 chars each). UTF8.GetByteCount walked
            // every string of every snapshot on every flush; a char count is within a byte of the
            // truth for escaped payloads, and the byte budget is a soft batching limit, not a
            // correctness constraint. Strings with raw non-ASCII (should not occur post-escape)
            // get the same small underestimate the old estimator's fallback tolerated.
            return value.Length;
        }

        private int GetInvariantWireLength(int value)
        {
            Span<byte> buffer = stackalloc byte[16];
            return Utf8Formatter.TryFormat(value, buffer, out var written) ? written : value.ToString(CultureInfo.InvariantCulture).Length;
        }

        private int GetInvariantWireLength(double value)
        {
            Span<byte> buffer = stackalloc byte[32];
            return Utf8Formatter.TryFormat(value, buffer, out var written) ? written : value.ToString(CultureInfo.InvariantCulture).Length;
        }
    }
}
