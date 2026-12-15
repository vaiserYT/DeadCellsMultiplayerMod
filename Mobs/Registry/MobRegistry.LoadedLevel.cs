using dc.en;
using dc.pr;
using Serilog;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>
    /// Enemy sync for a level that was restored from a save instead of generated.
    /// </summary>
    /// <remarks>
    /// The enemy registry - the list both games agree on, and the ids the host hands out - is
    /// built when a level finishes generating (Level.entitiesPostCreate). A level that comes out
    /// of a save file is never generated: its entities are simply read back, that hook never
    /// runs, and the registry stays empty. After a co-op "Continue" a live session showed exactly
    /// that on BOTH machines: 42 enemies in the level, none tracked, none with an id. Nothing
    /// about them was sent or received for as long as the players stayed in that level.
    ///
    /// The registry is therefore also built from a level the local hero is standing in whenever
    /// that level has been left unregistered for a moment. A generated level registers itself
    /// well inside that moment, so this only ever acts on restored ones.
    /// </remarks>
    internal sealed partial class MobRegistry
    {
        private const long LoadedLevelCheckIntervalMs = 500;
        private const long LoadedLevelSettleMs = 1500;
        private const long LoadedLevelRetryMs = 10_000;
        private const int LoadedLevelMaxAttempts = 4;
        private long _nextLoadedLevelCheckMs;
        private Level? _loadedLevelCandidate;
        private long _loadedLevelCandidateSinceMs;
        private int _loadedLevelAttempts;

        internal void EnsureRegistryForLoadedLevel()
        {
            var now = Environment.TickCount64;
            if (now < _nextLoadedLevelCheckMs)
                return;
            _nextLoadedLevelCheckMs = now + LoadedLevelCheckIntervalMs;

            // A portal can restore a cached parent without an entitiesPostCreate event.
            // Wait for the exit and cinematic to finish before reusing its committed IDs.
            var paused = IsSyncQuiescedForTransition();
            if (paused && (!_returningFromPortal || MultiplayerModUI.LevelExit.LevelExitSync.TransitionInProgress))
                return;

            Level? level;
            try { level = ModEntry.me?._level; }
            catch { level = null; }

            if (level == null)
            {
                _loadedLevelCandidate = null;
                return;
            }

            // The registry describes the main level; a sub-room is covered by its parent.
            bool isSubLevel;
            try { isSubLevel = level.isSubLevel; }
            catch { isSubLevel = false; }
            if (isSubLevel)
                return;

            bool registered;
            lock (Sync)
            {
                // The hero and entitiesPostCreate can expose different Level wrappers.
                // Rebuilding a committed registry here reassigns every host NetId without
                // changing the wire generation. The client then retains the old bindings.
                // Disposal clears identity readiness even when a restart reuses the seed.
                registered = _levelIdentityReady && (ReferenceEquals(currentLevel, level) ||
                    (currentLevel != null && trackedMobs.Count > 0 && IsLevelIdentityReadyLocked(level)));
            }

            if (paused)
            {
                if (!registered || level.game?.curCine != null) return;
                _syncQuiescedUntilTicks = 0;
                _returningFromPortal = false;
                Log.Information("[MobSync] resumed on cached parent after portal return");
            }

            if (registered)
            {
                _loadedLevelCandidate = null;
                return;
            }

            if (!ReferenceEquals(_loadedLevelCandidate, level))
            {
                _loadedLevelCandidate = level;
                _loadedLevelCandidateSinceMs = now;
                _loadedLevelAttempts = 0;
                return;
            }

            if (now - _loadedLevelCandidateSinceMs < LoadedLevelSettleMs ||
                _loadedLevelAttempts >= LoadedLevelMaxAttempts)
            {
                return;
            }

            if (!LevelHasSyncMobs(level))
            {
                // Nothing to track here (a passage, a hub): look again later rather than every tick.
                _loadedLevelCandidateSinceMs = now + LoadedLevelRetryMs - LoadedLevelSettleMs;
                return;
            }

            _loadedLevelAttempts++;
            _loadedLevelCandidateSinceMs = now + LoadedLevelRetryMs - LoadedLevelSettleMs;

            Log.Information(
                "[MobSync] level {Level} was restored from a save and has no enemy registry; building it now (attempt {Attempt})",
                GetLevelTraceIdSafe(level),
                _loadedLevelAttempts);

            // No HP multiplier pass here, unlike the generation path: the health in a save is the
            // health the enemies really had, already scaled when they were first created.
            RebuildMobArray(level);
        }

        private bool LevelHasSyncMobs(Level level)
        {
            try
            {
                var entities = level.entities;
                if (entities == null)
                    return false;

                for (var i = 0; i < entities.length; i++)
                {
                    if (entities.getDyn(i) is Mob mob && IsSyncMob(mob))
                        return true;
                }
            }
            catch
            {
            }

            return false;
        }
    }
}
