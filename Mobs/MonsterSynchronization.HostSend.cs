using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using dc;
using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool.atk;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.Mobs.Levelinit;
using Hashlink.Virtuals;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization :
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IEventReceiver
    {
        private static bool IsMobOnScreenForSync(Mob mob)
        {
            if (mob == null)
                return false;

            var hasVisibility = TryGetMobVisibilityState(mob, out var isOnScreen, out _, out _);
            if (hasVisibility && isOnScreen)
                return true;

            if (IsHost(LobbySession.NetRef) && TryGetMobSyncId(mob, out var mobSyncId) && mobSyncId >= 0 &&
                IsMobClientVisibleForSync(mobSyncId))
                return true;

            return false;
        }

        /// <summary>
        /// When a mob is off-screen we still must push state for HP changes and death (host → clients).
        /// </summary>
        private static bool IsMobClientVisibleForSync(int mobSyncId)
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
        private static void SetHostClientInterestLocked(int mobSyncId, int userId, bool isInterested)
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

        private static void ClearHostClientInterestLocked()
        {
            foreach (var users in hostClientInterestUsersBySyncId.Values)
                users?.Clear();

            hostClientInterestUsersBySyncId.Clear();
        }

        private static readonly List<int> s_hostInterestPurgeSyncIdsScratch = new();

        /// <summary>
        /// Phase 17: purge every interest entry owned by a single client. Called from the host
        /// disconnect funnel (HandleNetworkDisconnectGhostCleanup) so a disconnected client can
        /// never keep mobs "interested" — stale userIds otherwise held the Phase 16 relevance gate
        /// open and kept the host observing/sending for mobs nobody is looking at, until the next
        /// level reset.
        /// </summary>
        internal static void RemoveHostClientInterestForUser(int userId)
        {
            if (userId <= 0)
                return;

            lock (Sync)
            {
                if (hostClientInterestUsersBySyncId.Count == 0)
                    return;

                s_hostInterestPurgeSyncIdsScratch.Clear();
                foreach (var pair in hostClientInterestUsersBySyncId)
                {
                    var users = pair.Value;
                    if (users == null)
                        continue;
                    users.Remove(userId);
                    if (users.Count == 0)
                        s_hostInterestPurgeSyncIdsScratch.Add(pair.Key);
                }

                if (s_hostInterestPurgeSyncIdsScratch.Count == 0)
                    return;

                for (var i = 0; i < s_hostInterestPurgeSyncIdsScratch.Count; i++)
                {
                    var syncId = s_hostInterestPurgeSyncIdsScratch[i];
                    hostClientInterestUsersBySyncId.Remove(syncId);
                    // Phase 16 invariant: the last interested client left, so drop the observed and
                    // last-sent caches. A later re-interest ForceState then rebuilds a fresh
                    // authoritative payload instead of reusing one built for the old client.
                    hostObservedMobStatesBySyncId.Remove(syncId);
                    hostLastSentMobStatesBySyncId.Remove(syncId);
                }

                s_hostInterestPurgeSyncIdsScratch.Clear();
            }
        }

        private static void TryRecoverClientSyncMobLifeAfterLocalDamage(Mob? mob, int fallbackLife)
        {
            if (mob == null || mob.destroyed)
                return;

            var net = LobbySession.NetRef;
            if (!IsClient(net) || !IsSyncMob(mob))
                return;

            if (BossSyncHelpers.IsBossMob(mob))
            {
                // Client hits are damage intents. Let native onDamage produce local hit feedback,
                // then restore the last host-owned life immediately so client-only threshold and
                // phase transitions cannot start a second boss timeline before the host responds.
                var authoritativeLife = System.Math.Max(1, fallbackLife);
                lock (Sync)
                {
                    if (clientMobTargets.TryGetValue(mob, out var target) && target.Life > 0)
                        authoritativeLife = target.Life;
                }

                try
                {
                    if (!mob.destroyed)
                        mob.life = System.Math.Max(1, authoritativeLife);
                }
                catch
                {
                }
                return;
            }

            try
            {
                if (mob.life <= 0)
                {
                    // Was alive before this damage (fallbackLife > 0) and dead after — keep dead so lethal
                    // hit|0 can be sent and host can apply kill; do not resurrect here.
                    if (fallbackLife > 0)
                        return;

                    mob.life = System.Math.Max(1, fallbackLife);
                }
            }
            catch
            {
            }
        }

        private static void TryApplyHostClientVisibilityInterest(Mob mob)
        {
            if (mob == null)
                return;
            if (!TryGetMobSyncId(mob, out var syncId) || syncId < 0)
                return;

            if (!IsMobClientVisibleForSync(syncId))
                return;

            PromoteMobToSyncVisibleState(mob);
        }

        private static void PromoteMobToSyncVisibleState(Mob mob)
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

        private static bool TryBuildHostMobDeltaSnapshot(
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

            if (!TryGetCurrentLevelIdentityToken(out var identityToken))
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
            var ft = GetCurrentFrame(mob);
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

            lock (Sync)
            {
                hostLastSentMobStatesBySyncId[mobSyncId] = current;
            }

            // Ordinary movement can use the droppable MOBMOVE stream. Teleports/warps must use a
            // reliable MOBSTATE keyframe so one lost realtime packet cannot leave the peer at the
            // pre-teleport position for the rest of the fight.
            if (!forceFullState && hadPrevious && !lifeChanged && !payloadChanged &&
                !teleportDiscontinuity && (positionChanged || animChanged))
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

        private static bool TryGetMobVisibilityState(Mob mob, out bool isOnScreen, out bool isOutOfGame, out double onScreenRecent)
        {
            isOnScreen = false;
            isOutOfGame = true;
            onScreenRecent = 0.0;
            if (mob == null)
                return false;

            try
            {
                isOnScreen = mob.isOnScreen;
                isOutOfGame = mob.isOutOfGame;
                onScreenRecent = mob.onScreenRecent;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static HostMobSyncPriority GetHostMobSyncPriority(Mob? mob)
        {
            if (mob == null)
                return HostMobSyncPriority.Dormant;
            if (BossSyncHelpers.IsBossMob(mob) || HasValidLivingPlayerCombatTarget(mob))
                return HostMobSyncPriority.Active;

            if (TryGetMobSyncId(mob, out var syncId) && syncId >= 0 && IsMobClientVisibleForSync(syncId))
                return HostMobSyncPriority.Active;

            TryGetMobVisibilityState(mob, out var isOnScreen, out var isOutOfGame, out var onScreenRecent);

            if (isOnScreen)
                return HostMobSyncPriority.Active;
            if (onScreenRecent > 0.0 || !isOutOfGame)
                return HostMobSyncPriority.MidRange;

            return HostMobSyncPriority.Dormant;
        }

        private static double GetHostStatePositionEpsilon(HostMobSyncPriority priority) =>
            priority switch
            {
                HostMobSyncPriority.Active => MobStatePositionEpsilon,
                HostMobSyncPriority.MidRange => HostMobStateMidPositionEpsilon,
                _ => HostMobStateDormantPositionEpsilon
            };

        private static string BuildHostMobStatePayload(Mob mob)
        {
            if (mob == null)
                return string.Empty;

            var presencePayload = BuildMobAffectPresencePayload(mob);
            // Phase 2: stamp the stable boss identity (host-only; 0 for non-bosses) so the client can
            // rebind this boss across native phase/proxy rebuilds by identity instead of proximity.
            var bossEntityId = GetOrAssignHostBossEntityId(mob);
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
        private static string AppendEliteMarker(string payload, Mob mob)
        {
            var isElite = false;
            try { isElite = mob.elite; } catch { }
            if (!isElite)
                return payload ?? string.Empty;

            return string.IsNullOrEmpty(payload) ? EliteStateMarker : payload + "." + EliteStateMarker;
        }

        private static bool HasEliteMarker(string? payload)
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
        private static void ApplyHostEliteMarker(Mob mob, string? payload)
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

        private static bool IsApproximatelyEqual(double a, double b, double epsilon)
        {
            return System.Math.Abs(a - b) <= epsilon;
        }

        private static string BuildMobAffectPresencePayload(Mob mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                var affects = mob.getAllAffects();
                if (affects == null || affects.length <= 0)
                    return string.Empty;

                StringBuilder? builder = null;
                for (int i = 0; i < affects.length; i++)
                {
                    if (TryGetDynLength(affects.getDyn(i)) <= 0)
                        continue;

                    builder ??= new StringBuilder(affects.length * 3);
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

        private static string EncodeStatePayloadForWire(string? payload)
        {
            var safePayload = payload ?? string.Empty;
            return safePayload.Length == 0 ? ExplicitEmptyStatePayloadMarker : safePayload;
        }

        private static bool TryDecodeStatePayloadFromWire(string? wirePayload, out string payload)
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

        private static string ExtractAffectPresenceSignature(string? payload)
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

        private void Hook_Mob_contactAttack(Hook_Mob.orig_contactAttack orig, Mob self, Entity pow)
        {
            var net = LobbySession.NetRef;
            if (IsHost(net) && IsInvalidPlayerTargetEntity(pow))
                return;

            orig(self, pow);

            try
            {
                if (!IsHost(net) || !IsPreservablePlayerCombatTargetForMob(self, pow))
                    return;

                if (ShouldSendHostContactPacket(self, pow))
                    TrySendHostMobAttack(self, ContactAttackPacketSkillId, false, null, pow);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("Mob.contactAttack", ex);
            }
        }

        private void Hook_Mob_onTouch(Hook_Mob.orig_onTouch orig, Mob self, Entity atk)
        {
            var net = LobbySession.NetRef;
            if (IsHost(net) && IsInvalidPlayerTargetEntity(atk))
                return;

            orig(self, atk);

            try
            {
                if (!IsHost(net) || !IsSyncMob(self) || !IsPreservablePlayerCombatTargetForMob(self, atk))
                    return;

                EnsureMobTracked(self);
                if (ShouldSendHostContactPacket(self, atk))
                    TrySendHostMobAttack(self, ContactAttackPacketSkillId, false, null, atk);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("Mob.onTouch", ex);
            }
        }

        /// <summary>
        /// Shared entry for the enemy-skill hooks: resolves the owning mob and whether a client
        /// must refuse the skill. Contained, because these hooks fire from inside every enemy and
        /// boss attack and a throw here would unwind into the skill that is executing.
        /// </summary>
        private static bool ShouldBlockSkillHook(Entity? owner, string site, out NetNode? net, out Mob? ownerMob)
        {
            net = null;
            ownerMob = null;
            try
            {
                net = LobbySession.NetRef;
                ownerMob = owner as Mob;
                return ShouldBlockAutonomousClientBossSkill(net, ownerMob);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report(site + ".before", ex);
                return false;
            }
        }

        private void Hook_OldMobSkill_execute(Hook_OldMobSkill.orig_execute orig, OldMobSkill self, double? a)
        {
            if (ShouldBlockSkillHook(self?.owner, "OldMobSkill.execute", out var net, out var ownerMob))
                return;

            // A replayed skill finishes its charge in native code a few frames after the replay,
            // and some skill bodies read the owner's target without a null check (Dracula's
            // beast form: headLaser crashed the joiner's game with "Null access"). A client
            // replica's target can be gone by then, so give it the local hero, which is what
            // vanilla would be aiming at.
            if (ownerMob != null && IsClient(net))
            {
                try
                {
                    var target = ownerMob.aTarget;
                    if ((target == null || target.destroyed) && ModEntry.me != null && !ModEntry.me.destroyed)
                        ownerMob.aTarget = ModEntry.me;
                }
                catch
                {
                }
            }

            try
            {
                orig(self, a);
            }
            catch (Exception ex)
            {
                // An exception escaping a hook ends the game. Losing one attack is the better outcome.
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("OldMobSkill.execute.orig", ex);
                return;
            }

            try
            {
                var skillId = self?.id?.ToString() ?? string.Empty;

                if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                    return;

                if (IsClient(net))
                {
                    RegisterClientQueuedOldSkillMarker(ownerMob, skillId);
                    return;
                }

                if (!IsHost(net))
                    return;

                TrySendHostMobAttack(ownerMob, OldSkillChargeCompletePacketPrefix + skillId, false, null);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("OldMobSkill.execute.after", ex);
            }
        }

        private bool Hook_OldSkill_prepare(Hook_OldSkill.orig_prepare orig, OldSkill self, int? data)
        {
            if (ShouldBlockSkillHook(self?.owner, "OldSkill.prepare", out var net, out var ownerMob))
                return false;

            var prepared = false;
            try
            {
                prepared = orig(self, data);
            }
            catch
            {
                return false;
            }

            if (!prepared || self is OldMobSkill)
                return prepared;

            try
            {
                if (!IsHost(net))
                    return true;

                var skillId = self?.id?.ToString() ?? string.Empty;
                if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                    return true;

                Entity? explicitTarget = null;
                try { explicitTarget = ownerMob.aTarget; } catch { }
                TrySendHostMobAttack(ownerMob, OldSkillPreparePacketPrefix + skillId, false, data, explicitTarget);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("OldSkill.prepare.after", ex);
            }

            return true;
        }

        private void Hook_OldSkill_execute(Hook_OldSkill.orig_execute orig, OldSkill self, double? ratio)
        {
            if (ShouldBlockSkillHook(self?.owner, "OldSkill.execute", out var net, out var ownerMob))
                return;

            orig(self, ratio);

            try
            {
                if (self is OldMobSkill)
                    return;

                var skillId = self?.id?.ToString() ?? string.Empty;

                if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                    return;

                if (IsClient(net))
                {
                    RegisterClientQueuedOldSkillMarker(ownerMob, skillId);
                    return;
                }

                if (!IsHost(net))
                    return;

                TrySendHostMobAttack(ownerMob, OldSkillExecutePacketPrefix + skillId, false, null);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("OldSkill.execute.after", ex);
            }
        }

        private bool Hook_OldMobSkill_prepareOnOwnerTarget(Hook_OldMobSkill.orig_prepareOnOwnerTarget orig, OldMobSkill self, bool? data, int? e)
        {
            if (ShouldBlockSkillHook(self?.owner, "OldMobSkill.prepareOnOwnerTarget", out var net, out var ownerMob))
                return false;

            var prepared = false;
            try
            {
                prepared = orig(self, data, e);
            }
            catch
            {
                return false;
            }

            if (!prepared)
                return false;

            try
            {
                if (!IsHost(net))
                    return true;

                var skillId = self?.id?.ToString() ?? string.Empty;
                if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                    return true;

                Entity? explicitTarget = null;
                try { explicitTarget = ownerMob.aTarget; } catch { }
                TrySendHostMobAttack(ownerMob, OldSkillPreparePacketPrefix + skillId, false, e, explicitTarget);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("OldMobSkill.prepareOnOwnerTarget.after", ex);
            }

            return true;
        }

        private void Hook_Mob_queueAttack(Hook_Mob.orig_queueAttack orig, Mob self, OldMobSkill a, bool requiresTargetInArea, int? data)
        {
            NetNode? net = null;
            var refuse = false;
            try
            {
                net = LobbySession.NetRef;
                refuse = IsClient(net) &&
                         IsSyncMob(self) &&
                         !IsClientNetworkQueuedAttackAllowed(self) &&
                         !IsClientLocalAuthority(self);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("Mob.queueAttack.before", ex);
            }

            if (refuse)
                return;

            orig(self, a, requiresTargetInArea, data);

            try
            {
                if (self == null || a == null)
                    return;

                if (!IsHost(net))
                    return;

                var skillId = a.id?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(skillId))
                    return;

                EnsureMobTracked(self);
                TrySendHostMobAttack(self, skillId, requiresTargetInArea, data);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("Mob.queueAttack.after", ex);
            }
        }

        private static bool IsClientNetworkQueuedAttackAllowed(Mob? mob)
        {
            if (mob == null)
                return false;

            return clientNetworkQueuedAttackDepth > 0 &&
                   clientNetworkQueuedAttackMob != null &&
                   ReferenceEquals(clientNetworkQueuedAttackMob, mob);
        }

        private static void WithClientNetworkQueuedAttackContext(Mob mob, Action action)
        {
            if (mob == null || action == null)
                return;

            var previousMob = clientNetworkQueuedAttackMob;
            clientNetworkQueuedAttackMob = mob;
            clientNetworkQueuedAttackDepth++;
            try
            {
                action();
            }
            finally
            {
                clientNetworkQueuedAttackDepth--;
                clientNetworkQueuedAttackMob = previousMob;
            }
        }

        private static bool IsClientNetworkAttackReplayAllowed(Mob? mob)
        {
            if (mob == null)
                return false;

            return clientNetworkAttackReplayDepth > 0 &&
                   clientNetworkAttackReplayMob != null &&
                   ReferenceEquals(clientNetworkAttackReplayMob, mob);
        }

        private static void WithClientNetworkAttackReplayContext(Mob mob, Action action)
        {
            if (mob == null || action == null)
                return;

            var previousMob = clientNetworkAttackReplayMob;
            clientNetworkAttackReplayMob = mob;
            clientNetworkAttackReplayDepth++;
            try
            {
                action();
            }
            finally
            {
                clientNetworkAttackReplayDepth--;
                clientNetworkAttackReplayMob = previousMob;
            }
        }

        private static bool ShouldBlockAutonomousClientBossSkill(NetNode? net, Mob? ownerMob)
        {
            if (!IsClient(net) || ownerMob == null || !IsSyncMob(ownerMob) ||
                !BossSyncHelpers.IsBossMob(ownerMob))
            {
                return false;
            }

            // Network replay opens the attack directly.  A host-cued presentation lease then lets
            // delayed vanilla callbacks, projectiles, phase scripts and landing cleanup finish on
            // the client.  Outside either context the replica stays locked and cannot choose a new
            // boss attack independently.
            return !IsClientNetworkAttackReplayAllowed(ownerMob) &&
                   !IsClientBossSkillCallbackLeaseActive(ownerMob);
        }

        private void Hook_MobSkill_execute(Hook_MobSkill.orig_execute orig, MobSkill self, double? ratio)
        {
            if (ShouldBlockSkillHook(self?.owner, "MobSkill.execute", out var net, out var ownerMob))
                return;

            orig(self, ratio);

            try
            {
                if (!IsHost(net))
                    return;

                var skillId = self?.id?.ToString() ?? string.Empty;

                if (ownerMob != null && !string.IsNullOrWhiteSpace(skillId))
                    TrySendHostMobAttack(ownerMob, NewSkillExecutePacketPrefix + skillId, false, null);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("MobSkill.execute.after", ex);
            }
        }

    }
}
