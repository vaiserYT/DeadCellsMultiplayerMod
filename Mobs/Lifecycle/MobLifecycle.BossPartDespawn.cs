using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobLifecycle
    {
        // Host-side despawn detection for boss-OWNED transient parts (Death's thrown scythe,
        // giant projectiles, spawner shots, etc.). The sync layer streams state for entities that
        // appear and never sends an explicit per-entity removal, so when such a part vanishes on
        // the host the client keeps rendering its copy until a NEW attack recycles the sync id.
        // That is exactly the "Death scythe spins on the arena until Death repeats the attack"
        // report. We watch the parts we were tracking and, when one is gone on the host, send the
        // authoritative MOBDIE the client already knows how to apply (it retires the ghost via the
        // mob's own update cycle).
        //
        // Scope guards keep this conservative:
        //   * Boss-owned PARTS only (IsBossRelatedEntity by type), never the encounter boss itself
        //     — real boss death keeps its dedicated authoritative path.
        //   * Only parts we positively saw alive last tick, so nothing is invented.
        //   * Absence is confirmed for two consecutive host ticks before emitting, so a one-frame
        //     registry gap during a rebuild cannot produce a spurious kill.

        private readonly Dictionary<int, BossPartWatchEntry> _hostBossPartWatch =
            new();

        private readonly struct BossPartWatchEntry
        {
            public BossPartWatchEntry(double x, double y, int generation, string type, int missingTicks)
            {
                X = x;
                Y = y;
                Generation = generation;
                Type = type;
                MissingTicks = missingTicks;
            }

            public double X { get; }
            public double Y { get; }
            public int Generation { get; }
            public string Type { get; }
            public int MissingTicks { get; }
        }

        private const int BossPartDespawnConfirmTicks = 2;

        internal void ScanHostBossPartDespawns(NetNode net)
        {
            if (net == null || !IsHost(net))
                return;
            if (session.Registry.IsSyncQuiescedForTransition())
                return;

            _bossPartSeenScratch.Clear();

            int identityToken;
            if (!session.Registry.TryGetCurrentLevelIdentityToken(out identityToken))
                identityToken = 0;

            lock (Sync)
            {
                // 1. Record every currently-live tracked boss-owned part by sync id.
                for (var i = 0; i < session.Registry.Count; i++)
                {
                    var mob = session.Registry.Mobs[i];
                    if (mob == null)
                        continue;

                    bool alive;
                    try { alive = !mob.destroyed && mob.life > 0; }
                    catch { continue; }
                    if (!alive)
                        continue;

                    // Owned parts only — never the encounter boss (its death is authoritative).
                    if (!IsBossOwnedTransientPart(mob))
                        continue;

                    if (!session.Registry.TryGetMappedIdLocked(mob, out var syncId) || syncId < 0)
                        continue;

                    double x, y;
                    try { x = GetWorldX(mob); y = GetWorldY(mob); }
                    catch { x = 0.0; y = 0.0; }

                    var type = SafePartType(mob);
                    _bossPartSeenScratch.Add(syncId);
                    _hostBossPartWatch[syncId] = new BossPartWatchEntry(x, y, identityToken, type, 0);
                }

                // 2. Any watched part not seen this tick is a despawn candidate. Confirm across
                //    BossPartDespawnConfirmTicks ticks, then emit MOBDIE and drop the watch entry.
                _bossPartDespawnScratch.Clear();
                foreach (var kvp in _hostBossPartWatch)
                {
                    if (_bossPartSeenScratch.Contains(kvp.Key))
                        continue;

                    var entry = kvp.Value;
                    var missing = entry.MissingTicks + 1;
                    if (missing >= BossPartDespawnConfirmTicks)
                        _bossPartDespawnScratch.Add(kvp.Key);
                    else
                        _hostBossPartWatch[kvp.Key] = new BossPartWatchEntry(
                            entry.X, entry.Y, entry.Generation, entry.Type, missing);
                }

                for (var i = 0; i < _bossPartDespawnScratch.Count; i++)
                {
                    var syncId = _bossPartDespawnScratch[i];
                    if (_hostBossPartWatch.TryGetValue(syncId, out var entry))
                    {
                        _hostBossPartDespawnSendScratch.Add(entry);
                        _hostBossPartDespawnSendIdScratch.Add(syncId);
                        _hostBossPartWatch.Remove(syncId);
                    }
                }
            }

            // 3. Send outside the lock — SendMobDie touches the network layer.
            for (var i = 0; i < _hostBossPartDespawnSendIdScratch.Count; i++)
            {
                var syncId = _hostBossPartDespawnSendIdScratch[i];
                var entry = _hostBossPartDespawnSendScratch[i];
                try
                {
                    net.SendMobDie(syncId, entry.X, entry.Y, entry.Generation, entry.Type);
                    if (BossSyncDiag.Enabled)
                        Log.Information(
                            "[MobSync] boss-owned part despawn -> MOBDIE syncId={SyncId} type={Type}",
                            syncId,
                            entry.Type);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[MobSync] boss part despawn send failed syncId={SyncId}", syncId);
                }
            }

            _hostBossPartDespawnSendScratch.Clear();
            _hostBossPartDespawnSendIdScratch.Clear();
        }

        private bool IsBossOwnedTransientPart(Mob mob)
        {
            if (mob == null)
                return false;

            // Live identity check first: the encounter boss reference can move between phase
            // rebuilds, so it must never be memoized.
            try
            {
                var level = mob._level;
                if (level != null && ReferenceEquals(level.boss, mob))
                    return false;
            }
            catch
            {
                return false;
            }

            // Type-based verdict is memoized: this scan runs every frame over all tracked mobs
            // and the verdict depends only on the (immutable) runtime type — the string
            // signature + IsBossRelatedEntity token scan per mob per frame was pure waste.
            if (_bossPartVerdictCache.TryGetValue(mob, out var cached))
                return cached.Value;

            bool verdict;
            try
            {
                // Never the encounter boss itself.
                verdict = !BossSyncHelpers.IsBossEncounterCombatant(mob) &&
                          IsBossRelatedEntity(SafePartType(mob));
            }
            catch
            {
                verdict = false;
            }

            _bossPartVerdictCache.AddOrUpdate(mob, new System.Runtime.CompilerServices.StrongBox<bool>(verdict));
            return verdict;
        }

        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob, System.Runtime.CompilerServices.StrongBox<bool>> _bossPartVerdictCache = new();

        private string SafePartType(Mob mob)
        {
            try { return BuildMobStateTypeSignature(mob); }
            catch { return string.Empty; }
        }

        /// <summary>
        /// Clears the boss-part despawn watch. Call from the level reset path, which already holds
        /// <see cref="Sync"/>.
        /// </summary>
        private void ResetHostBossPartWatchLocked()
        {
            _hostBossPartWatch.Clear();
        }

        private readonly HashSet<int> _bossPartSeenScratch = new();
        private readonly List<int> _bossPartDespawnScratch = new();
        private readonly List<BossPartWatchEntry> _hostBossPartDespawnSendScratch = new();
        private readonly List<int> _hostBossPartDespawnSendIdScratch = new();
    }
}
