using System.Globalization;
using System.Text;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobReplication
    {
        private bool IsMobOnScreenForSync(Mob mob)
        {
            if (mob == null)
                return false;

            var hasVisibility = TryGetMobVisibilityState(mob, out var isOnScreen, out _, out _);
            if (hasVisibility && isOnScreen)
                return true;

            if (IsHost(LobbySession.NetRef) && session.Registry.TryGetMobSyncId(mob, out var mobSyncId) && mobSyncId >= 0 &&
                IsMobClientVisibleForSync(mobSyncId))
                return true;

            return false;
        }

        /// <summary>
        /// When a mob is off-screen we still must push state for HP changes and death (host → clients).
        /// </summary>
        internal bool IsMobClientVisibleForSync(int mobSyncId)
        {
            if (mobSyncId < 0)
                return false;

            lock (Sync)
            {
                return hostClientInterestUsersBySyncId.TryGetValue(mobSyncId, out var users) &&
                       users != null &&
                       users.Count > 0;
            }
        }

        /// <summary>
        /// Client → host affect payloads must still send when HP/death matters while off-screen.
        /// </summary>
        private void SetHostClientInterestLocked(int mobSyncId, int userId, bool isInterested)
        {
            if (mobSyncId < 0 || userId <= 0)
                return;

            if (!isInterested)
            {
                if (!hostClientInterestUsersBySyncId.TryGetValue(mobSyncId, out var existing))
                    return;

                existing.Remove(userId);
                if (existing.Count <= 0)
                {
                    hostClientInterestUsersBySyncId.Remove(mobSyncId);

                    // Phase 16: the last interested client just left this mob, so it is now eligible
                    // for the relevance-before-observation fast-path skip. Drop the observed and
                    // last-sent caches carried over from the old interest window: their payload
                    // strings were built against a possibly-changed mob and would be reused as-is by
                    // TryBuildHostMobDeltaSnapshot on a later re-interest ForceState, which would
                    // send stale type/state/animation data. Removing them forces the next
                    // observation (or ForceState build) to reconstruct a fresh authoritative payload.
                    hostObservedMobStatesBySyncId.Remove(mobSyncId);
                    hostLastSentMobStatesBySyncId.Remove(mobSyncId);
                }
                return;
            }

            if (!hostClientInterestUsersBySyncId.TryGetValue(mobSyncId, out var users) || users == null)
            {
                users = new HashSet<int>();
                hostClientInterestUsersBySyncId[mobSyncId] = users;
            }

            users.Add(userId);
        }

        private void ClearHostClientInterestLocked()
        {
            foreach (var users in hostClientInterestUsersBySyncId.Values)
                users?.Clear();

            hostClientInterestUsersBySyncId.Clear();
        }

        private readonly List<int> _hostInterestPurgeSyncIdsScratch = new();

        /// <summary>
        /// Phase 17: purge every interest entry owned by a single client. Called from the host
        /// disconnect funnel (HandleNetworkDisconnectGhostCleanup) so a disconnected client can
        /// never keep mobs "interested" — stale userIds otherwise held the Phase 16 relevance gate
        /// open and kept the host observing/sending for mobs nobody is looking at, until the next
        /// level reset.
        /// </summary>
        internal void RemoveHostClientInterestForUser(int userId)
        {
            if (userId <= 0)
                return;

            lock (Sync)
            {
                if (hostClientInterestUsersBySyncId.Count == 0)
                    return;

                _hostInterestPurgeSyncIdsScratch.Clear();
                foreach (var pair in hostClientInterestUsersBySyncId)
                {
                    var users = pair.Value;
                    if (users == null)
                        continue;
                    users.Remove(userId);
                    if (users.Count == 0)
                        _hostInterestPurgeSyncIdsScratch.Add(pair.Key);
                }

                if (_hostInterestPurgeSyncIdsScratch.Count == 0)
                    return;

                for (var i = 0; i < _hostInterestPurgeSyncIdsScratch.Count; i++)
                {
                    var syncId = _hostInterestPurgeSyncIdsScratch[i];
                    hostClientInterestUsersBySyncId.Remove(syncId);
                    // Phase 16 invariant: the last interested client left, so drop the observed and
                    // last-sent caches. A later re-interest ForceState then rebuilds a fresh
                    // authoritative payload instead of reusing one built for the old client.
                    hostObservedMobStatesBySyncId.Remove(syncId);
                    hostLastSentMobStatesBySyncId.Remove(syncId);
                }

                _hostInterestPurgeSyncIdsScratch.Clear();
            }
        }

        internal void TryApplyHostClientVisibilityInterest(Mob mob)
        {
            if (mob == null)
                return;
            if (!session.Registry.TryGetMobSyncId(mob, out var syncId) || syncId < 0)
                return;

            if (!IsMobClientVisibleForSync(syncId))
                return;

            PromoteMobToSyncVisibleState(mob);
        }

        internal void PromoteMobToSyncVisibleState(Mob mob)
        {
            if (mob == null)
                return;

            try
            {
                var wasOutOfGame = mob.isOutOfGame;
                mob.isOnScreen = true;
                if (mob.onScreenRecent < 1.0)
                    mob.onScreenRecent = 1.0;
                mob.isOutOfGame = false;
                mob.lastOutOfGame = false;
                if (wasOutOfGame)
                    mob.onOutOfGameChange();
            }
            catch
            {
            }
        }

        private bool TryBuildHostMobDeltaSnapshot(
            Mob mob,
            int mobSyncId,
            bool forceFullState,
            out bool sendStateSnapshot,
            out NetNode.MobStateSnapshot stateSnapshot,
            out NetNode.MobMoveSnapshot moveSnapshot,
            HostMobSyncPriority? priorityHint = null,
            string? prebuiltAnimPayload = null)
        {
            sendStateSnapshot = true;
            stateSnapshot = default;
            moveSnapshot = default;
            if (mob == null)
                return false;

            if (!session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                return false;

            var x = GetWorldX(mob);
            var y = GetWorldY(mob);
            var dir = NormalizeDir(mob.dir);
            var life = mob.life;
            var maxLife = mob.maxLife;
            var animPayload = string.Empty;
            var mobType = string.Empty;
            var statePayload = string.Empty;
            HostMobObservedState observed = default;
            var hasObserved = false;
            var payloadDirty = false;
            HostMobSentState previous;
            var hadPrevious = false;
            var ft = session.Registry.GetCurrentFrame(mob);
            double dx = 0.0, dy = 0.0;
            try { dx = mob.dx + mob.bdx; dy = mob.dy + mob.bdy; } catch { }

            lock (Sync)
            {
                hasObserved = hostObservedMobStatesBySyncId.TryGetValue(mobSyncId, out observed);
                payloadDirty = hostStatePayloadDirtySyncIds.Contains(mobSyncId);
                hadPrevious = hostLastSentMobStatesBySyncId.TryGetValue(mobSyncId, out previous);
            }

            if (hasObserved && !payloadDirty)
            {
                animPayload = prebuiltAnimPayload ?? observed.AnimPayload;
                mobType = observed.MobType;
                statePayload = observed.StatePayload;
            }
            else
            {
                animPayload = prebuiltAnimPayload ?? BuildAnimPayload(mob);
                mobType = BuildMobStateTypeSignature(mob);
                statePayload = BuildHostMobStatePayload(mob);
            }

            var current = new HostMobSentState(x, y, dir, life, maxLife, animPayload, mobType, statePayload);
            var resolvedPriority = priorityHint ?? GetHostMobSyncPriority(mob);
            var positionEpsilon = GetHostStatePositionEpsilon(resolvedPriority);
            var lifeChanged = !hadPrevious || previous.Life != life || previous.MaxLife != maxLife;
            var payloadChanged = !hadPrevious ||
                                 !string.Equals(previous.Type, mobType, StringComparison.Ordinal) ||
                                 !string.Equals(previous.StatePayload, statePayload, StringComparison.Ordinal);
            var animChanged = !hadPrevious ||
                              !string.Equals(previous.AnimPayload, animPayload, StringComparison.Ordinal);
            var positionChanged = !hadPrevious ||
                                  !IsApproximatelyEqual(previous.X, x, positionEpsilon) ||
                                  !IsApproximatelyEqual(previous.Y, y, positionEpsilon) ||
                                  previous.Dir != dir;
            var teleportDiscontinuity = hadPrevious &&
                                        ShouldTreatMobMoveAsTeleport(
                                            previous.X,
                                            previous.Y,
                                            x,
                                            y,
                                            animPayload);

            if (!forceFullState && hadPrevious && !lifeChanged && !payloadChanged && !animChanged && !positionChanged)
            {
                return false;
            }

            // A throttled last step must still differ from the last SENT position
            // when it is retried, even if the mob stopped in the meantime.
            var movementOnly = !forceFullState && hadPrevious && !lifeChanged && !payloadChanged &&
                               !teleportDiscontinuity && (positionChanged || animChanged);
            if (movementOnly && (!animChanged || string.IsNullOrEmpty(animPayload)) &&
                !IsHostMobMoveDue(mob, mobSyncId))
            {
                lock (Sync) EnqueueHostMobDirtyLocked(mobSyncId, HostMobDirtyFlags.Move);
                return false;
            }

            lock (Sync)
            {
                hostLastSentMobStatesBySyncId[mobSyncId] = current;
            }

            // Ordinary movement can use the droppable MOBMOVE stream. Teleports/warps must use a
            // reliable MOBSTATE keyframe so one lost realtime packet cannot leave the peer at the
            // pre-teleport position for the rest of the fight.
            if (movementOnly)
            {
                sendStateSnapshot = false;
                moveSnapshot = new NetNode.MobMoveSnapshot(
                    mobSyncId,
                    x,
                    y,
                    dir,
                    animChanged ? animPayload : string.Empty,
                    identityToken,
                    ft,
                    dx,
                    dy);
                return true;
            }

            // A teleport keyframe includes full identity/animation/state metadata. If the client
            // lost the sync-id binding at the same moment, the reliable packet can repair it instead
            // of arriving as an untyped position that cannot be matched safely.
            var sendFullMetadata = forceFullState || teleportDiscontinuity;
            var snapshotAnimPayload = sendFullMetadata
                ? animPayload
                : hadPrevious && !animChanged ? string.Empty : animPayload;
            var snapshotMobType = sendFullMetadata
                ? mobType
                : hadPrevious &&
                                  string.Equals(previous.Type, mobType, StringComparison.Ordinal)
                ? string.Empty
                : mobType;
            var snapshotStatePayload = sendFullMetadata
                ? EncodeStatePayloadForWire(statePayload)
                : hadPrevious &&
                                       string.Equals(previous.StatePayload, statePayload, StringComparison.Ordinal)
                ? string.Empty
                : EncodeStatePayloadForWire(statePayload);

            stateSnapshot = new NetNode.MobStateSnapshot(
                mobSyncId,
                x,
                y,
                dir,
                life,
                maxLife,
                snapshotAnimPayload,
                snapshotMobType,
                snapshotStatePayload,
                identityToken,
                ft,
                dx,
                dy);
            return true;
        }

        private HostMobSyncPriority GetHostMobSyncPriority(Mob? mob)
        {
            if (mob == null)
                return HostMobSyncPriority.Dormant;
            if (BossSyncHelpers.IsBossMob(mob) || session.Ai.HasValidLivingPlayerCombatTarget(mob))
                return HostMobSyncPriority.Active;

            if (session.Registry.TryGetMobSyncId(mob, out var syncId) && syncId >= 0 && IsMobClientVisibleForSync(syncId))
                return HostMobSyncPriority.Active;

            TryGetMobVisibilityState(mob, out var isOnScreen, out var isOutOfGame, out var onScreenRecent);

            if (isOnScreen)
                return HostMobSyncPriority.Active;
            if (onScreenRecent > 0.0 || !isOutOfGame)
                return HostMobSyncPriority.MidRange;

            return HostMobSyncPriority.Dormant;
        }

        private double GetHostStatePositionEpsilon(HostMobSyncPriority priority) =>
            priority switch
            {
                HostMobSyncPriority.Active => MobStatePositionEpsilon,
                HostMobSyncPriority.MidRange => HostMobStateMidPositionEpsilon,
                _ => HostMobStateDormantPositionEpsilon
            };

        internal string BuildHostMobStatePayload(Mob mob)
        {
            if (mob == null)
                return string.Empty;

            var presencePayload = BuildMobAffectPresencePayload(mob);
            if (!BossSyncHelpers.IsBossMob(mob))
            {
                // A replica can pick the local hero between attack packets.
                // Explicit zero clears stale commitments after disengagement.
                var player = session.Ai.GetHostTargetUserIdForBossState(mob);
                var marker = "pt:" + player.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return AppendEliteMarker(string.IsNullOrEmpty(presencePayload)
                    ? marker : presencePayload + "." + marker, mob);
            }
            // Phase 2: stamp the stable boss identity (host-only; 0 for non-bosses) so the client can
            // rebind this boss across native phase/proxy rebuilds by identity instead of proximity.
            var bossEntityId = session.Registry.GetOrAssignHostBossEntityId(mob);
            return AppendEliteMarker(BossStateSync.AppendBossState(presencePayload, mob, bossEntityId), mob);
        }

        /// <summary>
        /// State token telling the client this enemy is an elite. Non-numeric, so the affect parser
        /// (which only reads integer ids) ignores it.
        /// </summary>
        private const string EliteStateMarker = "el:1";

        /// <summary>
        /// Elite status never crossed the wire: it only matched when both games happened to promote
        /// the same mob. An elite the host creates at runtime (an elite shrine, a wandering-elite
        /// roll, a Pokebomb conversion) arrived on the client as an ordinary enemy of that type -
        /// no aura, no elite skills to replay, the wrong health bar.
        /// </summary>
        private string AppendEliteMarker(string payload, Mob mob)
        {
            var isElite = false;
            try { isElite = mob.elite; } catch { }
            if (!isElite)
                return payload ?? string.Empty;

            return string.IsNullOrEmpty(payload) ? EliteStateMarker : payload + "." + EliteStateMarker;
        }

        private bool HasEliteMarker(string? payload)
        {
            if (string.IsNullOrEmpty(payload))
                return false;

            var index = payload.IndexOf(EliteStateMarker, StringComparison.Ordinal);
            while (index >= 0)
            {
                var end = index + EliteStateMarker.Length;
                var startsToken = index == 0 || payload[index - 1] == '.';
                var endsToken = end == payload.Length || payload[end] == '.';
                if (startsToken && endsToken)
                    return true;

                index = payload.IndexOf(EliteStateMarker, end, StringComparison.Ordinal);
            }

            return false;
        }

        /// <summary>Client: promote the local replica when the host says this enemy is an elite.</summary>
        private void ApplyHostEliteMarker(Mob mob, string? payload)
        {
            if (mob == null || !HasEliteMarker(payload))
                return;

            try
            {
                if (mob.destroyed || mob.elite)
                    return;

                // Same call vanilla makes when it promotes a mob; life is overwritten by the host's
                // next state, and the replica's brain stays locked so it cannot act on its own.
                mob.setElite(false);
                Log.Information(
                    "[MobSync] promoted client replica to elite type={Type}",
                    BuildMobStateTypeSignature(mob));
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("MobSync.ApplyHostEliteMarker", ex);
            }
        }

        private string BuildMobAffectPresencePayload(Mob mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                var affects = mob.getAllAffects();
                var count = affects?.length ?? 0;
                if (affects == null || count <= 0)
                    return string.Empty;

                // ArrayObj.getDyn crosses into the VM once for every possible affect,
                // including empty buckets. The backing array has the same logical indices.
                var buckets = new MobAffectBuckets(affects);
                StringBuilder? builder = null;
                for (int i = 0; i < count; i++)
                {
                    if (buckets.LengthAt(i) <= 0)
                        continue;

                    builder ??= new StringBuilder(count * 3);
                    if (builder.Length > 0)
                        builder.Append('.');

                    builder.Append(i.ToString(CultureInfo.InvariantCulture));
                }

                return builder?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        internal string EncodeStatePayloadForWire(string? payload)
        {
            var safePayload = payload ?? string.Empty;
            return safePayload.Length == 0 ? ExplicitEmptyStatePayloadMarker : safePayload;
        }

        private bool TryDecodeStatePayloadFromWire(string? wirePayload, out string payload)
        {
            var safePayload = wirePayload ?? string.Empty;
            if (safePayload.Length == 0)
            {
                payload = string.Empty;
                return false;
            }

            if (string.Equals(safePayload, ExplicitEmptyStatePayloadMarker, StringComparison.Ordinal))
            {
                payload = string.Empty;
                return true;
            }

            payload = safePayload;
            return true;
        }

        private string ExtractAffectPresenceSignature(string? payload)
        {
            var parsed = ParseAffectStatePayload(payload);
            if (parsed.Count == 0)
                return string.Empty;

            var ids = new List<int>(parsed.Count);
            foreach (var affectId in parsed)
                ids.Add(affectId);
            ids.Sort();
            return string.Join(".", ids);
        }
    }
}
