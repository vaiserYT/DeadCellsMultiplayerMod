using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using dc;
using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.PortableCore;
using DeadCellsMultiplayerMod.Tools;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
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

        private static readonly ConditionalWeakTable<Mob, StrongBox<long>> s_clientUnboundSinceTicks = new();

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
        private static bool IsClientMobWithoutHostCounterpart(Mob mob)
        {
            if (mob == null || TryGetMobSyncId(mob, out var syncId) && syncId > 0)
            {
                if (mob != null)
                    s_clientUnboundSinceTicks.Remove(mob);
                return false;
            }

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var since = s_clientUnboundSinceTicks.GetOrCreateValue(mob);
            if (since.Value == 0)
            {
                since.Value = now;
                return false;
            }

            return System.Diagnostics.Stopwatch.GetElapsedTime(since.Value, now).TotalSeconds >= ClientUnboundMobGraceSeconds;
        }

        private static void Hook_Mob_onDie(Hook_Mob.orig_onDie orig, Mob self)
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
            orig(self);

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
        private static bool PrepareMobDie(Mob self, ref MobDieContext context)
        {
            if (self != null && IsClient(LobbySession.NetRef) &&
                System.Threading.Volatile.Read(ref authoritativeClientMobDieDepth) > 0 &&
                TryGetMobSyncId(self, out context.LifecycleNetId) &&
                TryGetCurrentLevelIdentityToken(out context.LifecycleGeneration))
            {
                lock (Sync)
                {
                    // The duplicate-death guard is about THIS enemy object: running vanilla onDie
                    // twice on one object corrupts its death state. The network id being dead is
                    // not enough to skip: when a host death lands on the wrong local copy, the id is
                    // marked dead while the real copy is still standing, and skipping here left that
                    // copy at 0 HP forever - frozen, untargetable, never despawned.
                    if (s_clientMobLifecycle.IsDead(context.LifecycleGeneration, context.LifecycleNetId) &&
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
            if (isClient && IsSyncMob(self) &&
                System.Threading.Volatile.Read(ref authoritativeClientMobDieDepth) <= 0 &&
                !MayClientMobDieLocally(self))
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

            if (context.DieNet != null &&
                context.DieNet.IsAlive &&
                context.DieNet.IsHost &&
                TryGetMobSyncId(self, out context.DieSyncId))
            {
                context.ShouldSendDie = true;
                context.DieX = GetSyncX(self);
                context.DieY = GetSyncY(self);
                context.DieType = BuildMobStateTypeSignature(self);
            }

            return false;
        }

        private static void FinishMobDie(Mob self, MobDieContext context)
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
                        s_clientMobLifecycle.MarkDead(context.LifecycleGeneration, context.LifecycleNetId);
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
                    QueueHostMobDirty(self, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                    return;
                }

                // Some phase transitions destroy the depleted native object outright and rebuild
                // the encounter behind a new one, so "!destroyed" alone misreads them as a real
                // death. If a different living Level.boss carries the same stable identity, this
                // is a hand-off: publish the rebuilt phase immediately instead of a death packet.
                if (TryGetHostBossPhaseSuccessor(self, out var phaseSuccessor))
                {
                    QueueHostMobDirty(phaseSuccessor, HostMobDirtyFlags.State | HostMobDirtyFlags.ForceState);
                    return;
                }
            }

            var dieNet = context.DieNet;
            if (context.ShouldSendDie && dieNet != null && dieNet.IsAlive && context.DieSyncId >= 0)
            {
                if (TryGetCurrentLevelIdentityToken(out var identityToken))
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
                RemoveTrackedMobLocked(self, "on_die");
            }
        }


        private static void RunWithSuppressedMobDieSend(Action action)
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
