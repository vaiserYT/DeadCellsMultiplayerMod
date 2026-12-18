using System.Runtime.CompilerServices;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.Tools;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobLifecycle
    {
        // Vanilla draws fxLethalFall for any death below the camera. A sleeping
        // replica can wake minutes after the kill, under a completely different
        // camera. Scope the filter to this exact victim, never to other deaths
        // caused by its onDie, and keep vanilla loot and kill callbacks intact.
        [ThreadStatic] private static nint s_replayedVictim;

        internal void Hook_Fx_outOfScreenDeath(dc.Hook_Fx.orig_outOfScreenDeath orig,
            dc.Fx fx, dc.Entity victim, int color)
        {
            bool replayed = s_replayedVictim != 0 && victim?.HashlinkPointer == s_replayedVictim;
#if DCMM_BETA
            TestDeaths.FallEffect(replayed);
#endif
            if (!replayed) orig(fx, victim, color);
        }

        /// <summary>State carried from before the vanilla death call to after it.</summary>
        private struct MobDieContext
        {
            public int LifecycleGeneration;
            public int LifecycleNetId;
            public bool AuthoritativeClientDeath;
            public bool ShouldSendDie;
            public int DieSyncId;
            public double DieX;
            public double DieY;
            public string DieType;
            public NetNode? DieNet;
            public bool IsBossDeathCandidate;
        }

        /// <summary>
        /// How long a client mob may stay without a host id before it is treated as having no
        /// counterpart on the host at all.
        /// </summary>
        private const double ClientUnboundMobGraceSeconds = 6.0;

        private readonly ConditionalWeakTable<Mob, StrongBox<long>> _clientUnboundSinceTicks = new();

        /// <summary>
        /// Client: true when this enemy has gone unbound long enough that the host evidently has no
        /// record of it.
        /// </summary>
        /// <remarks>
        /// A client suppresses every local enemy death and waits for the host to confirm it. That
        /// is right for a synchronized enemy, but it was applied to ANY enemy - including one the
        /// host never registered, which can never be confirmed, never reports a hit (it has no id
        /// to report against) and has its AI locked. Such a mob was a frozen statue that could not
        /// be killed. Brief unbound periods are normal while a level's registry is still arriving,
        /// so only an enemy that stays unbound past the grace window is released to die locally.
        /// </remarks>
        internal bool IsClientMobWithoutHostCounterpart(Mob mob)
        {
            if (mob == null || session.Registry.TryGetMobSyncId(mob, out var syncId) && syncId > 0)
            {
                if (mob != null)
                    _clientUnboundSinceTicks.Remove(mob);
                return false;
            }

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var since = _clientUnboundSinceTicks.GetOrCreateValue(mob);
            if (since.Value == 0)
            {
                since.Value = now;
                return false;
            }

            return System.Diagnostics.Stopwatch.GetElapsedTime(since.Value, now).TotalSeconds >= ClientUnboundMobGraceSeconds;
        }

        internal void Hook_Mob_onDie(Hook_Mob.orig_onDie orig, Mob self)
        {
            // Death is the most consequential enemy callback (loot, boss cinematics, door unlocks),
            // so vanilla must run exactly as it would have. Only the co-op decisions on either side
            // of it are contained, so a failure in them cannot unwind into the death sequence.
            var context = default(MobDieContext);
            context.LifecycleNetId = -1;
            context.DieSyncId = -1;
            context.DieType = string.Empty;

            var skipVanilla = false;
            try
            {
                skipVanilla = PrepareMobDie(self, ref context);
            }
            catch (Exception ex)
            {
                HookGuard.Report("Mob.onDie.before", ex);
            }

            if (skipVanilla)
                return;

            MarkVanillaDeathRan(self);
#if DCMM_BETA
            var trace = TestDeaths.Before(self, context.ShouldSendDie ? context.DieSyncId : context.LifecycleNetId,
                context.AuthoritativeClientDeath, suppressMobHitSendDepth > 0);
#endif
            orig(self);
#if DCMM_BETA
            TestDeaths.After(trace);
#endif

            try
            {
                FinishMobDie(self, context);
            }
            catch (Exception ex)
            {
                HookGuard.Report("Mob.onDie.after", ex);
            }
        }

        /// <summary>Returns true when the vanilla death must not run (duplicate or unsanctioned on a client).</summary>
        private bool PrepareMobDie(Mob self, ref MobDieContext context)
        {
            if (self != null && IsClient(LobbySession.NetRef) &&
                System.Threading.Volatile.Read(ref authoritativeClientMobDieDepth) > 0 &&
                session.Registry.TryGetMobSyncId(self, out context.LifecycleNetId) &&
                session.Registry.TryGetCurrentLevelIdentityToken(out context.LifecycleGeneration))
            {
                lock (Sync)
                {
                    // The duplicate-death guard is about THIS enemy object: running vanilla onDie
                    // twice on one object corrupts its death state. The network id being dead is
                    // not enough to skip: when a host death lands on the wrong local copy, the id is
                    // marked dead while the real copy is still standing, and skipping here left that
                    // copy at 0 HP forever - frozen, untargetable, never despawned.
                    if (_clientMobLifecycle.IsDead(context.LifecycleGeneration, context.LifecycleNetId) &&
                        HasVanillaDeathRun(self))
                        return true;
                }

                context.AuthoritativeClientDeath = true;
            }

            if (ShouldSuppressClientBossDie(self))
            {
                MarkSuppressedClientBossDie(self);
                MarkSuppressedClientMobDie(self);
                return true;
            }

            if (self == null || suppressMobDieSendDepth > 0)
                return false;

            context.DieNet = LobbySession.NetRef;
            var isClient = IsClient(context.DieNet);
            context.IsBossDeathCandidate = BossSyncHelpers.IsBossMob(self);

            // Client is not authoritative for mob death; wait for host confirmation. The
            // authoritative depth is set only while applying a host-confirmed death, allowing
            // vanilla onDie to run exactly once for normal mobs, elites and bosses.
            if (isClient && session.Registry.IsSyncMob(self) &&
                System.Threading.Volatile.Read(ref authoritativeClientMobDieDepth) <= 0 &&
                !session.Ai.MayClientMobDieLocally(self))
            {
                MarkSuppressedClientMobDie(self);
                try
                {
                    if (self.life <= 0)
                        self.life = GetClientAuthoritativeLifeFallback(self, 1);
                }
                catch
                {
                }

                return true;
            }

            if (context.DieNet is { IsAlive: true } roomNet && !context.IsBossDeathCandidate)
                PublishRoomDeath(roomNet, self);

            if (context.DieNet != null &&
                context.DieNet.IsAlive &&
                context.DieNet.IsHost &&
                session.Registry.TryGetMobSyncId(self, out context.DieSyncId))
            {
                context.ShouldSendDie = true;
                context.DieX = GetSyncX(self);
                context.DieY = GetSyncY(self);
                context.DieType = BuildMobStateTypeSignature(self);
            }

            return false;
        }

        private void FinishMobDie(Mob self, MobDieContext context)
        {
            if (self == null)
                return;

            ClearSuppressedClientBossDie(self);

            if (context.AuthoritativeClientDeath)
            {
                var stillAlive = false;
                try { stillAlive = !self.destroyed && self.life > 0; } catch { }
                if (!stillAlive)
                {
                    lock (Sync)
                        _clientMobLifecycle.MarkDead(context.LifecycleGeneration, context.LifecycleNetId);
                }
            }

            // Some multi-phase bosses route a depleted phase through onDie(), then rebuild the
            // same encounter with positive life.  That is not a victory.  Keep its authoritative
            // mapping and immediately publish the rebuilt phase instead of sending a death packet,
            // removing tracking, or reviving players early.
            if (context.ShouldSendDie && context.IsBossDeathCandidate)
            {
                var bossContinues = false;
                try { bossContinues = !self.destroyed && self.life > 0; } catch { }
                if (bossContinues)
                {
                    session.Replication.QueueHostMobDirty(self, MobReplication.HostMobDirtyFlags.State | MobReplication.HostMobDirtyFlags.ForceState);
                    return;
                }

                // Some phase transitions destroy the depleted native object outright and rebuild
                // the encounter behind a new one, so "!destroyed" alone misreads them as a real
                // death. If a different living Level.boss carries the same stable identity, this
                // is a hand-off: publish the rebuilt phase immediately instead of a death packet.
                if (session.Registry.TryGetHostBossPhaseSuccessor(self, out var phaseSuccessor))
                {
                    session.Replication.QueueHostMobDirty(phaseSuccessor, MobReplication.HostMobDirtyFlags.State | MobReplication.HostMobDirtyFlags.ForceState);
                    return;
                }
            }

            var dieNet = context.DieNet;
            if (context.ShouldSendDie && dieNet != null && dieNet.IsAlive && context.DieSyncId >= 0)
            {
                if (session.Registry.TryGetCurrentLevelIdentityToken(out var identityToken))
                {
                    lock (Sync)
                    {
                        RememberHostDeathTombstoneLocked(self, context.DieSyncId, context.DieX, context.DieY, identityToken);
                    }

                    // Authoritative death: one reliable MOBDIE path (no dual MOBEVENT|die).
                    dieNet.SendMobDie(context.DieSyncId, context.DieX, context.DieY, identityToken, context.DieType);
                    Tools.GameTrace.Event("mob", "host sent MOBDIE syncId={SyncId} x={X:F0} y={Y:F0} gen={Gen} type={Type}", context.DieSyncId, context.DieX, context.DieY, identityToken, context.DieType);
                }
            }

            lock (Sync)
            {
                session.Registry.RemoveTrackedMobLocked(self, "on_die");
            }
        }

        internal void RunWithSuppressedMobDieSend(Action action)
        {
            if (action == null)
                return;

            suppressMobDieSendDepth++;
            try
            {
                action();
            }
            finally
            {
                suppressMobDieSendDepth--;
            }
        }
    }
}
