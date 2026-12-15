using dc.en;
using dc.pr;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobRegistry
    {
        internal double GetCurrentFrame(Mob? mob)
        {
            try
            {
                var level = mob?._level ?? currentLevel;
                if (level != null)
                    return level.ftime;
            }
            catch
            {
            }

            return 0.0;
        }

        private bool TryGetAuthoritativeGameplayLevel(out Level? level, out string source)
        {
            level = null;
            source = string.Empty;

            try
            {
                var localHero = ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance;
                var heroLevel = localHero?._level;
                if (heroLevel != null)
                {
                    level = heroLevel;
                    source = "hero";
                    return true;
                }
            }
            catch
            {
            }

            try
            {
                var game = dc.pr.Game.Class.ME;
                var currentGameLevel = game?.curLevel;
                if (currentGameLevel != null)
                {
                    level = currentGameLevel;
                    source = "game";
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private bool DoesLevelMatchIdentity(Level? candidateLevel, int candidateIdentityToken, Level? authoritativeLevel)
        {
            if (candidateLevel == null || authoritativeLevel == null || candidateIdentityToken <= 0)
                return false;

            if (ReferenceEquals(candidateLevel, authoritativeLevel))
                return true;

            var candidateLevelId = GetLevelTraceIdSafe(candidateLevel);
            var authoritativeLevelId = GetLevelTraceIdSafe(authoritativeLevel);
            if (!string.IsNullOrEmpty(candidateLevelId) &&
                !string.IsNullOrEmpty(authoritativeLevelId) &&
                !string.Equals(candidateLevelId, authoritativeLevelId, StringComparison.Ordinal))
            {
                return false;
            }

            var authoritativeIdentityToken = ComputeLevelIdentityToken(authoritativeLevel);
            return authoritativeIdentityToken > 0 && authoritativeIdentityToken == candidateIdentityToken;
        }

        private bool DoesStoredIdentityMatchLevel(string storedLevelId, int storedIdentityToken, Level? authoritativeLevel)
        {
            if (authoritativeLevel == null ||
                storedIdentityToken <= 0 ||
                string.IsNullOrEmpty(storedLevelId))
            {
                return false;
            }

            var authoritativeLevelId = GetLevelTraceIdSafe(authoritativeLevel);
            if (string.IsNullOrEmpty(authoritativeLevelId) ||
                !string.Equals(storedLevelId, authoritativeLevelId, StringComparison.Ordinal))
            {
                return false;
            }

            var authoritativeIdentityToken = ComputeLevelIdentityToken(authoritativeLevel);
            return authoritativeIdentityToken > 0 && authoritativeIdentityToken == storedIdentityToken;
        }

        private bool TryGetTrackedWeakReferenceTargetLocked(WeakReference<Level>? reference, out Level? level)
        {
            level = null;
            return reference != null &&
                   reference.TryGetTarget(out level) &&
                   level != null;
        }

        private string GetLastResetLevelRuntimeKeyLocked()
        {
            return TryGetTrackedWeakReferenceTargetLocked(_lastResetLevelRef, out var level)
                ? GetLevelRuntimeKey(level)
                : string.Empty;
        }

        private string GetLastCommittedLevelRuntimeKeyLocked()
        {
            return TryGetTrackedWeakReferenceTargetLocked(_lastCommittedLevelRef, out var level)
                ? GetLevelRuntimeKey(level)
                : string.Empty;
        }

        private void RememberCommittedRebuildLocked(Level? level, int identityToken, int trackedCount)
        {
            _lastCommittedLevelRef = level == null ? null : new WeakReference<Level>(level);
            _lastCommittedLevelId = GetLevelTraceIdSafe(level);
            _lastCommittedIdentityToken = identityToken;
            _lastCommittedTrackedCount = trackedCount;
            _lastIgnoredDuplicateLevelId = string.Empty;
            _lastIgnoredDuplicateIdentityToken = 0;
        }

        private bool ShouldIgnoreCommittedIdentityEntitiesPostCreateLocked(Level? level, int candidateIdentityToken)
        {
            if (level == null ||
                candidateIdentityToken <= 0 ||
                !_levelIdentityReady ||
                currentLevel == null ||
                trackedMobs.Count <= 0)
            {
                return false;
            }

            var candidateLevelId = GetLevelTraceIdSafe(level);
            if (string.IsNullOrEmpty(candidateLevelId))
                return false;

            var currentLevelId = GetLevelTraceIdSafe(currentLevel);
            if (!string.Equals(currentLevelId, candidateLevelId, StringComparison.Ordinal))
                return false;

            if (_levelIdentityToken != candidateIdentityToken)
                return false;

            return _lastCommittedIdentityToken == candidateIdentityToken &&
                   _lastCommittedTrackedCount > 0 &&
                   string.Equals(_lastCommittedLevelId, candidateLevelId, StringComparison.Ordinal);
        }

        private bool TryIgnoreCommittedIdentityEntitiesPostCreate(Level? level)
        {
            var candidateIdentityToken = ComputeLevelIdentityToken(level);
            var levelId = GetLevelTraceIdSafe(level);
            var levelKey = GetLevelRuntimeKey(level);
            var entityCount = GetEntityCountSafe(level);
            var role = MobSyncNetRoleForTrace(LobbySession.NetRef);
            var trackedCurrent = 0;
            var currentLevelKey = string.Empty;
            var shouldLog = false;

            lock (Sync)
            {
                if (!ShouldIgnoreCommittedIdentityEntitiesPostCreateLocked(level, candidateIdentityToken))
                    return false;

                trackedCurrent = trackedMobs.Count;
                currentLevelKey = GetLevelRuntimeKey(currentLevel);
                shouldLog = _lastIgnoredDuplicateIdentityToken != candidateIdentityToken ||
                            !string.Equals(_lastIgnoredDuplicateLevelId, levelId, StringComparison.Ordinal);
                if (shouldLog)
                {
                    _lastIgnoredDuplicateIdentityToken = candidateIdentityToken;
                    _lastIgnoredDuplicateLevelId = levelId;
                }
            }

            if (shouldLog)
            {
                MobSyncTrace.LogEntitiesPostCreateDuplicateIgnored(
                    role,
                    levelId,
                    levelKey,
                    entityCount,
                    trackedCurrent,
                    candidateIdentityToken,
                    currentLevelKey);
            }

            return true;
        }

        internal bool TryGetCurrentLevelIdentityToken(out int identityToken)
        {
            lock (Sync)
            {
                return TryGetCurrentLevelIdentityTokenLocked(out identityToken);
            }
        }

        internal bool TryGetCurrentLevelIdentityTokenLocked(out int identityToken)
        {
            identityToken = _levelIdentityToken;
            return _levelIdentityReady &&
                   currentLevel != null &&
                   identityToken > 0;
        }

        internal bool IsPacketGenerationCurrentLocked(int packetGeneration)
        {
            return packetGeneration > 0 &&
                   TryGetCurrentLevelIdentityTokenLocked(out var currentGeneration) &&
                   packetGeneration == currentGeneration;
        }

        internal bool ShouldAcceptPacketGenerationLocked(int packetGeneration, ref int rejectedCount, ref int rejectedGeneration)
        {
            if (IsPacketGenerationCurrentLocked(packetGeneration))
                return true;

            rejectedCount++;
            if (rejectedGeneration == 0)
                rejectedGeneration = packetGeneration;
            return false;
        }

        internal void LogRejectedPacketGeneration(string context, int rejectedCount, int rejectedGeneration)
        {
            if (rejectedCount <= 0)
                return;

            int currentGeneration;
            lock (Sync)
            {
                currentGeneration = _levelIdentityToken;
            }

            MobSyncTrace.LogPacketGenerationRejected(context, rejectedGeneration, currentGeneration, rejectedCount);
        }

        private int ComputeLevelIdentityToken(Level? level)
        {
            if (level == null)
                return 0;

            const uint offset = 2166136261;
            const uint prime = 16777619;
            var hash = offset;

            try
            {
                AppendStableHash(ref hash, level.map?.id?.ToString());
            }
            catch
            {
            }

            try
            {
                var mapSeed = level.map?.seed ?? 0.0;
                var seedBits = BitConverter.DoubleToInt64Bits(mapSeed);
                hash ^= (uint)(seedBits & uint.MaxValue);
                hash *= prime;
                hash ^= (uint)((seedBits >> 32) & uint.MaxValue);
                hash *= prime;
            }
            catch
            {
            }

            var token = (int)(hash & 0x7fffffff);
            return token == 0 ? 1 : token;
        }

        private void AppendStableHash(ref uint hash, string? value)
        {
            if (string.IsNullOrEmpty(value))
                return;

            const uint prime = 16777619;
            for (int i = 0; i < value.Length; i++)
            {
                hash ^= value[i];
                hash *= prime;
            }
        }
    }
}
