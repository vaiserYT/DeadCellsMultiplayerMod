using System.Globalization;
using dc.en;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobReplication
    {
        private readonly MobSyncSession session;
        private object Sync => session.Sync;

        internal MobReplication(MobSyncSession session) => this.session = session;

        private readonly Dictionary<Mob, ClientMobState> clientMobTargets = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Mob, int> clientLastReportedMobLife = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<int, string> clientLastSentAffectPayloadBySyncId = new();
        private readonly Dictionary<int, ClientDrawSentState> clientLastSentDrawStateBySyncId = new();
        private readonly Dictionary<int, string> clientLastAppliedHostAffectPayloadBySyncId = new();
        private readonly Dictionary<int, Mob> clientLastAppliedHostAffectMobBySyncId = new();
        private readonly Dictionary<int, string> hostLastAppliedClientAffectPayloadBySyncId = new();

        // Affect payloads repeat heavily between state packets. Keep a small immutable-by-convention
        // cache; callers only enumerate the returned sets and never mutate them.
        private const int AffectPayloadParseCacheLimit = 256;

        private readonly Dictionary<string, HashSet<int>> _affectPayloadParseCache = new(StringComparer.Ordinal);
        private readonly Queue<string> _affectPayloadParseCacheOrder = new();

        // Affect ids that were actually created on the host from a client report. This prevents
        // a later client empty payload from pruning unrelated host/elite affects.
        private readonly Dictionary<Mob, HashSet<int>> hostClientOwnedAffectIdsByMob = new(ReferenceEqualityComparer.Instance);

        private readonly Dictionary<Mob, string> clientLastAppliedAnimPayloadByMob = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Mob, (string Group, double Frame)> clientLastForcedBossAnimByMob = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Mob, double> clientLastAnimationApplyFrameByMob = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, ParsedAnimPayload> parsedAnimPayloadCache = new(StringComparer.Ordinal);
        private readonly Dictionary<int, string> hostMobTypeBySyncId = new();
        private readonly Dictionary<int, HashSet<int>> hostClientInterestUsersBySyncId = new();
        private readonly Dictionary<int, HostMobSentState> hostLastSentMobStatesBySyncId = new();

        // Latest host simulation frame accepted for each client mob position. Steam move packets are
        // intentionally unreliable and may arrive out of order; older coordinates must never rewind
        // a mob after a newer state has already been applied. Guarded by Sync.
        private readonly Dictionary<int, double> clientLastAcceptedHostPositionFrameBySyncId = new();

        private double _lastHostActiveReliableKeyframeFrame = -99999.0;
        private int _lastHostActiveReliableKeyframeToken;
        private double _lastHostBossReliableKeyframeFrame = -99999.0;
        private int _lastHostBossReliableKeyframeToken;
        private double _lastHostAuthoritativeFullResyncFrame = -99999.0;
        private int _lastHostAuthoritativeFullResyncToken;
        private int _hostAuthoritativeBootstrapResyncsRemaining;
        private readonly List<Mob> _batchMobsScratch = new();
        private readonly List<NetNode.MobStateSnapshot> _batchSnapshotsScratch = new();
        private readonly List<PendingClientAffectApply> _clientAffectAppliesScratch = new();
        private readonly List<PendingHostStateApply> _hostStateAppliesScratch = new();
        private readonly List<NetNode.MobDraw> _drawsScratch = new();
        private readonly List<NetNode.MobMoveSnapshot> _moveSnapshotsScratch = new();
        private readonly HashSet<Mob> _usedTrackedMobsScratch = new(ReferenceEqualityComparer.Instance);

        // Incoming state/move lines can be chunked and several snapshots for the same sync id
        // may accumulate before one main-thread consume. Walk newest-to-oldest and use this set
        // so stale snapshots cannot overwrite a newer authoritative state. Guarded by Sync.
        private readonly HashSet<int> _latestPacketSyncIdsScratch = new();

        private readonly HashSet<int> clientAuthoritativeStateSeenSyncIds = new();
        private int suppressClientAffectDirtyDepth;
        private const string ExplicitEmptyStatePayloadMarker = "~";

        /// <summary>Thread-local reuse buffer for single-element string[] event arrays; avoids per-event GC allocation.</summary>
        [ThreadStatic]
        private static string[]? s_singleEventBuf;

        /// <summary>Thread-local reuse buffer for single-element MobEventUpdate[] arrays; avoids per-send GC allocation.</summary>
        [ThreadStatic]
        private static NetNode.MobEventUpdate[]? s_singleUpdateBuf;

        internal string[] SingleEvent(string ev)
        {
            var buf = s_singleEventBuf ??= new string[1];
            buf[0] = ev;
            return buf;
        }

        internal NetNode.MobEventUpdate[] SingleUpdate(NetNode.MobEventUpdate update)
        {
            var buf = s_singleUpdateBuf ??= new NetNode.MobEventUpdate[1];
            buf[0] = update;
            return buf;
        }

        private readonly struct HostMobSentState
        {
            public readonly double X;
            public readonly double Y;
            public readonly int Dir;
            public readonly int Life;
            public readonly int MaxLife;
            public readonly string AnimPayload;
            public readonly string Type;
            public readonly string StatePayload;

            public HostMobSentState(double x, double y, int dir, int life, int maxLife, string animPayload, string type, string statePayload)
            {
                X = x;
                Y = y;
                Dir = dir;
                Life = life;
                MaxLife = maxLife;
                AnimPayload = animPayload ?? string.Empty;
                Type = type ?? string.Empty;
                StatePayload = statePayload ?? string.Empty;
            }
        }

        private readonly struct PendingClientAffectApply
        {
            public readonly int SyncId;
            public readonly Mob Mob;
            public readonly string StatePayload;

            public PendingClientAffectApply(int syncId, Mob mob, string statePayload)
            {
                SyncId = syncId;
                Mob = mob;
                StatePayload = statePayload ?? string.Empty;
            }
        }

        private readonly struct PendingHostStateApply
        {
            public readonly int SyncId;
            public readonly Mob Mob;
            public readonly int Life;
            public readonly int MaxLife;
            public readonly int Dir;
            public readonly string StatePayload;

            public PendingHostStateApply(int syncId, Mob mob, int life, int maxLife, int dir, string statePayload)
            {
                SyncId = syncId;
                Mob = mob;
                Life = life;
                MaxLife = maxLife;
                Dir = dir;
                StatePayload = statePayload ?? string.Empty;
            }
        }

        private enum HostMobSyncPriority
        {
            Active,
            MidRange,
            Dormant
        }

        private readonly struct ClientDrawSentState
        {
            public readonly bool IsOutOfGame;
            public readonly bool IsOnScreen;

            public ClientDrawSentState(bool isOutOfGame, bool isOnScreen)
            {
                IsOutOfGame = isOutOfGame;
                IsOnScreen = isOnScreen;
            }
        }

        internal void ResetLevelLocked()
        {
            clientMobTargets.Clear();
            _freshMoves.Clear();
            _drift.Clear();
            DriftRepairs = 0;
            clientLastReportedMobLife.Clear();
            clientLastSentAffectPayloadBySyncId.Clear();
            clientLastSentDrawStateBySyncId.Clear();
            clientLastAppliedHostAffectPayloadBySyncId.Clear();
            clientLastAppliedHostAffectMobBySyncId.Clear();
            hostLastAppliedClientAffectPayloadBySyncId.Clear();
            hostClientOwnedAffectIdsByMob.Clear();
            clientLastAppliedAnimPayloadByMob.Clear();
            clientLastAnimationApplyFrameByMob.Clear();
            clientLastForcedBossAnimByMob.Clear();
            clientAuthoritativeStateSeenSyncIds.Clear();
            parsedAnimPayloadCache.Clear();
            hostMobTypeBySyncId.Clear();
            ClearHostClientInterestLocked();
            hostLastSentMobStatesBySyncId.Clear();
            clientLastAcceptedHostPositionFrameBySyncId.Clear();
            _lastHostActiveReliableKeyframeFrame = -99999.0;
            _lastHostActiveReliableKeyframeToken = 0;
            _lastHostBossReliableKeyframeFrame = -99999.0;
            _lastHostBossReliableKeyframeToken = 0;
            _lastHostAuthoritativeFullResyncFrame = -99999.0;
            _lastHostAuthoritativeFullResyncToken = 0;
            _hostAuthoritativeBootstrapResyncsRemaining = 0;
            _batchMobsScratch.Clear();
            _batchSnapshotsScratch.Clear();
            _clientAffectAppliesScratch.Clear();
            _hostStateAppliesScratch.Clear();
            _drawsScratch.Clear();
            _moveSnapshotsScratch.Clear();
            _usedTrackedMobsScratch.Clear();
            _latestPacketSyncIdsScratch.Clear();
            suppressClientAffectDirtyDepth = 0;
            ClearQueuedDirtyStateLocked();
        }

        internal void ForgetMobLocked(Mob mob)
        {
            clientMobTargets.Remove(mob);
            _freshMoves.Remove(mob);
            _drift.Remove(mob);
            clientLastReportedMobLife.Remove(mob);
            clientLastAppliedAnimPayloadByMob.Remove(mob);
            clientLastAnimationApplyFrameByMob.Remove(mob);
            clientLastForcedBossAnimByMob.Remove(mob);
        }

        internal void ForgetIdLocked(int syncId)
        {
            clientLastSentAffectPayloadBySyncId.Remove(syncId);
            clientLastSentDrawStateBySyncId.Remove(syncId);
            clientLastAppliedHostAffectPayloadBySyncId.Remove(syncId);
            clientLastAppliedHostAffectMobBySyncId.Remove(syncId);
            hostLastAppliedClientAffectPayloadBySyncId.Remove(syncId);
            hostMobTypeBySyncId.Remove(syncId);
            hostClientInterestUsersBySyncId.Remove(syncId);
            hostLastSentMobStatesBySyncId.Remove(syncId);
            hostObservedMobStatesBySyncId.Remove(syncId);
            hostDirtyFlagsBySyncId.Remove(syncId);
            hostDirtyQueuedSyncIds.Remove(syncId);
            clientAuthoritativeStateSeenSyncIds.Remove(syncId);
            clientObservedDrawStateBySyncId.Remove(syncId);
            clientDirtyFlagsBySyncId.Remove(syncId);
            clientDirtyQueuedSyncIds.Remove(syncId);
            hostLastSendFrameBySyncId.Remove(syncId);
            hostStatePayloadDirtySyncIds.Remove(syncId);
            clientDrawHeartbeatFrameBySyncId.Remove(syncId);
            clientLastAcceptedHostPositionFrameBySyncId.Remove(syncId);
        }

        internal void BeginBootstrapLocked(int trackedAfterRebuild, int generation)
        {
            // The client may finish level loading a few frames after the host. Queue initial
            // dirty states immediately, but also force short bootstrap full-resync bursts so
            // the next-level mob table cannot be missed by a single early packet/chunk.
            _hostAuthoritativeBootstrapResyncsRemaining = trackedAfterRebuild > 0
                ? HostAuthoritativeBootstrapResyncCount
                : 0;
            _lastHostBossReliableKeyframeFrame = -99999.0;
            _lastHostBossReliableKeyframeToken = generation;
            _lastHostAuthoritativeFullResyncFrame = -99999.0;
            _lastHostAuthoritativeFullResyncToken = generation;
        }

        internal int HostQueueCount => hostDirtyMobQueue.Count;
        internal int ClientQueueCount => clientDirtyMobQueue.Count;
        internal string DescribeQueuesLocked() => string.Create(CultureInfo.InvariantCulture,
            $"hostDirty={HostQueueCount}/{hostDirtyFlagsBySyncId.Count} clientDirty={ClientQueueCount}/{clientDirtyFlagsBySyncId.Count} moves={_moveSnapshotsScratch.Count} states={_batchSnapshotsScratch.Count}");

        internal bool TryGetTargetLocked(Mob mob, out ClientMobState target) => clientMobTargets.TryGetValue(mob, out target);
        internal void SetTargetLocked(Mob mob, ClientMobState target) => clientMobTargets[mob] = target;
        internal void ReportLifeLocked(Mob mob, int life) => clientLastReportedMobLife[mob] = life;
        internal bool TryGetReportedLifeLocked(Mob mob, out int life) => clientLastReportedMobLife.TryGetValue(mob, out life);
        internal void MarkAuthoritativeLocked(int id) => clientAuthoritativeStateSeenSyncIds.Add(id);
        internal void ForgetOwnedAffectsLocked(Mob mob) => hostClientOwnedAffectIdsByMob.Remove(mob);
        internal void SetHostTypeLocked(int id, string type) => hostMobTypeBySyncId[id] = type;
        internal bool TryGetHostTypeLocked(int id, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string type) =>
            hostMobTypeBySyncId.TryGetValue(id, out type);
    }
}
