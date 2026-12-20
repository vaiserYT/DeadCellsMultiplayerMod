using dc;
using dc.en;
using dc.pr;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.Tools;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization : IOnAdvancedModuleInitializing, IOnFrameUpdate, IEventReceiver
    {
        // All DCCM callbacks and network entry points share one live game session.
        private static readonly MobSyncSession session = new();
        private static object Sync => session.Sync;

        private readonly ModEntry modEntry;
        private static bool s_eventReceiverInstalled;
        private static bool s_hooksInstalled;
        private static long s_lastFrameRecoveryLogTicks;

        /// <summary>Phase 20.1 temporary focus id for the original Rampager regression. Remove after the audit.</summary>
        public const int ClientFocusDesyncSyncId = 43;

        private const string MobSyncWorkerDisableEnv = "DCCM_MOB_SYNC_WORKER";
        private const string MobSyncAsyncInProcEnv = "DCCM_MOB_SYNC_ASYNC_INPROC";

        public MobsSynchronization(ModEntry entry)
        {
            modEntry = entry;
            if (!s_eventReceiverInstalled)
            {
                EventSystem.AddReceiver(this);
                s_eventReceiverInstalled = true;
            }
        }

        public static void ClearTrackingForLevelChange()
        {
            var trackedBeforeReset = 0;
            var levelId = string.Empty;
            lock (Sync)
            {
                trackedBeforeReset = session.Registry.Count;
                levelId = GetLevelTraceIdSafe(session.Registry.CurrentLevel);
                session.Registry.ResetMobTrackingLocked("level_change_external");
                if (LobbySession.NetRef == null)
                    session.Lifecycle.ClearHistoryLocked();
            }
            try { LobbySession.NetRef?.ClearMobSyncQueues(); } catch { }
            session.Ai.ResetClientHostPresence();
            MobSyncTrace.LogLevelReset("external", levelId, trackedBeforeReset);
        }

        public void OnAdvancedModuleInitializing(ModEntry entry)
        {
            if (s_hooksInstalled)
                return;

            s_hooksInstalled = true;
            entry.Logger.Information("\x1b[32m[[ModEntry.MobsSynchronization] Initializing MobsSynchronization...]\x1b[0m ");
            try
            {
                // Keep mob encoding in-process by default; worker process can increase overhead under heavy mob counts.
                Environment.SetEnvironmentVariable(MobSyncWorkerDisableEnv, "0");
                Environment.SetEnvironmentVariable(MobSyncAsyncInProcEnv, "0");
            }
            catch
            {
            }

            Hook_Level.entitiesPostCreate += session.Registry.Hook_Level_entitiesPostCreate;
            Hook_Level.registerEntity += session.Registry.Hook_Level_registerEntity;
            Hook_Level.unregisterEntity += session.Registry.Hook_Level_unregisterEntity;
            Hook_Level.onDispose += session.Registry.Hook_Level_onDispose;
            dc.pr.infection.Hook_MoreMobs.spawnMobAtPos += session.Ai.Hook_MoreMobs_spawnMobAtPos;

            Hook_Mob.setAttackTarget += session.Ai.Hook_Mob_setAttackTarget;
            Hook_Mob.setNemesisTarget += session.Ai.Hook_Mob_setNemesisTarget;
            Hook_Mob.preUpdate += Hook_Mob_preUpdate;
            Hook_Mob.fixedUpdate += Hook_Mob_fixedupdate;
            Hook_Mob.postUpdate += Hook_Mob_postUpdate;
            Hook_Mob.onDamage += session.Lifecycle.Hook_Mob_onDamage;
            Hook_Mob.onDie += session.Lifecycle.Hook_Mob_onDie;
            Hook_Fx.outOfScreenDeath += session.Lifecycle.Hook_Fx_outOfScreenDeath;
            Hook_Mob.contactAttack += session.Ai.Hook_Mob_contactAttack;
            Hook_Mob.onTouch += session.Ai.Hook_Mob_onTouch;
            Hook_Mob.queueAttack += session.Ai.Hook_Mob_queueAttack;
            Hook_OldSkill.prepare += session.Ai.Hook_OldSkill_prepare;
            Hook_OldSkill.execute += session.Ai.Hook_OldSkill_execute;
            Hook_OldMobSkill.prepareOnOwnerTarget += session.Ai.Hook_OldMobSkill_prepareOnOwnerTarget;
            Hook_OldMobSkill.execute += session.Ai.Hook_OldMobSkill_execute;
            Hook_MobSkill.execute += session.Ai.Hook_MobSkill_execute;
            Hook_Entity.setAffectS += session.Replication.Hook_Entity_setAffectS_MobSync;
            Hook_Entity.addTimeToAffect += session.Replication.Hook_Entity_addTimeToAffect_MobSync;
            Hook_Entity.removeAffects += session.Replication.Hook_Entity_removeAffects_MobSync;
            Hook_Entity.removeAllAffects += session.Replication.Hook_Entity_removeAllAffects_MobSync;

            // Boss-specific adapters for state the generic mob/boss pipeline structurally cannot
            // carry (see BeholderArenaSync). Installed last and self-guarded, so a binding mismatch
            // for one boss cannot prevent the generic hooks above from being active.
            BeholderArenaSync.InstallHooks();
            session.Ai.InstallMamaTickHooks();
        }

        void IOnFrameUpdate.OnFrameUpdate(double dt)
        {
            try
            {
                MobFrameProbe.NextFrame();
                session.Update(modEntry);
            }
            catch (Exception ex)
            {
                // A malformed/stale packet or a weapon-specific Hashlink wrapper exception must not
                // escape the frame receiver and close the entire game. Preserve the mob registry,
                // discard only transient network work, and let the periodic host full-resync heal it.
                try { LobbySession.NetRef?.ClearMobSyncQueues(); } catch { }

                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                var minTicks = System.Diagnostics.Stopwatch.Frequency * 3L;
                if (s_lastFrameRecoveryLogTicks == 0 || now - s_lastFrameRecoveryLogTicks >= minTicks)
                {
                    s_lastFrameRecoveryLogTicks = now;
                    modEntry.Logger.Warning(ex, "[MobSync] frame exception contained; transient queues cleared for recovery");
                }
            }
        }

        // These three hooks run for every enemy on every frame, straight from the game's update
        // loop. The co-op work around the vanilla call is contained so that an enemy type the sync
        // code does not handle (a boss part with no sprite, a mob mid-dispose, a DLC variant with a
        // missing field) costs that one mob a frame of synchronization instead of closing the game.
        // The vanilla call itself stays outside the guard: its exceptions are the game's own.
        private void Hook_Mob_preUpdate(Hook_Mob.orig_preUpdate orig, Mob self)
        {
            var isHost = false;
            var isSyncMob = false;
            try
            {
                using var measurement = MobFrameProbe.Measure(MobFrameProbe.Stage.Pre);
                var net = LobbySession.NetRef;
                isHost = IsHost(net);
                var isClient = IsClient(net);

                if (!isHost && !isClient)
                {
                    lock (Sync)
                    {
                        if (session.Registry.Count > 0 || session.Registry.CurrentLevel != null)
                            session.Registry.ResetMobTrackingLocked("pre_update_net_unavailable");
                    }
                }
                else
                {
                    isSyncMob = session.Registry.IsSyncMob(self);
                    if (isSyncMob)
                    {
                        if (self._level?.isSubLevel == true)
                            session.Lifecycle.EnterRoomMob(net!, self);
                        session.Registry.EnsureMobTracked(self);
                    }

                    if (isSyncMob && (GiantArenaSync.OwnsActor(self) || BossFinaleSync.IsPlaying(self)))
                        isSyncMob = false;

                    if (isClient && isSyncMob && !session.Ai.CanDeferDormantAi(self, client: true))
                        session.Ai.UpdateClientMobAiAuthority(self);

                    if (isHost && isSyncMob)
                        session.Ai.TryMaintainHostBossSurvivorTarget(self);
                    if (isHost && isSyncMob)
                        session.Ai.TryBalanceHostBossAggro(self);

                    if (isHost && isSyncMob)
                        session.Replication.TryApplyHostClientVisibilityInterest(self);
                }
            }
            catch (Exception ex)
            {
                HookGuard.Report("Mob.preUpdate.before", ex);
            }

            orig(self);

            // Vanilla gets the first chance to update its behavior tree. Only afterward fill a
            // genuinely missing immediate target; never unlock/wake/rewrite elite state here.
            if (isHost && isSyncMob)
            {
                try
                {
                    using var measurement = MobFrameProbe.Measure(MobFrameProbe.Stage.Target);
                    if (!session.Ai.CanDeferDormantAi(self, client: false))
                        session.Ai.TryAssignHostAttackTarget(self, fromPreUpdate: true);
                }
                catch (Exception ex)
                {
                    HookGuard.Report("Mob.preUpdate.after", ex);
                }
            }
        }

        private void Hook_Mob_fixedupdate(Hook_Mob.orig_fixedUpdate orig, Mob self)
        {
            orig(self);

            try
            {
                using var measurement = MobFrameProbe.Measure(MobFrameProbe.Stage.Fixed);
                if (IsClient(LobbySession.NetRef) && session.Registry.IsSyncMob(self) && !GiantArenaSync.OwnsActor(self) && !BossFinaleSync.IsPlaying(self))
                    session.Replication.ApplyInterpolatedState(self);
            }
            catch (Exception ex)
            {
                HookGuard.Report("Mob.fixedUpdate", ex);
            }
        }

        private void Hook_Mob_postUpdate(Hook_Mob.orig_postUpdate orig, Mob self)
        {
            orig(self);

            try
            {
                using var measurement = MobFrameProbe.Measure(MobFrameProbe.Stage.Post);
                var net = LobbySession.NetRef;
                if (net is { IsAlive: true } && self._level?.isSubLevel == true &&
                    session.Lifecycle.UpdateRoomMob(net, self)) return;
                if (IsHost(net))
                {
                    // The host is the authoritative vanilla simulation. Observe what vanilla
                    // produced, but never unlock/wake/move the mob merely because a network
                    // watchdog thinks it is stationary. That kind of recovery can corrupt
                    // legitimate elite/teleport/skill phases and makes enemy behavior depend on
                    // synchronization timing.
                    if (session.Registry.IsSyncMob(self))
                        session.Replication.ObserveHostMobForDirtyQueue(self);
                    return;
                }

                if (!IsClient(net) || !session.Registry.IsSyncMob(self))
                    return;

                if (session.Lifecycle.TryRunPendingCulledMobDeath(self))
                    return;

                session.Replication.ObserveClientMobForDirtyQueue(self);
                if (GiantArenaSync.OwnsActor(self) || BossFinaleSync.IsPlaying(self) || session.Ai.IsClientLocalAuthority(self))
                    return;

                session.Replication.ApplyClientAnimationStateBeforeUpdate(self);
                if (session.Ai.IsClientNetworkAttackActive(self))
                    session.Ai.TryRepairClientMobAttackTarget(self);
            }
            catch (Exception ex)
            {
                HookGuard.Report("Mob.postUpdate", ex);
            }
        }

        /// <summary>
        /// Diagnostic snapshot of local mobsync state for the game-control API and for comparing
        /// the two players' views after a session (sync-health diff). Event-driven only; iterates
        /// tracked mobs under Sync so it must not be called per frame.
        /// </summary>
        internal static object? BuildSyncHealthSnapshot()
        {
            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive)
                return null;

            var entries = new List<object>();
            lock (Sync)
            {
                for (var i = 0; i < session.Registry.Count && entries.Count < 512; i++)
                {
                    var mob = session.Registry.Mobs[i];
                    if (mob == null)
                        continue;

                    var syncId = session.Registry.TryGetMappedIdLocked(mob, out var id) ? id : -1;
                    int life = 0, maxLife = 0;
                    double x = 0, y = 0;
                    var destroyed = false;
                    bool elite = false, onScreen = false, outOfGame = false;
                    try
                    {
                        life = mob.life;
                        maxLife = mob.maxLife;
                        x = GetWorldX(mob);
                        y = GetWorldY(mob);
                        destroyed = mob.destroyed;
                        elite = mob.elite;
                        onScreen = mob.isOnScreen;
                        outOfGame = mob.isOutOfGame;
                    }
                    catch
                    {
                    }

                    string typeName;
                    try { typeName = mob.GetType().Name; } catch { typeName = "?"; }

                    entries.Add(new
                    {
                        syncId,
                        type = typeName,
                        x = System.Math.Round(x, 1),
                        y = System.Math.Round(y, 1),
                        life,
                        maxLife,
                        destroyed,
                        elite,
                        onScreen,
                        outOfGame,
                        deferred = session.Lifecycle.HasDeferredDeathLocked(mob),
                        targetLife = session.Replication.TryGetTargetLocked(mob, out var target) ? (int?)target.Life : null,
                        goalX = target.Time > 0 ? (double?)System.Math.Round(target.X, 1) : null,
                        goalY = target.Time > 0 ? (double?)System.Math.Round(target.Y, 1) : null,
                        goalTime = target.Time,
                        targetPlayer = session.Ai.PlayerTargetId(mob, net.id),
                        boss = Bosses.BossSyncHelpers.IsBossMob(mob),
                        aiLocked = session.Ai.TracksAiLock(mob),
                        attacking = session.Ai.IsClientNetworkAttackActive(mob),
                    });
                }

                return new
                {
                    ok = true,
                    role = net.IsHost ? "host" : "client",
                    generation = session.Registry.Generation,
                    trackedCount = session.Registry.Count,
                    nextSyncId = session.Registry.NextId,
                    hostDirtyQueue = session.Replication.HostQueueCount,
                    clientDirtyQueue = session.Replication.ClientQueueCount,
                    hostTombstones = session.Lifecycle.HostTombstoneCount,
                    clientTombstones = session.Registry.TombstoneCount,
                    pendingBossAttacks = session.Ai.PendingBossAttackCount,
                    poisonedSkillReplays = session.Ai.PoisonedReplayCount,
                    diagResolveFails = session.Registry.ResolveFailures,
                    diagHitResolveFails = session.Registry.HitResolveFailures,
                    driftRepairs = session.Replication.DriftRepairs,
                    diagMissingSyncPackets = session.Registry.MissingPackets,
                    quiesced = session.Registry.QuiescePending,
                    mobs = entries,
                };
            }
        }

        /// <summary>
        /// Kills a mob through the normal host-authoritative pipeline: native kill() on the host
        /// (Hook_Mob_onDie then emits the reliable MOBDIE + tombstone), or a lethal hit report on
        /// the client (host applies damage, confirms the death, client applies it back). Returns
        /// false when the mob cannot be killed in the current role/state.
        /// </summary>
        /// <summary>Diagnostics accessor for the game-control API: the mob's bound NetId, or 0/-1.</summary>
        internal static int ApiTryGetSyncId(Mob mob)
        {
            if (mob == null)
                return 0;
            try
            {
                lock (Sync)
                    return session.Registry.TryGetMappedIdLocked(mob, out var id) ? id : 0;
            }
            catch
            {
                return 0;
            }
        }

        internal static bool TryApiKillMob(Mob mob)
        {
            if (mob == null)
                return false;

            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive)
                return false;

            try
            {
                if (mob.destroyed || mob.life <= 0)
                    return false;

                if (IsHost(net))
                {
                    mob.kill();
                    Tools.GameTrace.Event("control", "api kill (host) type={Type}", mob.GetType().Name);
                    return true;
                }

                // Client: report a lethal hit through the authoritative MOBEVENT hit path — the
                // same channel a real client kill uses (hit|life|damageHint with damageHint sized
                // to finish the mob).
                if (!IsClient(net))
                    return false;

                if (!session.Registry.TryGetMobSyncId(mob, out var syncId) || syncId <= 0)
                    return false;
                if (!session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                    return false;

                int life;
                int maxLife;
                try
                {
                    life = mob.life;
                    maxLife = mob.maxLife;
                }
                catch
                {
                    return false;
                }

                var damageHint = System.Math.Max(1.0, maxLife > 0 ? maxLife : life) * 4.0;
                var x = GetWorldX(mob);
                var y = GetWorldY(mob);
                var mobType = BuildMobStateTypeSignature(mob);
                var hitEvent = string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"hit|0|{damageHint:R}");
                var update = new NetNode.MobEventUpdate(syncId, x, y, 0, session.Replication.SingleEvent(hitEvent), mobType, identityToken);
                net.SendMobEvents(session.Replication.SingleUpdate(update));
                Tools.GameTrace.Event("control", "api kill (client hit-report) syncId={SyncId} type={Type}", syncId, mob.GetType().Name);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal const int MobMoveWirePacketByteBudget = MobSyncConstants.MobMoveWirePacketByteBudget;

        internal static int GetHostTargetUserIdForBossState(Mob mob) =>
            session.Ai.GetHostTargetUserIdForBossState(mob);

        internal static void ApplyHostPlayerTargetUserId(Mob mob, int targetUserId) =>
            session.Ai.ApplyHostPlayerTargetUserId(mob, targetUserId);

        internal static int GetOrAssignHostBossEntityId(Mob mob) =>
            session.Registry.GetOrAssignHostBossEntityId(mob);

        internal static bool TryGetHostBossPhaseSuccessor(Mob mob, out Mob successor) =>
            session.Registry.TryGetHostBossPhaseSuccessor(mob, out successor);

        internal static int NextHostBossAttackSeq(Mob mob) =>
            session.Registry.NextHostBossAttackSeq(mob);

        internal static void QuiesceForLevelTransition(bool returningFromPortal = false) =>
            session.Registry.QuiesceForLevelTransition(returningFromPortal);

        internal static void OnEntityKnockedBack(Entity self, double bdxBefore) =>
            session.Lifecycle.OnEntityKnockedBack(self, bdxBefore);

        internal static void NotifyPlayerCombatStateChanged(string reason) =>
            session.Ai.NotifyPlayerCombatStateChanged(reason);

        internal static string DescribeHostBossAggro(Mob mob) =>
            session.Ai.DescribeHostBossAggro(mob);

        internal static void RemoveHostClientInterestForUser(int userId) =>
            session.Replication.RemoveHostClientInterestForUser(userId);

        internal static void ResetForFullGameDispose(string reason) =>
            session.Registry.ResetForFullGameDispose(reason);

        internal static void ReceiveClientMobQuery(int senderId, int generation, string payload) =>
            session.Lifecycle.ReceiveClientMobQuery(senderId, generation, payload);

        internal static string DescribeStrandedRecoveryForDiagnostics() =>
            session.Lifecycle.DescribeStrandedRecoveryForDiagnostics();

        internal static bool HasLivingTrackedBoss() =>
            session.Registry.HasLivingTrackedBoss();
    }
}
