using dc.en;
using dc.pr;
using Serilog;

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
    public partial class MobsSynchronization
    {
        private const long LoadedLevelCheckIntervalMs = 500;
        private const long LoadedLevelSettleMs = 1500;
        private const long LoadedLevelRetryMs = 10_000;
        private const int LoadedLevelMaxAttempts = 4;

        private static long s_nextLoadedLevelCheckMs;
        private static Level? s_loadedLevelCandidate;
        private static long s_loadedLevelCandidateSinceMs;
        private static int s_loadedLevelAttempts;

        private static void EnsureRegistryForLoadedLevel()
        {
            var now = Environment.TickCount64;
            if (now < s_nextLoadedLevelCheckMs)
                return;
            s_nextLoadedLevelCheckMs = now + LoadedLevelCheckIntervalMs;

            if (IsSyncQuiescedForTransition())
                return;

            Level? level;
            try { level = ModEntry.me?._level; }
            catch { level = null; }

            if (level == null)
            {
                s_loadedLevelCandidate = null;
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
                registered = s_levelIdentityReady && ReferenceEquals(currentLevel, level);
            }

            if (registered)
            {
                s_loadedLevelCandidate = null;
                return;
            }

            if (!ReferenceEquals(s_loadedLevelCandidate, level))
            {
                s_loadedLevelCandidate = level;
                s_loadedLevelCandidateSinceMs = now;
                s_loadedLevelAttempts = 0;
                return;
            }

            if (now - s_loadedLevelCandidateSinceMs < LoadedLevelSettleMs ||
                s_loadedLevelAttempts >= LoadedLevelMaxAttempts)
            {
                return;
            }

            if (!LevelHasSyncMobs(level))
            {
                // Nothing to track here (a passage, a hub): look again later rather than every tick.
                s_loadedLevelCandidateSinceMs = now + LoadedLevelRetryMs - LoadedLevelSettleMs;
                return;
            }

            s_loadedLevelAttempts++;
            s_loadedLevelCandidateSinceMs = now + LoadedLevelRetryMs - LoadedLevelSettleMs;

            Log.Information(
                "[MobSync] level {Level} was restored from a save and has no enemy registry; building it now (attempt {Attempt})",
                GetLevelTraceIdSafe(level),
                s_loadedLevelAttempts);

            // No HP multiplier pass here, unlike the generation path: the health in a save is the
            // health the enemies really had, already scaled when they were first created.
            RebuildMobArray(level);
        }

        private static bool LevelHasSyncMobs(Level level)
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
