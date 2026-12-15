using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.PortableCore;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobLifecycle
    {
        private readonly MobSyncSession session;
        private object Sync => session.Sync;

        internal MobLifecycle(MobSyncSession session) => this.session = session;

        private readonly List<PendingMobHitApply> _pendingMobHitAppliesScratch = new();
        private readonly List<Mob> _pendingCulledMobDeathsScratch = new();
        private readonly List<NetNode.MobHit> _mobHitMergeScratch = new();
        private readonly List<Mob> _dieVictimsScratch = new();
        private readonly HashSet<Mob> _dieVictimDedupScratch = new(ReferenceEqualityComparer.Instance);

        // Client-side deaths deferred because the mob is culled locally (far from the local hero,
        // vanilla never proximity-initialized it). Running vanilla onDie() on such a mob leaves a
        // half-started death sequence that vanilla update null-derefs a frame later (the
        // "Null access .cx" fatal when the other player kills a mob far away). The real death runs
        // in Hook_Mob_postUpdate once vanilla itself starts simulating the mob. Guarded by Sync.
        private readonly HashSet<Mob> _pendingCulledMobDeaths = new(ReferenceEqualityComparer.Instance);

        private int suppressMobDieSendDepth;
        private int suppressMobHitSendDepth;

        // Ghost-mob despawn echo (host only). Tracks repeated missing_sync_id hits per syncId —
        // a client persistently hitting a mob the host no longer tracks means the client has an
        // unkillable ghost. After enough misses over enough time the host echoes an authoritative
        // life=0 state for that syncId so the client's existing forced-death path cleans it up.
        // All access guarded by Sync.
        private sealed class GhostHitMissRecord
        {
            public int Count;
            public long FirstMissTicks;
            public long LastEchoTicks;
        }

        private readonly Dictionary<int, GhostHitMissRecord> _ghostHitMissBySyncId = new();
        private readonly List<NetNode.MobStateSnapshot> _ghostDespawnEchoScratch = new();

        // Host-side rate limit for republishing authoritative state after an unresolvable client
        // hit (see RequestAuthoritativeHitReconcileLocked). Guarded by Sync.
        private readonly Dictionary<int, long> _lastHitReconcileTicksBySyncId = new();

        private const double HitReconcileMinIntervalSeconds = 1.0;

        private sealed class HostDeathTombstone
        {
            public int SyncId;
            public int Generation;
            public double X;
            public double Y;
            public int Dir;
            public int MaxLife;
            public string Type = string.Empty;
            public string StatePayload = string.Empty;
            public double CreatedFrame;
            public double LastSentFrame = -99999.0;
            public int SendsRemaining;
        }

        private readonly Dictionary<int, HostDeathTombstone> _hostDeathTombstonesBySyncId = new();
        private readonly List<HostDeathTombstone> _hostDeathTombstoneScratch = new();
        private readonly List<NetNode.MobStateSnapshot> _hostDeathTombstoneStateScratch = new();
        private readonly List<int> _hostDeathTombstoneRemoveScratch = new();
        private int _ghostHitMissGeneration;
        private const int GhostHitMissMinCount = 3;
        private const double GhostHitMissMinSeconds = 2.0;
        private const double GhostHitEchoMinIntervalSeconds = 2.0;
        private readonly HashSet<Mob> clientPendingSuppressedBossDies = new(ReferenceEqualityComparer.Instance);

        // Prevent repeated typed tombstones from running a native
        // final boss onDie twice and duplicating rewards/cinematics. Guarded by Sync.
        private readonly HashSet<Mob> clientCompletedAuthoritativeBossDeaths = new(ReferenceEqualityComparer.Instance);

        private readonly MobLifecycleLedger _clientMobLifecycle = new();

        // Local client lethal damage is suppressed until the host confirms death. Track that
        // suppression explicitly so Hook_Mob_onDamage can still report hit|0 instead of the
        // temporary life=1 recovery value.
        private readonly HashSet<Mob> clientPendingSuppressedMobDies = new(ReferenceEqualityComparer.Instance);

        private int authoritativeClientBossDieDepth;

        // Allows host-confirmed deaths to execute vanilla onDie on clients. Without this, the
        // generic client death guard also blocked authoritative non-boss/elite deaths, leaving
        // half-dead AI and 0-HP ghosts.
        private int authoritativeClientMobDieDepth;

        private readonly struct PendingMobHitApply
        {
            public readonly Mob Mob;
            public readonly int SourceUserId;
            public readonly int PreviousLife;
            public readonly int TargetLife;
            public readonly int TargetMaxLife;
            public readonly bool ForceDie;
            public readonly int SyncId;
            public readonly bool IsBoss;
            public readonly bool ReplaySpecialHit;
            public readonly double DamageHint;
            public readonly double KnockbackX;

            public PendingMobHitApply(Mob mob, int sourceUserId, int previousLife, int targetLife, int targetMaxLife, bool forceDie, int syncId, bool isBoss, bool replaySpecialHit, double damageHint, double knockbackX = 0.0)
            {
                KnockbackX = knockbackX;
                Mob = mob;
                SourceUserId = sourceUserId;
                PreviousLife = previousLife;
                TargetLife = targetLife;
                TargetMaxLife = targetMaxLife;
                ForceDie = forceDie;
                SyncId = syncId;
                IsBoss = isBoss;
                ReplaySpecialHit = replaySpecialHit;
                DamageHint = double.IsFinite(damageHint) && damageHint > 0.0 ? damageHint : 0.0;
            }
        }

        internal void ResetLevelLocked()
        {
            _roomReplicas.Clear();
            _roomSpawns.Clear();
            _pendingCulledMobDeaths.Clear();
            clientPendingSuppressedBossDies.Clear();
            clientCompletedAuthoritativeBossDeaths.Clear();
            ResetBossDeathWatchdogStateLocked();
            clientPendingSuppressedMobDies.Clear();
            ResetStrandedRecoveryLocked();
            _ghostHitMissBySyncId.Clear();
            _ghostHitMissGeneration = 0;
            _lastHitReconcileTicksBySyncId.Clear();
            ResetHostBossPartWatchLocked();
            BeholderArenaSync.Reset();
            _hostDeathTombstonesBySyncId.Clear();
            _pendingMobHitAppliesScratch.Clear();
            _mobHitMergeScratch.Clear();
            _dieVictimsScratch.Clear();
            _dieVictimDedupScratch.Clear();
            _ghostDespawnEchoScratch.Clear();
            _hostDeathTombstoneScratch.Clear();
            _hostDeathTombstoneStateScratch.Clear();
            _hostDeathTombstoneRemoveScratch.Clear();
            authoritativeClientBossDieDepth = 0;
            authoritativeClientMobDieDepth = 0;
            suppressMobDieSendDepth = 0;
            suppressMobHitSendDepth = 0;
            _pendingCulledMobDeathsScratch.Clear();
        }

        internal void ForgetMobLocked(Mob mob)
        {
            _pendingCulledMobDeaths.Remove(mob);
            clientPendingSuppressedBossDies.Remove(mob);
            clientPendingSuppressedMobDies.Remove(mob);
        }

        internal int AuthoritativeDeathDepth => authoritativeClientMobDieDepth;
        internal int HostTombstoneCount => _hostDeathTombstonesBySyncId.Count;
        internal bool HasDeferredDeathLocked(Mob mob) => _pendingCulledMobDeaths.Contains(mob);
        internal bool HasHostDeathLocked(int id, int generation) =>
            _hostDeathTombstonesBySyncId.TryGetValue(id, out var tomb) && tomb.Generation == generation;

        internal void BeginGenerationLocked(int generation) => _clientMobLifecycle.BeginGeneration(generation);
        internal void ClearHistoryLocked() => _clientMobLifecycle.Clear();
        internal bool IsDeadLocked(int generation, int id) => _clientMobLifecycle.IsDead(generation, id);
        internal void MarkActiveLocked(int generation, int id) => _clientMobLifecycle.MarkActive(generation, id);
        internal void MarkDeadLocked(int generation, int id) => _clientMobLifecycle.MarkDead(generation, id);

        internal void ObserveUnbound(Mob mob)
        {
            var since = _clientUnboundSinceTicks.GetOrCreateValue(mob);
            if (since.Value == 0)
                since.Value = System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }
}
