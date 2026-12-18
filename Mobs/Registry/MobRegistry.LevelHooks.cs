using dc;
using dc.en;
using dc.pr;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.Tools;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobRegistry
    {
        internal void Hook_Level_entitiesPostCreate(Hook_Level.orig_entitiesPostCreate orig, Level self)
        {
            try
            {
                TraceEntitiesPostCreateEntered(self);
            }
            catch (Exception ex)
            {
                HookGuard.Report("Level.entitiesPostCreate.before", ex);
            }

            orig(self);

            try
            {
                if (TryIgnoreCommittedIdentityEntitiesPostCreate(self))
                    return;

                // Level disposal already clears the previous level's queues, and every mob packet
                // is fenced by the committed level-generation token. Clearing here used to discard
                // the first valid bootstrap chunks that arrived while a client was finishing level
                // load.
                RebuildMobArray(self);

                // Native entitiesPostCreate rewrites mob HP (difficulty, affixes, etc.) which
                // overwrites the multiplier we applied in registerEntity. Re-apply it now that the
                // mob is fully set up.
                ApplyHpMultiplierToTrackedMobs();
            }
            catch (Exception ex)
            {
                HookGuard.Report("Level.entitiesPostCreate.after", ex);
            }
        }

        private void TraceEntitiesPostCreateEntered(Level self)
        {
            var levelId = GetLevelTraceIdSafe(self);
            var levelKey = GetLevelRuntimeKey(self);
            var entityCount = GetEntityCountSafe(self);
            var net = LobbySession.NetRef;
            var role = MobSyncNetRoleForTrace(net);
            var trackedBefore = 0;
            var currentLevelKey = string.Empty;
            var currentIdentityToken = 0;
            var identityReady = false;
            var lastResetReason = string.Empty;
            var shouldSuppressEnteredLog = false;
            lock (Sync)
            {
                trackedBefore = trackedMobs.Count;
                currentLevelKey = GetLevelRuntimeKey(currentLevel);
                currentIdentityToken = _levelIdentityToken;
                identityReady = _levelIdentityReady;
                lastResetReason = _lastResetReason;
                shouldSuppressEnteredLog = ShouldIgnoreCommittedIdentityEntitiesPostCreateLocked(
                    self,
                    ComputeLevelIdentityToken(self));
            }

            if (!shouldSuppressEnteredLog)
            {
                MobSyncTrace.LogEntitiesPostCreateHookEntered(
                    role,
                    levelId,
                    levelKey,
                    entityCount,
                    trackedBefore,
                    currentLevelKey,
                    identityReady,
                    currentIdentityToken,
                    lastResetReason);
            }
        }

        internal void Hook_Level_registerEntity(Hook_Level.orig_registerEntity orig, Level self, Entity clid)
        {
            orig(self, clid);

            try
            {
                TrackRegisteredEntity(self, clid);
            }
            catch (Exception ex)
            {
                HookGuard.Report("Level.registerEntity", ex);
            }
        }

        private void TrackRegisteredEntity(Level self, Entity clid)
        {
            ModEntry.Instance?.NoticeSkill(clid);
            // Do not write an empty groupName into every vanilla entity. The current game build
            // can legitimately register sprites before their animation group is assigned. Only
            // validate the multiplayer-created KingSkin, and repair it through the animation API.
            if (clid is DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing registeredKing)
                ModEntry.EnsureGhostKingRenderSafe(registeredKing, "Level.registerEntity", detachForTransition: false);

            if (clid is not Mob mob)
                return;

            if (!IsSyncMob(mob))
                return;

            // Scale HP for later-spawned mobs (entitiesPostCreate already ran, won't run again).
            BossHpScaling.ScaleForMultiplayer(mob);

            var registerSyncId = -1;
            var registerLocalIndex = -1;
            var shouldQueueInitialSync = false;
            var registerDeferred = false;

            lock (Sync)
            {
                if (!IsLevelIdentityReadyLocked(self))
                {
                    registerDeferred = true;
                }
                else
                {
                    if (FindTrackedMobIndexLocked(mob) >= 0)
                        return;

                    if (!TryGetMobSyncId(mob, out registerSyncId))
                    {
                        // A client never mints ids, but the mob must still be findable when the
                        // host registers its copy - otherwise that registration builds a duplicate.
                        if (IsClient(LobbySession.NetRef))
                            TrackUnboundClientMobLocked(mob);
                        return;
                    }

                    registerLocalIndex = AddTrackedMobLocked(mob);
                    shouldQueueInitialSync = registerLocalIndex >= 0;
                }
            }

            if (registerDeferred)
            {
                MobSyncTrace.LogDeferredMobRegistration(
                    LobbySession.NetRef?.IsHost == true ? "host" : (LobbySession.NetRef?.IsAlive == true ? "client" : "none"),
                    GetLevelTraceIdSafe(self),
                    BuildMobStateTypeSignature(mob));
                return;
            }

            var regNet = LobbySession.NetRef;
            var regRole = regNet == null || !regNet.IsAlive ? "none" : (regNet.IsHost ? "host" : "client");
            if (registerLocalIndex >= 0)
                MobSyncTrace.LogRegisterTracked(regRole, registerSyncId, registerLocalIndex, BuildMobStateTypeSignature(mob));

            if (shouldQueueInitialSync)
            {
                MobSyncTrace.LogMobSpawnRegistered(regRole, registerSyncId, BuildMobStateTypeSignature(mob));
                session.Replication.QueueInitialMobSync(mob);
            }
        }

        internal void Hook_Level_unregisterEntity(Hook_Level.orig_unregisterEntity orig, Level self, Entity clid)
        {
            try
            {
                if (clid is Mob mob)
                {
                    lock (Sync)
                    {
                        if (ShouldRetainMobSyncIdOnTemporaryUnregisterLocked(self, mob))
                        {
                            if (MobToId.TryGetValue(mob, out var retainedSyncId))
                                LogFocusSyncLifecycleLocked(retainedSyncId, "UNREGISTER_RETAINED", "temporary_unregister");
                            DetachTrackedMobForTemporaryUnregisterLocked(mob);
                        }
                        else
                        {
                            // The full removal path wipes MobToId/IdToMob. Capture the sync id and,
                            // when the removal is NOT a host-confirmed death, remember it as a
                            // dormant client tombstone so a later host state/hit can still recreate
                            // the replica.
                            if (!MobToId.ContainsKey(mob))
                                LogFocusUnregisterWithoutMappingLocked(mob);
                            RemoveTrackedMobLocked(mob, "unregister_entity");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                HookGuard.Report("Level.unregisterEntity", ex);
            }

            orig(self, clid);
        }

        internal void Hook_Level_onDispose(Hook_Level.orig_onDispose orig, Level self)
        {
            // Only the level the registry was built for may tear the registry down. Disposing any
            // other level (a finished sub-level, a stale level object released late) used to wipe
            // the live level's tracking as well, and nothing rebuilds it until the next level load
            // - every enemy silently stopped synchronizing for the rest of the biome.
            var ownsRegistry = true;
            try
            {
                var trackedBeforeReset = 0;
                var levelId = string.Empty;
                lock (Sync)
                {
                    ownsRegistry = currentLevel == null ||
                                   ReferenceEquals(currentLevel, self) ||
                                   DoesLevelMatchCurrentIdentityLocked(self);
                    if (ownsRegistry)
                    {
                        trackedBeforeReset = trackedMobs.Count;
                        levelId = GetLevelTraceIdSafe(self);
                        ResetMobTrackingLocked("level_dispose_before_orig");
                    }
                }

                if (ownsRegistry)
                {
                    try { LobbySession.NetRef?.ClearMobSyncQueues(); } catch { }
                    MobSyncTrace.LogLevelReset("dispose", levelId, trackedBeforeReset);
                }

                // Homunculus.dispose writes hero.controller.manualLock with no null check. Heal and
                // pre-dispose Homunculi before the native Level.onDispose → runEntitiesGC path.
                try { ModEntry.PrepareLevelProcessTeardown(self, "level_dispose_before"); } catch { }
            }
            catch (Exception ex)
            {
                HookGuard.Report("Level.onDispose.before", ex);
            }

            orig(self);

            if (!ownsRegistry)
                return;

            try
            {
                lock (Sync)
                {
                    ResetMobTrackingLocked("level_dispose_after_orig");
                }
            }
            catch (Exception ex)
            {
                HookGuard.Report("Level.onDispose.after", ex);
            }
        }

        private void ApplyHpMultiplierToTrackedMobs()        {
            if (!MultiplayerSettingsStorage.EnableMobsSync)
                return;

            try
            {
                List<Mob> snapshot;
                lock (Sync)
                {
                    if (trackedMobs.Count == 0)
                        return;
                    snapshot = new List<Mob>(trackedMobs);
                }

                for (var i = 0; i < snapshot.Count; i++)
                {
                    try
                    {
                        BossHpScaling.ScaleForMultiplayer(snapshot[i]);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }
    }
}
