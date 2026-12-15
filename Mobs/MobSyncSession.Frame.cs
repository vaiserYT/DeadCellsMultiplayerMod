using System.Globalization;
using DeadCellsMultiplayerMod.Tools;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>
    /// Per-frame incoming network consume for mob sync. Keep this synchronous: async state machines and
    /// <c>Task.Yield()</c> in the frame path create avoidable scheduler churn and sync-over-async stalls.
    /// </summary>
    internal sealed partial class MobSyncSession
    {
        internal void Update(ModEntry modEntry)
        {
            if (!MultiplayerSettingsStorage.EnableMobsSync)
            {
                lock (Sync)
                {
                    if (Registry.Count > 0 || Registry.CurrentLevel != null)
                        Registry.ResetMobTrackingLocked("frame_update_sync_disabled");
                }
                return;
            }

            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive)
                return;

            // A level restored from a save (co-op Continue) never registers its enemies by itself.
            Registry.EnsureRegistryForLoadedLevel();
            lock (Sync)
                Ai.NextFrameLocked();

            if (IsHost(net))
                UpdateHost(modEntry, net);
            else if (IsClient(net))
                UpdateClient(modEntry, net);
        }

        private void UpdateHost(ModEntry modEntry, NetNode net)
        {
            // These recovery routines already existed in the working-sync source but were
            // never connected to the frame loop. Run the one-shot player-target repair before
            // processing/sending mob state so enemies cannot keep a destroyed remote GhostKing
            // as their attack or nemesis target after a door, sublevel or boss-cell reload.
            Ai.RunHostPlayerCombatStateRepairIfPending();

            var consumeStart = RuntimeHitchWatch.Start();
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Receive))
                RunHostIncomingFrameConsume(net);
            var consumeMs = RuntimeHitchWatch.GetElapsedMilliseconds(consumeStart);
            if (consumeMs >= RuntimeHitchWatch.MobSyncConsumeSlowThresholdMs)
                RuntimeHitchWatch.LogSlow(modEntry.Logger, "MobsSynchronization.HostConsume", consumeMs, BuildRuntimeQueueDetails());

            // Must run before the dirty flush: vanilla culls enemies against the HOST's hero, so
            // this is the only thing that keeps a mob standing next to the second player awake
            // and able to acquire it. Anything it activates streams out on this same frame.
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Activation))
                Ai.RunHostRemotePlayerActivationPass(net);

            // Answers client "is this enemy still yours?" queries before the flush, so any
            // refreshed state goes out this frame, and finishes deaths that never ran.
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Recovery))
                Lifecycle.RunStrandedMobRecovery(net);

            var flushStart = RuntimeHitchWatch.Start();
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Dirty))
                Replication.FlushHostDirtyMobQueue(net);
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Registry))
                Lifecycle.ScanHostBossPartDespawns(net);
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Registry))
                Registry.FlushHostMobRegistry(net);
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Resync))
                Replication.FlushHostPriorityResync(net);
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Resync))
                Lifecycle.FlushHostDeathTombstoneResends(net);
            var flushMs = RuntimeHitchWatch.GetElapsedMilliseconds(flushStart);
            if (flushMs >= RuntimeHitchWatch.MobSyncFlushSlowThresholdMs)
                RuntimeHitchWatch.LogSlow(modEntry.Logger, "MobsSynchronization.HostFlush", flushMs, BuildRuntimeQueueDetails());

            MobSyncTrace.FlushPerformance("host");
        }

        private void UpdateClient(ModEntry modEntry, NetNode net)
        {
            // Decide who is driving this client's enemies before any of them update this frame.
            Ai.UpdateClientHostPresence(net);

            var consumeStart = RuntimeHitchWatch.Start();
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Receive))
                RunClientIncomingFrameConsume(net);
            Replication.RecoverDivergedReplicas();
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Recovery))
                Lifecycle.FlushPendingClientAuthoritativeDeaths();
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Recovery))
                Lifecycle.RunStrandedMobRecovery(net);
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Recovery))
                Ai.FlushClientLocalAuthorityPositions(net);
            var consumeMs = RuntimeHitchWatch.GetElapsedMilliseconds(consumeStart);
            if (consumeMs >= RuntimeHitchWatch.MobSyncConsumeSlowThresholdMs)
                RuntimeHitchWatch.LogSlow(modEntry.Logger, "MobsSynchronization.ClientConsume", consumeMs, BuildRuntimeQueueDetails());

            var flushStart = RuntimeHitchWatch.Start();
            using (MobFrameProbe.Measure(MobFrameProbe.Stage.Dirty))
                Replication.FlushClientDirtyMobQueue(net);
            var flushMs = RuntimeHitchWatch.GetElapsedMilliseconds(flushStart);
            if (flushMs >= RuntimeHitchWatch.MobSyncFlushSlowThresholdMs)
                RuntimeHitchWatch.LogSlow(modEntry.Logger, "MobsSynchronization.ClientFlush", flushMs, BuildRuntimeQueueDetails());

            MobSyncTrace.FlushPerformance("client");
        }

        private string BuildRuntimeQueueDetails()
        {
            lock (Sync)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"tracked={Registry.Count} {Replication.DescribeQueuesLocked()}");
            }
        }

        private void RunHostIncomingFrameConsume(NetNode net)
        {
            if (!Registry.IsIncomingMobIdentityReady())
                return;

            Replication.ConsumeIncomingClientMobStates(net);
            Replication.ConsumeIncomingMobDraws(net);
            Lifecycle.ConsumeIncomingMobDies(net);
            Lifecycle.ConsumeIncomingMobHits(net);
            Ai.ConsumeIncomingClientMobPositions(net);
        }

        private void RunClientIncomingFrameConsume(NetNode net)
        {
            if (!Registry.IsIncomingMobIdentityReady())
                return;

            // Bind NetIds from the host spawn table before applying state/move/die packets.
            Registry.ConsumeIncomingMobRegistry(net);
            Replication.ConsumeIncomingHostMobStates(net);
            Replication.ConsumeIncomingHostMobMoves(net);
            Ai.ConsumeIncomingHostMobAttacks(net);
            Ai.RetryPendingClientBossAttacks();
            Lifecycle.ConsumeIncomingMobDies(net);
            Lifecycle.ConsumeIncomingMobHits(net);

            // After all authoritative packets for this frame have been applied, complete any boss
            // death the packets alone could not finish (unresolved MOBDIE, stranded zero-life boss).
            Lifecycle.ProcessClientBossDeathWatchdog();

            lock (Sync)
            {
                Registry.FlushClientDiagPerfLocked();
            }
        }
    }
}
