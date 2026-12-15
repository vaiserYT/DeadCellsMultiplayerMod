using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using dc.en;
using dc.pr;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobRegistry
    {
        private readonly MobSyncSession session;
        private object Sync => session.Sync;

        internal MobRegistry(MobSyncSession session) => this.session = session;

        private readonly List<Mob> trackedMobs = new();
        private readonly Dictionary<Mob, int> trackedMobIndices = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<int, Mob> IdToMob = new();
        private readonly Dictionary<Mob, int> MobToId = new(ReferenceEqualityComparer.Instance);

        private sealed class MobSyncAlias
        {
            public int SyncId;
            public int Generation;
        }

        private ConditionalWeakTable<Mob, MobSyncAlias> _mobSyncAliases = new();

        /// <summary>
        /// Host NetId allocator. Starts at 1 so wire Index 0 stays a reserved "none/invalid" sentinel
        /// and cannot be reintroduced by ghost-echo / hit-fallback rebinds after the owning mob dies.
        /// </summary>
        private int nextRuntimeSyncId = 1;

        /// <summary>
        /// Client-side dormant tombstone: metadata-only memory of a host-owned sync id whose local
        /// replica was removed WITHOUT a host-confirmed death. Kept only on the client. When a later
        /// host packet (state/hit) misses every resolver, the tombstone lets the client recreate the
        /// replica from the host's own push data instead of silently dropping it forever. Never holds
        /// a Mob reference; never survives an authoritative MOBDIE, level reset, or generation change.
        /// </summary>
        private sealed class ClientMobTombstone
        {
            public int SyncId;
            public int Generation;
            public string Type = string.Empty;
            public double X;
            public double Y;
            public double CreatedFrame;
            public double LastSeenFrame;
            public double LastRecreateAttemptFrame = -99999.0;
            public int RecreateFailCount;
        }

        private readonly Dictionary<int, ClientMobTombstone> _clientMobTombstonesBySyncId = new();
        private int _diagTombstoneLookups;
        private int _diagTombstoneHits;
        private int _diagResolveFails;
        private int _diagHitResolveFails;
        private int _diagMissingSyncPackets;
        private double _diagLastPerfFlushFrame = -99999.0;
        private double _diagLastResolveFailLogFrame = -99999.0;
        private int _diagLastResolveFailSyncId;
        private Level? currentLevel;
        private bool _levelIdentityReady;
        private int _levelIdentityGeneration;
        private int _levelIdentityToken;
        private WeakReference<Level>? _lastResetLevelRef;
        private string _lastResetLevelId = string.Empty;
        private int _lastResetIdentityToken;
        private int _lastResetTrackedCount;
        private WeakReference<Level>? _lastCommittedLevelRef;
        private string _lastCommittedLevelId = string.Empty;
        private int _lastCommittedIdentityToken;
        private int _lastCommittedTrackedCount;
        private string _lastIgnoredDuplicateLevelId = string.Empty;
        private int _lastIgnoredDuplicateIdentityToken;
        private string _lastResetReason = string.Empty;
        private readonly HashSet<Mob> _validationSeenMobsScratch = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<int> _validationSeenSyncIdsScratch = new();
        private bool _trackedMobValidationPending = true;

        /// <summary>Per-type eligibility cache so IsSyncMob never allocates a string on the hot per-frame path.</summary>
        private readonly ConcurrentDictionary<System.Type, bool> _syncMobTypeCache = new();

        private readonly List<Mob> initialSyncMobs = new();

        // Read-only views for synchronous scans. The caller holds the session gate.
        internal IReadOnlyList<Mob> Mobs => trackedMobs;
        internal int Count => trackedMobs.Count;
        internal int MappedCount => MobToId.Count;
        internal Level? CurrentLevel => currentLevel;
        internal int Generation => _levelIdentityToken;
        internal int NextId => nextRuntimeSyncId;
        internal int TombstoneCount => _clientMobTombstonesBySyncId.Count;
        internal bool QuiescePending => _syncQuiescedUntilTicks != 0;
        internal int ResolveFailures => _diagResolveFails;
        internal int HitResolveFailures => _diagHitResolveFails;
        internal int MissingPackets => _diagMissingSyncPackets;

        internal void RecordMissingPacket() => _diagMissingSyncPackets++;
        internal void RecordHitResolveFailure() => _diagHitResolveFails++;

        // Raw lookups never allocate an ID or repair a binding.
        internal bool TryGetMappedIdLocked(Mob mob, out int id) => MobToId.TryGetValue(mob, out id);
        internal bool TryGetMappedMobLocked(int id, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out Mob mob) =>
            IdToMob.TryGetValue(id, out mob);
    }
}
