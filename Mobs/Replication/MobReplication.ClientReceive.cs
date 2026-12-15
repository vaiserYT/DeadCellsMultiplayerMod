using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobReplication
    {
        internal void ConsumeIncomingHostMobStates(NetNode net)
        {
            if (!net.TryConsumeMobStates(out var states))
                return;

            try
            {
                MobSyncTrace.LogRecvStates("hostStatesFromHost", states);
                if (session.Registry.IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingHostMobStates(states);
            }
            finally
            {
                NetNode.ReleaseConsumedList(states);
            }
        }

        internal void ConsumeIncomingHostMobMoves(NetNode net)
        {
            if (!net.TryConsumeMobMoves(out var moves))
                return;

            try
            {
                MobSyncTrace.LogRecvMoves("hostMovesFromHost", moves);
                if (session.Registry.IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingHostMobMoves(moves);
            }
            finally
            {
                NetNode.ReleaseConsumedList(moves);
            }
        }

        internal void ConsumeIncomingClientMobStates(NetNode net)
        {
            if (!net.TryConsumeMobStates(out var states))
                return;

            try
            {
                MobSyncTrace.LogRecvStates("clientAffectFromClient", states);
                if (session.Registry.IsSyncQuiescedForTransition())
                    return;
                ApplyIncomingClientMobStatesOnHost(states);
            }
            finally
            {
                NetNode.ReleaseConsumedList(states);
            }
        }

        private void ApplyIncomingClientMobStatesOnHost(IReadOnlyList<NetNode.MobStateSnapshot> states)
        {
            if (states == null || states.Count == 0)
                return;

            _clientAffectAppliesScratch.Clear();
            _latestPacketSyncIdsScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                session.Registry.PruneInvalidTrackedMobsLocked();
                // Queues append chunked packets. Process newest-to-oldest and accept one state
                // per sync id so a delayed older chunk cannot overwrite the latest affect state.
                for (int i = states.Count - 1; i >= 0; i--)
                {
                    var state = states[i];
                    if (!session.Registry.ShouldAcceptPacketGenerationLocked(state.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if (!_latestPacketSyncIdsScratch.Add(state.Index))
                        continue;

                    var mob = session.Registry.ResolveMobBySyncIdLocked(state.Index);
                    if (mob == null)
                        continue;
                    if (string.IsNullOrEmpty(state.StatePayload))
                        continue;

                    _clientAffectAppliesScratch.Add(new PendingClientAffectApply(state.Index, mob, state.StatePayload));
                }
            }

            session.Registry.LogRejectedPacketGeneration("clientStateOnHost", rejectedCount, rejectedGeneration);
            _latestPacketSyncIdsScratch.Clear();

            for (int i = 0; i < _clientAffectAppliesScratch.Count; i++)
            {
                var entry = _clientAffectAppliesScratch[i];
                ApplyClientReportedAffectStateOnHost(entry.SyncId, entry.Mob, entry.StatePayload);
            }

            _clientAffectAppliesScratch.Clear();
        }

        private void ApplyClientReportedAffectStateOnHost(int mobSyncId, Mob mob, string? wirePayload)
        {
            if (mob == null || mob.destroyed)
                return;
            if (BossSyncHelpers.IsBossMob(mob))
                return;

            if (!TryDecodeStatePayloadFromWire(wirePayload, out var payload))
                return;

            lock (Sync)
            {
                if (hostLastAppliedClientAffectPayloadBySyncId.TryGetValue(mobSyncId, out var lastApplied) &&
                    string.Equals(lastApplied, payload, StringComparison.Ordinal))
                {
                    return;
                }

                hostLastAppliedClientAffectPayloadBySyncId[mobSyncId] = payload;
            }

            // Client status reports are not authoritative over the host's complete affect list.
            // Track only affects that this client path actually created, so an empty/different client
            // payload cannot prune native elite phase, invulnerability, stun or mutation state.
            ApplyClientOwnedAffectPayloadOnHost(mobSyncId, mob, payload);
        }

        private void ApplyClientOwnedAffectPayloadOnHost(int mobSyncId, Mob mob, string payload)
        {
            if (mob == null || mob.destroyed || mobSyncId < 0)
                return;

            var desired = ParseAffectStatePayload(payload);
            HashSet<int>? previousOwned;
            lock (Sync)
            {
                hostClientOwnedAffectIdsByMob.TryGetValue(mob, out previousOwned);
            }

            // The common path is an unchanged or empty owned-affect set. Avoid copying two
            // HashSets for every client state packet; the dictionary value is replaced, never
            // mutated in place, so it is safe to inspect it outside the lock.
            if (previousOwned == null || previousOwned.Count == 0)
                return;

            HashSet<int>? nextOwned = null;
            foreach (var affectId in previousOwned)
            {
                if (desired.Contains(affectId))
                    continue;

                nextOwned ??= new HashSet<int>(previousOwned);
                try
                {
                    mob.removeAllAffects(affectId);
                    nextOwned.Remove(affectId);
                }
                catch
                {
                    // Keep ownership if removal failed so a later state can retry safely.
                }
            }

            // No differences means no dictionary write and no allocation.
            if (nextOwned == null)
                return;

            // Do not create new host affects from client presence reports. Client combat prediction
            // previously called setAffectS(..., 99999) here and permanently froze mobs after hits
            // during charge/attack (both peers). Host already applies damage via MOBHIT.

            lock (Sync)
            {
                if (nextOwned.Count > 0)
                    hostClientOwnedAffectIdsByMob[mob] = nextOwned;
                else
                    hostClientOwnedAffectIdsByMob.Remove(mob);
            }
        }

        private bool ShouldAcceptHostPositionFrameLocked(int syncId, double incomingFrame, bool forceWhenUntimed)
        {
            if (syncId < 0)
                return false;

            if (!double.IsFinite(incomingFrame) || incomingFrame <= 0.0)
            {
                if (forceWhenUntimed || !clientLastAcceptedHostPositionFrameBySyncId.ContainsKey(syncId))
                    return true;
                return false;
            }

            if (clientLastAcceptedHostPositionFrameBySyncId.TryGetValue(syncId, out var lastFrame) &&
                incomingFrame + 0.001 < lastFrame)
            {
                return false;
            }

            if (!clientLastAcceptedHostPositionFrameBySyncId.TryGetValue(syncId, out lastFrame) || incomingFrame > lastFrame)
                clientLastAcceptedHostPositionFrameBySyncId[syncId] = incomingFrame;
            return true;
        }

        private void ApplyIncomingHostMobStates(IReadOnlyList<NetNode.MobStateSnapshot> states)
        {
            if (states == null || states.Count == 0)
                return;

            _hostStateAppliesScratch.Clear();
            _usedTrackedMobsScratch.Clear();
            _latestPacketSyncIdsScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                session.Registry.PruneInvalidTrackedMobsLocked();

                // A newest delta snapshot may omit the type while an older full snapshot in the
                // same accumulated batch contains it. Cache current-generation type metadata first
                // so newest-wins processing can still bind a previously-unmapped mob safely.
                for (int i = 0; i < states.Count; i++)
                {
                    var metadataState = states[i];
                    if (metadataState.Generation == session.Registry.Generation &&
                        !string.IsNullOrWhiteSpace(metadataState.Type))
                    {
                        hostMobTypeBySyncId[metadataState.Index] = metadataState.Type;
                    }
                }

                // Incoming state packets are accumulated across wire chunks. Newest snapshot for
                // each sync id wins; this prevents stale HP/position data and 0-HP ghost regressions.
                for (int i = states.Count - 1; i >= 0; i--)
                {
                    var state = states[i];
                    if (!session.Registry.ShouldAcceptPacketGenerationLocked(state.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if (!_latestPacketSyncIdsScratch.Add(state.Index))
                        continue;

                    if (!string.IsNullOrWhiteSpace(state.Type))
                        hostMobTypeBySyncId[state.Index] = state.Type;

                    var effectiveState = state;
                    if (string.IsNullOrWhiteSpace(effectiveState.Type) &&
                        hostMobTypeBySyncId.TryGetValue(state.Index, out var cachedType) &&
                        !string.IsNullOrWhiteSpace(cachedType))
                    {
                        effectiveState = new NetNode.MobStateSnapshot(
                            state.Index, state.X, state.Y, state.Dir, state.Life, state.MaxLife,
                            state.AnimPayload, cachedType, state.StatePayload, state.Generation,
                            state.Time, state.Dx, state.Dy);
                    }

                    var mob = session.Registry.ResolveTrackedMobForIncomingStateLocked(effectiveState, _usedTrackedMobsScratch);
                    if (mob == null)
                    {
                        session.Registry.RecordMissingPacket();
                        session.Registry.LogFocusSyncLifecycleLocked(state.Index, "STATE_DROP", "resolve_null");
                        continue;
                    }
                    session.Registry.LogFocusSyncLifecycleLocked(state.Index, "STATE_APPLY", $"life={state.Life}");
                    if (state.Life > 0)
                        session.Lifecycle.MarkActiveLocked(state.Generation, state.Index);

                    _usedTrackedMobsScratch.Add(mob);
                    var incomingDir = NormalizeDir(state.Dir);
                    clientLastReportedMobLife[mob] = state.Life;
                    clientAuthoritativeStateSeenSyncIds.Add(state.Index);

                    var hasPreviousTarget = clientMobTargets.TryGetValue(mob, out var previousTarget);
                    var positionFresh = ShouldAcceptHostPositionFrameLocked(
                        state.Index,
                        state.Time,
                        forceWhenUntimed: !hasPreviousTarget || state.Life <= 0);
                    _hostStateAppliesScratch.Add(new PendingHostStateApply(
                        state.Index,
                        mob,
                        state.Life,
                        state.MaxLife,
                        positionFresh ? incomingDir : 0,
                        state.StatePayload ?? string.Empty));
                    var hasExplicitStatePayload = TryDecodeStatePayloadFromWire(state.StatePayload, out var mergedStatePayload);
                    if (!positionFresh && hasPreviousTarget)
                    {
                        // The interpolation pass reads this cache every frame. Leaving pre-hit
                        // HP here would undo ApplyAuthoritativeLifeState on the next update.
                        clientMobTargets[mob] = previousTarget.WithHealth(state.Life, state.MaxLife,
                            hasExplicitStatePayload ? mergedStatePayload : null);
                        continue;
                    }

                    var mergedAnimPayload = state.AnimPayload ?? string.Empty;
                    if (hasPreviousTarget)
                    {
                        if (string.IsNullOrEmpty(mergedAnimPayload))
                            mergedAnimPayload = previousTarget.AnimPayload;
                        if (!hasExplicitStatePayload)
                            mergedStatePayload = previousTarget.StatePayload;
                    }

                    var receivedFrame = session.Registry.GetCurrentFrame(mob);
                    var forcePositionSnap =
                        ShouldForceClientMobPositionSnap(
                            mob,
                            hasPreviousTarget,
                            previousTarget,
                            receivedFrame,
                            state.X,
                            state.Y,
                            state.AnimPayload);
                    var forceVerticalPositionSnap =
                        (hasPreviousTarget && previousTarget.ForceVerticalPositionSnap && !previousTarget.ForcePositionSnap) ||
                        ShouldForceClientMobVerticalPositionSnap(
                            mob,
                            hasPreviousTarget,
                            previousTarget,
                            state.X,
                            state.Y,
                            state.AnimPayload,
                            state.Dy);

                    _freshMoves.Add(mob);
                    clientMobTargets[mob] = new ClientMobState(
                        state.X,
                        state.Y,
                        incomingDir,
                        state.Life,
                        state.MaxLife,
                        mergedAnimPayload,
                        mergedStatePayload,
                        state.Time,
                        state.Dx,
                        state.Dy,
                        receivedFrame,
                        forcePositionSnap,
                        forceVerticalPositionSnap);
                }
            }

            session.Registry.LogRejectedPacketGeneration("hostStateOnClient", rejectedCount, rejectedGeneration);

            _usedTrackedMobsScratch.Clear();
            _latestPacketSyncIdsScratch.Clear();

            for (int i = 0; i < _hostStateAppliesScratch.Count; i++)
            {
                var entry = _hostStateAppliesScratch[i];
                if (entry.Dir != 0)
                {
                    try { entry.Mob.dir = entry.Dir; } catch { }
                }
                session.Lifecycle.ApplyAuthoritativeLifeState(entry.Mob, entry.Life, entry.MaxLife);
                ApplyAuthoritativeAffectState(entry.SyncId, entry.Mob, entry.StatePayload);
            }

            _hostStateAppliesScratch.Clear();
        }

        private void ApplyIncomingHostMobMoves(IReadOnlyList<NetNode.MobMoveSnapshot> moves)
        {
            if (moves == null || moves.Count == 0)
                return;

            _latestPacketSyncIdsScratch.Clear();
            var rejectedGeneration = 0;
            var rejectedCount = 0;
            lock (Sync)
            {
                session.Registry.PruneInvalidTrackedMobsLocked();

                for (int i = moves.Count - 1; i >= 0; i--)
                {
                    var move = moves[i];
                    if (!session.Registry.ShouldAcceptPacketGenerationLocked(move.Generation, ref rejectedCount, ref rejectedGeneration))
                        continue;
                    if (!_latestPacketSyncIdsScratch.Add(move.Index))
                        continue;

                    var mob = session.Registry.ResolveTrackedMobBySyncIdLocked(move.Index);
                    if (mob == null &&
                        session.Registry.TryRecoverTombstonedSyncIdLocked(move.Index, null, move.X, move.Y, out var moveRecovered) &&
                        moveRecovered != null)
                    {
                        mob = moveRecovered;
                    }
                    if (mob == null)
                    {
                        session.Registry.RecordMissingPacket();
                        session.Registry.LogFocusSyncLifecycleLocked(move.Index, "MOVE_DROP", "resolve_null");
                        continue;
                    }
                    if (!ShouldAcceptHostPositionFrameLocked(move.Index, move.Time, forceWhenUntimed: false))
                        continue;

                    var mergedAnimPayload = move.AnimPayload ?? string.Empty;
                    if (clientMobTargets.TryGetValue(mob, out var previousTarget))
                    {
                        if (string.IsNullOrEmpty(mergedAnimPayload))
                            mergedAnimPayload = previousTarget.AnimPayload;

                        var receivedFrame = session.Registry.GetCurrentFrame(mob);
                        var forcePositionSnap =
                            ShouldForceClientMobPositionSnap(
                                mob,
                                true,
                                previousTarget,
                                receivedFrame,
                                move.X,
                                move.Y,
                                move.AnimPayload);
                        var forceVerticalPositionSnap =
                            (previousTarget.ForceVerticalPositionSnap && !previousTarget.ForcePositionSnap) ||
                            ShouldForceClientMobVerticalPositionSnap(
                                mob,
                                true,
                                previousTarget,
                                move.X,
                                move.Y,
                                move.AnimPayload,
                                move.Dy);

                        _freshMoves.Add(mob);
                        clientMobTargets[mob] = new ClientMobState(
                            move.X,
                            move.Y,
                            NormalizeDir(move.Dir),
                            previousTarget.Life,
                            previousTarget.MaxLife,
                            mergedAnimPayload,
                            previousTarget.StatePayload,
                            move.Time,
                            move.Dx,
                            move.Dy,
                            receivedFrame,
                            forcePositionSnap,
                            forceVerticalPositionSnap);
                    }
                }
            }

            session.Registry.LogRejectedPacketGeneration("hostMoveOnClient", rejectedCount, rejectedGeneration);
            _latestPacketSyncIdsScratch.Clear();
        }

        internal static bool ShouldForceClientMobPositionSnap(
            Mob mob,
            bool hasPreviousTarget,
            ClientMobState previousTarget,
            double receivedFrame,
            double targetX,
            double targetY,
            string? animPayload)
        {
            if (!double.IsFinite(targetX) || !double.IsFinite(targetY))
                return false;

            if (hasPreviousTarget)
            {
                // MOBSTATE and MOBMOVE can arrive in the same update, before fixedUpdate
                // consumes a blink. Carry that pending snap only within this update.
                if (previousTarget.ForcePositionSnap && receivedFrame > 0 &&
                    previousTarget.ReceivedFrame == receivedFrame)
                    return true;

                // An attack can move the local replica several cells ahead. Only a jump
                // between host samples proves an unlabelled teleport in an existing stream.
                if (!IsTeleportLikeAnimPayload(animPayload))
                    return ShouldTreatMobMoveAsTeleport(previousTarget.X, previousTarget.Y,
                        targetX, targetY, null);
            }

            if (!TryGetClientMobSnapSource(
                    mob,
                    hasPreviousTarget,
                    previousTarget,
                    targetX,
                    targetY,
                    out var sourceX,
                    out var sourceY))
            {
                return false;
            }

            return ShouldTreatMobMoveAsTeleport(sourceX, sourceY, targetX, targetY, animPayload);
        }

        private bool ShouldForceClientMobVerticalPositionSnap(
            Mob mob,
            bool hasPreviousTarget,
            ClientMobState previousTarget,
            double targetX,
            double targetY,
            string? animPayload,
            double hostDy)
        {
            // Never vertically relocate a mob on the same packet that created/repaired its mapping.
            // Wait for an established target first so a distant same-type fallback cannot be placed
            // below the wrong floor.
            if (!hasPreviousTarget || !IsTeleportLikeAnimPayload(animPayload))
                return false;

            var hostVelocityYPx = ToPredictionPixelsPerFrame(hostDy);
            if (!double.IsFinite(hostVelocityYPx) ||
                System.Math.Abs(hostVelocityYPx) > ClientTeleportVerticalSnapMaxHostVerticalSpeedPx)
            {
                return false;
            }

            if (!TryGetClientMobSnapSource(
                    mob,
                    hasPreviousTarget,
                    previousTarget,
                    targetX,
                    targetY,
                    out var sourceX,
                    out var sourceY))
            {
                return false;
            }

            // Every confirmed gravity-mob teleport receives the safe-above-floor landing path,
            // including mostly horizontal teleports. Keeping the client's old Y while moving to a
            // different floor profile is what allowed the entity to start inside solid tiles.
            var horizontalDelta = System.Math.Abs(targetX - sourceX);
            var verticalDelta = System.Math.Abs(targetY - sourceY);
            return verticalDelta >= ClientTeleportVerticalSnapMinimumDeltaPx ||
                   horizontalDelta >= ClientTeleportAnimSnapDistancePx;
        }

        private static bool TryGetClientMobSnapSource(
            Mob mob,
            bool hasPreviousTarget,
            ClientMobState previousTarget,
            double targetX,
            double targetY,
            out double sourceX,
            out double sourceY)
        {
            sourceX = 0.0;
            sourceY = 0.0;
            if (mob == null || !double.IsFinite(targetX) || !double.IsFinite(targetY))
                return false;

            if (hasPreviousTarget)
            {
                // Prefer the mob's ACTUAL rendered position as the teleport source. The last
                // target may not have been reached yet (grounded mobs converge over several
                // frames), so measuring from the target under-reports the real visual jump and
                // can miss a blink that happens mid-correction. Fall back to the previous target
                // only when the live position is unreadable.
                double liveX, liveY;
                try
                {
                    liveX = GetWorldX(mob);
                    liveY = GetWorldY(mob);
                }
                catch
                {
                    liveX = double.NaN;
                    liveY = double.NaN;
                }

                if (double.IsFinite(liveX) && double.IsFinite(liveY))
                {
                    // Use whichever source is FARTHER from the target, so neither a lagging
                    // render position nor a stale target can hide a genuine discontinuity.
                    var targetToPrevSq =
                        (previousTarget.X - targetX) * (previousTarget.X - targetX) +
                        (previousTarget.Y - targetY) * (previousTarget.Y - targetY);
                    var targetToLiveSq =
                        (liveX - targetX) * (liveX - targetX) +
                        (liveY - targetY) * (liveY - targetY);

                    if (targetToLiveSq >= targetToPrevSq)
                    {
                        sourceX = liveX;
                        sourceY = liveY;
                    }
                    else
                    {
                        sourceX = previousTarget.X;
                        sourceY = previousTarget.Y;
                    }
                }
                else
                {
                    sourceX = previousTarget.X;
                    sourceY = previousTarget.Y;
                }
            }
            else
            {
                try
                {
                    sourceX = GetWorldX(mob);
                    sourceY = GetWorldY(mob);
                }
                catch
                {
                    return false;
                }
            }

            return double.IsFinite(sourceX) && double.IsFinite(sourceY);
        }

        private static bool ShouldTreatMobMoveAsTeleport(
            double sourceX,
            double sourceY,
            double targetX,
            double targetY,
            string? animPayload)
        {
            if (!double.IsFinite(sourceX) || !double.IsFinite(sourceY) ||
                !double.IsFinite(targetX) || !double.IsFinite(targetY))
            {
                return false;
            }

            var dx = targetX - sourceX;
            var dy = targetY - sourceY;
            var absDx = System.Math.Abs(dx);
            var absDy = System.Math.Abs(dy);
            var distanceSq = dx * dx + dy * dy;

            if (IsTeleportLikeAnimPayload(animPayload))
            {
                return distanceSq >=
                       ClientTeleportAnimSnapDistancePx * ClientTeleportAnimSnapDistancePx;
            }

            // A large vertical delta by itself is usually a normal fall, drop attack, elevator
            // movement, or knock-back. Only classify an unlabelled discontinuity as a teleport when
            // it is strongly horizontal. This keeps gravity/collision vanilla and prevents the
            // client from being placed through a floor by a false teleport snap.
            if (absDx >= ClientTeleportHorizontalSnapDistancePx &&
                absDy <= ClientTeleportUnlabelledMaxVerticalDeltaPx &&
                absDx >= absDy * ClientTeleportHorizontalDominanceRatio)
            {
                return true;
            }

            // Magnitude backstop: an unlabelled jump this large in either axis cannot be ordinary
            // per-frame motion, so treat it as a teleport even without horizontal dominance. This
            // is what catches high-BC blink enemies that warp diagonally or straight up/down and
            // carry no teleport anim token. Flyers get the whole delta; gravity mobs keep their
            // safe-landing path (this only decides that a discontinuity occurred).
            return distanceSq >=
                   ClientTeleportUnlabelledMagnitudeSnapDistancePx * ClientTeleportUnlabelledMagnitudeSnapDistancePx;
        }

        private static bool IsTeleportLikeAnimPayload(string? animPayload)
        {
            if (string.IsNullOrWhiteSpace(animPayload))
                return false;

            return animPayload.IndexOf("teleport", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("warp", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("blink", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool IsJumpLikeAnimPayload(string? animPayload)
        {
            if (string.IsNullOrWhiteSpace(animPayload))
                return false;

            return animPayload.IndexOf("jump", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("leap", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("pounce", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   animPayload.IndexOf("hop", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
