using System.Runtime.CompilerServices;
using dc.en;
using dc.pr;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobRegistry
    {
        private bool RebuildMobArray(Level? level)
        {
            var candidateIdentityToken = ComputeLevelIdentityToken(level);
            var candidateEntityCount = 0;
            var candidateTrackedMobs = new List<Mob>();
            var role = MobSyncNetRoleForTrace(LobbySession.NetRef);
            var levelId = GetLevelTraceIdSafe(level);
            var levelKey = GetLevelRuntimeKey(level);
            if (level?.entities != null)
            {
                var entities = level.entities;
                candidateEntityCount = entities.length;
                if (candidateIdentityToken > 0)
                {
                    for (int i = 0; i < entities.length; i++)
                    {
                        var mob = entities.getDyn(i) as Mob;
                        if (mob == null || !IsSyncMob(mob))
                            continue;

                        candidateTrackedMobs.Add(mob);
                    }
                }
            }

            var trackedBeforeReset = 0;
            var trackedAfterRebuild = 0;
            var rebuildAccepted = false;
            var generationAfterRebuild = 0;
            var rejectionReason = string.Empty;
            var currentIdentityTokenBefore = 0;
            var currentIdentityReadyBefore = false;
            var currentLevelKeyBefore = string.Empty;
            var lastResetLevelKeyBefore = string.Empty;
            var lastResetTrackedCountBefore = 0;
            var lastResetIdentityTokenBefore = 0;
            var lastCommittedLevelKeyBefore = string.Empty;
            var lastCommittedTrackedCountBefore = 0;
            var lastCommittedIdentityTokenBefore = 0;
            var baselineTrackedCount = 0;
            var baselineSource = string.Empty;
            var lastResetReasonBefore = string.Empty;
            lock (Sync)
            {
                trackedBeforeReset = trackedMobs.Count;
                currentIdentityTokenBefore = _levelIdentityToken;
                currentIdentityReadyBefore = _levelIdentityReady;
                currentLevelKeyBefore = GetLevelRuntimeKey(currentLevel);
                lastResetLevelKeyBefore = GetLastResetLevelRuntimeKeyLocked();
                lastResetTrackedCountBefore = _lastResetTrackedCount;
                lastResetIdentityTokenBefore = _lastResetIdentityToken;
                lastCommittedLevelKeyBefore = GetLastCommittedLevelRuntimeKeyLocked();
                lastCommittedTrackedCountBefore = _lastCommittedTrackedCount;
                lastCommittedIdentityTokenBefore = _lastCommittedIdentityToken;
                lastResetReasonBefore = _lastResetReason;
                if (!ShouldAcceptRebuildCandidateLocked(
                        level,
                        candidateIdentityToken,
                        candidateEntityCount,
                        candidateTrackedMobs.Count,
                        out rejectionReason,
                        out baselineTrackedCount,
                        out baselineSource))
                {
                    trackedAfterRebuild = trackedMobs.Count;
                    generationAfterRebuild = _levelIdentityGeneration;
                }
                else
                {
                    ResetMobTrackingLocked("rebuild_prepare");
                    currentLevel = level;
                    // Host-owned NetIds: only the host assigns identity. Clients track unbound
                    // locals and bind from MOBREG / first authoritative state (type + spawn).
                    AssignHostNetIdsForRebuildLocked(candidateTrackedMobs);

                    trackedAfterRebuild = trackedMobs.Count;
                    _levelIdentityToken = candidateIdentityToken;
                    session.Lifecycle.BeginGenerationLocked(candidateIdentityToken);
                    _levelIdentityReady = level != null && _levelIdentityToken > 0;
                    if (_levelIdentityReady)
                        _levelIdentityGeneration++;

                    generationAfterRebuild = _levelIdentityGeneration;
                    rebuildAccepted = true;
                    RememberCommittedRebuildLocked(level, candidateIdentityToken, trackedAfterRebuild);
                    ValidateTrackedIntegrityLocked("rebuild");
                }
            }

            if (rebuildAccepted && level != null && LobbySession.NetRef?.IsAlive == true)
            {
                var baseline = WorldBaseline.Capture(level, candidateTrackedMobs, out var rows);
                lock (Sync)
                {
                    if (generationAfterRebuild == _levelIdentityGeneration && ReferenceEquals(level, currentLevel))
                    {
                        _world = baseline;
                        _initialRows = rows;
                    }
                }
            }

            MobSyncTrace.LogRebuildCandidate(
                role,
                levelId,
                levelKey,
                candidateEntityCount,
                candidateTrackedMobs.Count,
                candidateIdentityToken,
                trackedBeforeReset,
                currentIdentityTokenBefore,
                currentLevelKeyBefore,
                lastResetLevelKeyBefore,
                lastResetTrackedCountBefore,
                lastResetIdentityTokenBefore,
                lastCommittedLevelKeyBefore,
                lastCommittedTrackedCountBefore,
                lastCommittedIdentityTokenBefore,
                lastResetReasonBefore);

            MobSyncTrace.LogRebuildDecision(
                role,
                levelId,
                levelKey,
                rebuildAccepted ? "accepted" : "rejected",
                rejectionReason,
                trackedBeforeReset,
                trackedAfterRebuild,
                candidateEntityCount,
                candidateTrackedMobs.Count,
                baselineTrackedCount,
                baselineSource,
                currentIdentityReadyBefore,
                currentIdentityTokenBefore,
                candidateIdentityToken,
                currentLevelKeyBefore,
                lastResetLevelKeyBefore,
                lastCommittedLevelKeyBefore,
                lastResetReasonBefore);

            if (!rebuildAccepted)
            {
                MobSyncTrace.LogRebuildRejected(
                    rejectionReason,
                    role,
                    levelId,
                    trackedBeforeReset,
                    candidateEntityCount,
                    candidateTrackedMobs.Count,
                    currentIdentityTokenBefore,
                    candidateIdentityToken);
                return false;
            }

            lock (Sync)
            {
                initialSyncMobs.Clear();
                initialSyncMobs.AddRange(trackedMobs);
            }

            var minSyncId = -1;
            var maxSyncId = -1;
            var registryCount = 0;
            lock (Sync)
            {
                foreach (var pair in MobToId)
                {
                    if (pair.Value <= 0)
                        continue;
                    registryCount++;
                    if (minSyncId < 0 || pair.Value < minSyncId)
                        minSyncId = pair.Value;
                    if (pair.Value > maxSyncId)
                        maxSyncId = pair.Value;
                }
            }

            MobSyncTrace.LogRegistryRebuild(
                role,
                levelId,
                trackedBeforeReset,
                trackedAfterRebuild,
                registryCount,
                minSyncId,
                maxSyncId,
                nextRuntimeSyncId,
                generationAfterRebuild,
                _levelIdentityToken);
            MobSyncTrace.LogRebuildCommit(
                role,
                levelId,
                levelKey,
                trackedAfterRebuild,
                registryCount,
                generationAfterRebuild,
                _levelIdentityToken);
            Tools.GameTrace.Event(
                "mob",
                "registry rebuilt role={Role} level={Level} tracked={Tracked} generation={Gen} nextSyncId={Next}",
                role,
                levelId,
                trackedAfterRebuild,
                generationAfterRebuild,
                nextRuntimeSyncId);

            lock (Sync)
            {
                session.Replication.BeginBootstrapLocked(trackedAfterRebuild, _levelIdentityToken);
            }

            ClearSyncQuiesceAfterRebuild();
            QueueHostMobRegistryAfterRebuild();

            for (int i = 0; i < initialSyncMobs.Count; i++)
                session.Replication.QueueInitialMobSync(initialSyncMobs[i]);

            initialSyncMobs.Clear();
            return true;
        }

        private bool ShouldAcceptRebuildCandidateLocked(
            Level? level,
            int candidateIdentityToken,
            int candidateEntityCount,
            int candidateTrackedCount,
            out string reason,
            out int baselineTrackedCount,
            out string baselineSource)
        {
            baselineTrackedCount = 0;
            baselineSource = string.Empty;

            if (level == null)
            {
                reason = "level_null";
                return false;
            }

            if (level.entities == null)
            {
                reason = "entities_missing";
                return false;
            }

            if (candidateIdentityToken <= 0)
            {
                reason = "identity_invalid";
                return false;
            }

            if (trackedMobs.Count > 0 && candidateTrackedCount <= 0)
            {
                reason = "replace_empty";
                return false;
            }

            var candidateLevelId = GetLevelTraceIdSafe(level);
            var currentLevelId = GetLevelTraceIdSafe(currentLevel);
            var sameIdentity = currentLevel != null &&
                               _levelIdentityReady &&
                               _levelIdentityToken > 0 &&
                               _levelIdentityToken == candidateIdentityToken &&
                               string.Equals(currentLevelId, candidateLevelId, StringComparison.Ordinal);
            var sameLastCommittedIdentity = _lastCommittedIdentityToken > 0 &&
                                            _lastCommittedIdentityToken == candidateIdentityToken &&
                                            string.Equals(_lastCommittedLevelId, candidateLevelId, StringComparison.Ordinal);
            var replacingExplicitlyDisposedSameIdentityLevel =
                sameLastCommittedIdentity &&
                trackedMobs.Count == 0 &&
                !_levelIdentityReady &&
                currentLevel == null &&
                candidateTrackedCount > 0 &&
                (string.Equals(_lastResetReason, "level_dispose_before_orig", StringComparison.Ordinal) ||
                 string.Equals(_lastResetReason, "level_dispose_after_orig", StringComparison.Ordinal));

            if (sameIdentity && trackedMobs.Count > 0)
            {
                baselineTrackedCount = trackedMobs.Count;
                baselineSource = "live";
            }
            else if (sameLastCommittedIdentity &&
                     _lastCommittedTrackedCount > 0 &&
                     !replacingExplicitlyDisposedSameIdentityLevel)
            {
                baselineTrackedCount = _lastCommittedTrackedCount;
                baselineSource = "last_commit";
            }
            else if (replacingExplicitlyDisposedSameIdentityLevel)
            {
                // Boss-cell/main-level replacement can intentionally dispose the old Level
                // and rebuild the same run/level identity with a different native Level object.
                // The old last-commit count is not a valid completeness baseline here; rejecting
                // this first non-empty registry leaves the client at zero tracked mobs forever.
                baselineTrackedCount = 0;
                baselineSource = "disposed_same_identity_replacement";
            }

            if (TryGetAuthoritativeGameplayLevel(out var authoritativeLevel, out _))
            {
                var candidateMatchesAuthoritative =
                    DoesLevelMatchIdentity(level, candidateIdentityToken, authoritativeLevel);
                var currentMatchesAuthoritative =
                    DoesLevelMatchIdentity(currentLevel, _levelIdentityToken, authoritativeLevel);
                var lastCommittedMatchesAuthoritative =
                    DoesStoredIdentityMatchLevel(_lastCommittedLevelId, _lastCommittedIdentityToken, authoritativeLevel);

                var authoritativeBaselineTrackedCount = 0;
                var authoritativeBaselineSource = string.Empty;
                if (currentMatchesAuthoritative && trackedMobs.Count > 0)
                {
                    authoritativeBaselineTrackedCount = trackedMobs.Count;
                    authoritativeBaselineSource = "live_authoritative";
                }
                else if (lastCommittedMatchesAuthoritative &&
                         _lastCommittedTrackedCount > 0 &&
                         !replacingExplicitlyDisposedSameIdentityLevel)
                {
                    authoritativeBaselineTrackedCount = _lastCommittedTrackedCount;
                    authoritativeBaselineSource = "last_commit_authoritative";
                }

                if (authoritativeBaselineTrackedCount > baselineTrackedCount)
                {
                    baselineTrackedCount = authoritativeBaselineTrackedCount;
                    baselineSource = authoritativeBaselineSource;
                }

                // Do not let a side/stale level replace the live gameplay combat level with an empty tracked set.
                if (authoritativeBaselineTrackedCount > 0 &&
                    !candidateMatchesAuthoritative &&
                    candidateTrackedCount <= 0)
                {
                    reason = "non_active_level_rebuild";
                    return false;
                }
            }

            if (replacingExplicitlyDisposedSameIdentityLevel)
            {
                if (candidateEntityCount <= 0)
                {
                    reason = "disposed_same_identity_entities_empty";
                    return false;
                }

                reason = "accepted_disposed_same_identity_replacement";
                return true;
            }

            if (baselineTrackedCount > 0)
            {
                if (candidateTrackedCount <= 0)
                {
                    reason = "same_identity_empty";
                    return false;
                }

                if (candidateTrackedCount < baselineTrackedCount)
                {
                    reason = "same_identity_partial";
                    return false;
                }

                if (candidateEntityCount <= 0)
                {
                    reason = "same_identity_entities_empty";
                    return false;
                }
            }

            reason = "accepted";
            return true;
        }

        private int AddTrackedMobLocked(Mob mob)
        {
            if (mob == null)
                return -1;

            var existingIndex = FindTrackedMobIndexLocked(mob);
            if (existingIndex >= 0)
                return existingIndex;

            var hasId = TryGetMobSyncId(mob, out var syncId) && syncId > 0;
            if (hasId && TryGetTrackedMobBySyncIdLocked(syncId, out var existingMob) && existingMob != null)
            {
                existingIndex = FindExactTrackedMobIndexLocked(existingMob);
                if (existingIndex < 0)
                {
                    LogRemoveAttemptLocked(existingMob, syncId, "add_tracked_stale_forward");
                    IdToMob.Remove(syncId);
                }
                else
                {
                    // A second HaxeProxy wrapper may refer to the same native mob. Never replace the
                    // canonical tracked wrapper with that transient alias: unregistering the alias
                    // would then remove the real mob and every later hit becomes missing_sync_id.
                    if (!ReferenceEquals(existingMob, mob))
                    {
                        _mobSyncAliases.Remove(mob);
                        _mobSyncAliases.Add(mob, new MobSyncAlias
                        {
                            SyncId = syncId,
                            Generation = _levelIdentityGeneration
                        });
                    }
                    ValidateTrackedIntegrityLocked("track_existing");
                    return existingIndex;
                }
            }

            // Registration can run before the native constructor sets _level. In that
            // case preUpdate is our first opportunity to expose a real spawn to MOBREG.
            // Track it without publishing a placeholder id or queueing an initial sync.
            if (!hasId)
            {
                if (IsClient(LobbySession.NetRef) && IsStateRebindCandidateLocked(mob))
                    TrackUnboundClientMobLocked(mob);
                return -1;
            }

            trackedMobs.Add(mob);
            var addedIndex = trackedMobs.Count - 1;
            trackedMobIndices[mob] = addedIndex;
            if (hasId)
            {
                IdToMob[syncId] = mob;
                MobToId[mob] = syncId;
            }
            ValidateTrackedIntegrityLocked("track_add");
            return addedIndex;
        }

        internal void ResetMobTrackingLocked(string reason)
        {
            _lastResetReason = reason ?? string.Empty;
            _lastResetLevelRef = currentLevel == null ? null : new WeakReference<Level>(currentLevel);
            _lastResetLevelId = GetLevelTraceIdSafe(currentLevel);
            _lastResetIdentityToken = _levelIdentityToken;
            _lastResetTrackedCount = trackedMobs.Count;
            MobSyncTrace.LogTrackingReset(
                _lastResetReason,
                MobSyncNetRoleForTrace(LobbySession.NetRef),
                GetLevelTraceIdSafe(currentLevel),
                GetLevelRuntimeKey(currentLevel),
                trackedMobs.Count,
                _levelIdentityReady,
                _levelIdentityToken,
                GetLastResetLevelRuntimeKeyLocked(),
                _lastResetTrackedCount,
                _lastResetIdentityToken,
                GetLastCommittedLevelRuntimeKeyLocked(),
                _lastCommittedTrackedCount,
                _lastCommittedIdentityToken);
            session.ResetLevelLocked();
        }

        internal void ResetForFullGameDispose(string reason)
        {
            lock (Sync)
            {
                ResetMobTrackingLocked(string.IsNullOrWhiteSpace(reason)
                    ? "full_game_dispose"
                    : reason);

                // A synchronized restart may reuse the same run/level identity token.
                // Previous-level duplicate protection must not reject the first, still
                // partially constructed entity pass of the new Game instance.
                _lastCommittedLevelRef = null;
                _lastCommittedLevelId = string.Empty;
                _lastCommittedIdentityToken = 0;
                _lastCommittedTrackedCount = 0;
                _lastResetLevelRef = null;
                _lastResetLevelId = string.Empty;
                _lastResetIdentityToken = 0;
                _lastResetTrackedCount = 0;
                _lastIgnoredDuplicateLevelId = string.Empty;
                _lastIgnoredDuplicateIdentityToken = 0;
                _levelIdentityGeneration = 0;
            }

            try { LobbySession.NetRef?.ClearMobSyncQueues(); } catch { }
        }

        internal void ResetLevelLocked()
        {
            // NetIds stay monotonic across level rebuilds. Old packets may share the same map seed.
            initialSyncMobs.Clear();
            _livingTrackedBossCacheTickMs = 0;
            trackedMobs.Clear();
            trackedMobIndices.Clear();
            IdToMob.Clear();
            MobToId.Clear();
            _mobSyncAliases = new ConditionalWeakTable<Mob, MobSyncAlias>();
            ResetBossIdentityStateLocked();
            _clientMobTombstonesBySyncId.Clear();
            _seededHealth.Clear();
            _generatedClientMobs.Clear();
            _confirmedRoster = null;
            _world = null;
            _initialRows = null;
            _hostWorld = null;
            _firstDifference = null;
            _lastSequence = _retiredExtras = _missing = 0;
            _lastHostMobRegistryToken = 0;
            _lastHostMobRegistrySendFrame = -99999.0;
            _hostMobRegistryResendsRemaining = 0;
            _validationSeenMobsScratch.Clear();
            _validationSeenSyncIdsScratch.Clear();
            _trackedMobValidationPending = true;
            _syncMobTypeCache.Clear();
            currentLevel = null;
            _loadedLevelCandidate = null;
            _levelIdentityReady = false;
            _levelIdentityToken = 0;
            _lastIgnoredDuplicateLevelId = string.Empty;
            _lastIgnoredDuplicateIdentityToken = 0;
        }

        private bool IsLevelIdentityReadyLocked(Level? level)
        {
            return DoesLevelMatchCurrentIdentityLocked(level);
        }

        internal bool DoesLevelMatchCurrentIdentityLocked(Level? level)
        {
            if (!_levelIdentityReady || level == null || _levelIdentityToken <= 0)
                return false;

            if (currentLevel != null && ReferenceEquals(currentLevel, level))
                return true;

            var currentLevelId = GetLevelTraceIdSafe(currentLevel);
            var candidateLevelId = GetLevelTraceIdSafe(level);
            if (!string.IsNullOrEmpty(currentLevelId) &&
                !string.IsNullOrEmpty(candidateLevelId) &&
                !string.Equals(currentLevelId, candidateLevelId, StringComparison.Ordinal))
            {
                return false;
            }

            var candidateIdentityToken = ComputeLevelIdentityToken(level);
            return candidateIdentityToken > 0 && candidateIdentityToken == _levelIdentityToken;
        }

        internal bool IsIncomingMobIdentityReady()
        {
            lock (Sync)
            {
                return _levelIdentityReady && currentLevel != null && _levelIdentityToken > 0;
            }
        }

        internal void RemoveTrackedMobLocked(Mob mob, string reason)
        {
            if (mob == null)
                return;

            _trackedMobValidationPending = true;
            var mappedSyncId = -1;
            if (MobToId.TryGetValue(mob, out var ownedSyncId))
                mappedSyncId = ownedSyncId;
            LogRemoveAttemptLocked(mob, mappedSyncId, reason);
            var index = FindExactTrackedMobIndexLocked(mob);
            if (index >= 0)
            {
                RemoveTrackedMobAtIndexLocked(index, reason, alreadyLogged: true);
                return;
            }

            // Client-only: a canonical owner that is no longer in trackedMobs can still hold a
            // live host-owned mapping. Capture the tombstone before wiping it. An alias whose
            // MobToId is missing, or whose IdToMob points at a different wrapper, must not wipe
            // the canonical identity. Host keeps the previous alias-only cleanup.
            if (mappedSyncId > 0 && IsClient(LobbySession.NetRef))
            {
                var forwardIsThis = IdToMob.TryGetValue(mappedSyncId, out var forwardMob) &&
                                    ReferenceEquals(forwardMob, mob);
                var forwardMissing = !IdToMob.TryGetValue(mappedSyncId, out var existingForward) ||
                                     existingForward == null;
                if (forwardIsThis || forwardMissing)
                {
                    TryCaptureClientTombstoneForMappedMobLocked(mob, reason);
                    IdToMob.Remove(mappedSyncId);
                    MobToId.Remove(mob);
                }
            }

            // This can be a temporary managed wrapper for a still-live canonical native mob. Remove
            // only alias-local caches; never remove IdToMob/MobToId owned by the canonical wrapper.
            _mobSyncAliases.Remove(mob);
            session.Replication.ForgetMobLocked(mob);
            session.Ai.ForgetMobLocked(mob);
        }

        private bool ShouldRetainMobSyncIdOnTemporaryUnregisterLocked(Level? level, Mob mob)
        {
            if (mob == null || level == null)
                return false;
            if (!MobToId.ContainsKey(mob))
                return false;

            try
            {
                if (mob.destroyed || mob.life <= 0)
                    return false;
                if (!DoesLevelMatchCurrentIdentityLocked(level) || !DoesLevelMatchCurrentIdentityLocked(mob._level))
                    return false;
            }
            catch
            {
                return false;
            }

            return true;
        }

        private void DetachTrackedMobForTemporaryUnregisterLocked(Mob mob)
        {
            if (mob == null || !MobToId.TryGetValue(mob, out var syncId) || syncId < 0)
                return;

            // A live mob can be unregistered briefly while sleeping, teleporting, transforming,
            // or entering/leaving an elite phase. Removing IdToMob here made the peer's next hit
            // fail with missing_sync_id even though MobToId still claimed that the mob owned the id.
            //
            // Keep the complete canonical mapping and tracked-list entry until the mob is actually
            // destroyed, dies, changes level, or the level registry is rebuilt. Only transient
            // attack/visual caches are cleared so an interrupted skill is not replayed forever.
            IdToMob[syncId] = mob;
            var index = FindExactTrackedMobIndexLocked(mob);
            if (index < 0)
            {
                trackedMobs.Add(mob);
                index = trackedMobs.Count - 1;
            }
            trackedMobIndices[mob] = index;

            _mobSyncAliases.Remove(mob);
            session.Ai.ForgetMobLocked(mob);
            _trackedMobValidationPending = true;

            MobSyncTrace.LogBindSyncId(
                "temporary_unregister_retained",
                syncId,
                BuildMobStateTypeSignature(mob),
                GetWorldX(mob),
                GetWorldY(mob));
        }

        private int FindExactTrackedMobIndexLocked(Mob mob)
        {
            if (mob == null)
                return -1;

            if (trackedMobIndices.TryGetValue(mob, out var directIndex))
            {
                if (directIndex >= 0 && directIndex < trackedMobs.Count && ReferenceEquals(trackedMobs[directIndex], mob))
                    return directIndex;
                trackedMobIndices.Remove(mob);
            }

            for (var i = 0; i < trackedMobs.Count; i++)
            {
                if (ReferenceEquals(trackedMobs[i], mob))
                {
                    trackedMobIndices[mob] = i;
                    return i;
                }
            }

            return -1;
        }

        private void RemoveTrackedMobAtIndexLocked(int index, string reason, bool alreadyLogged = false)
        {
            if (index < 0 || index >= trackedMobs.Count)
                return;

            _trackedMobValidationPending = true;
            var mob = trackedMobs[index];
            if (!alreadyLogged)
            {
                var mappedSyncId = -1;
                if (mob != null && MobToId.TryGetValue(mob, out var ownedSyncId))
                    mappedSyncId = ownedSyncId;
                LogRemoveAttemptLocked(mob, mappedSyncId, reason);
            }
            TryCaptureClientTombstoneForMappedMobLocked(mob, reason);
            CleanupTrackedMobCachesLocked(mob);
            if (mob != null)
            {
                if (MobToId.Remove(mob, out var _sid))
                    IdToMob.Remove(_sid);
                _mobSyncAliases.Remove(mob);
                trackedMobIndices.Remove(mob);
            }

            var lastIndex = trackedMobs.Count - 1;
            if (index != lastIndex)
            {
                var movedMob = trackedMobs[lastIndex];
                trackedMobs[index] = movedMob;
                if (movedMob != null)
                    trackedMobIndices[movedMob] = index;
            }

            trackedMobs.RemoveAt(lastIndex);
            ValidateTrackedIntegrityLocked("track_remove");
        }

        private void CleanupTrackedMobCachesLocked(Mob? mob)
        {
            if (mob == null)
                return;

            session.Lifecycle.ForgetMobLocked(mob);
            try
            {
                if (mob.destroyed)
                    session.Replication.ForgetOwnedAffectsLocked(mob);
            }
            catch
            {
            }
            trackedMobIndices.Remove(mob);
            session.Replication.ForgetMobLocked(mob);
            session.Ai.ForgetMobLocked(mob);

            // Cache cleanup must only clear a mob that owns this exact managed registration. A
            // transient HaxeProxy wrapper must never delete the canonical entity's sync mapping.
            if (!MobToId.TryGetValue(mob, out var syncId))
                return;

            ClearPerSyncIdCachesLocked(syncId);
        }

        private void ClearPerSyncIdCachesLocked(int syncId)
        {
            if (syncId < 0)
                return;

            IdToMob.Remove(syncId);
            session.Ai.ForgetIdLocked(syncId);
            session.Replication.ForgetIdLocked(syncId);
        }

        private int FindTrackedMobIndexLocked(Mob mob)
        {
            if (mob == null || trackedMobs.Count == 0)
                return -1;

            if (trackedMobIndices.TryGetValue(mob, out var directIndex))
            {
                if (directIndex >= 0 && directIndex < trackedMobs.Count && ReferenceEquals(trackedMobs[directIndex], mob))
                    return directIndex;

                trackedMobIndices.Remove(mob);
                _trackedMobValidationPending = true;
            }

            // Multiple wrappers can expose a single native object. Group spawns can
            // share a class and position, so compare local native identity only.
            var matchedIndex = -1;
            var matchedSyncId = int.MaxValue;
            var matchedHasId = false;
            var unmappedEquals = 0;
            for (int i = 0; i < trackedMobs.Count; i++)
            {
                var candidate = trackedMobs[i];
                if (!AreLikelySameNativeMobProxy(candidate, mob))
                    continue;

                var hasId = false;
                var candidateSyncId = 0;
                if (candidate != null && MobToId.TryGetValue(candidate, out candidateSyncId) && candidateSyncId > 0)
                    hasId = true;
                if (hasId)
                {
                    if (!matchedHasId || candidateSyncId < matchedSyncId)
                    {
                        matchedIndex = i;
                        matchedSyncId = candidateSyncId;
                        matchedHasId = true;
                    }
                    continue;
                }

                if (!matchedHasId)
                {
                    unmappedEquals++;
                    if (matchedIndex < 0)
                        matchedIndex = i;
                }
            }

            if (matchedIndex < 0)
                return -1;

            // Multiple unmapped equals and no mapped owner — refuse rather than guess.
            if (!matchedHasId && unmappedEquals > 1)
                return -1;

            var canonical = trackedMobs[matchedIndex];
            if (canonical != null)
                trackedMobIndices[canonical] = matchedIndex;
            return matchedIndex;
        }

        /// <summary>
        /// Host-only: if any already-mapped tracked wrapper is the same native enemy, reuse that
        /// NetId instead of minting a duplicate. Caller holds <see cref="Sync"/>.
        /// </summary>
        private bool TryAttachAliasToMappedNativeProxyLocked(Mob mob, out int syncId)
        {
            syncId = -1;
            if (mob == null)
                return false;

            Mob? best = null;
            var bestSyncId = int.MaxValue;
            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var candidate = trackedMobs[i];
                if (candidate == null || ReferenceEquals(candidate, mob))
                    continue;
                if (!MobToId.TryGetValue(candidate, out var candidateSyncId) || candidateSyncId <= 0)
                    continue;
                if (!AreLikelySameNativeMobProxy(candidate, mob))
                    continue;
                if (candidateSyncId >= bestSyncId)
                    continue;

                best = candidate;
                bestSyncId = candidateSyncId;
            }

            if (best == null || bestSyncId == int.MaxValue)
                return false;

            syncId = bestSyncId;
            _mobSyncAliases.Remove(mob);
            _mobSyncAliases.Add(mob, new MobSyncAlias
            {
                SyncId = syncId,
                Generation = _levelIdentityGeneration
            });
            return true;
        }

        private bool AreLikelySameNativeMobProxy(Mob? left, Mob? right)
        {
            if (left == null || right == null)
                return false;
            if (ReferenceEquals(left, right))
                return true;

            try
            {
                var pointer = left.HashlinkPointer;
                return pointer != 0 && pointer == right.HashlinkPointer;
            }
            catch
            {
                return false;
            }
        }

        private bool TryGetTrackedMobBySyncIdLocked(int syncId, out Mob? mob)
        {
            mob = null;
            if (syncId < 0)
                return false;

            if (!IdToMob.TryGetValue(syncId, out var mappedMob) || mappedMob == null)
            {
                // Repair a one-sided registry entry. Earlier temporary-unregister handling could
                // leave MobToId intact while removing IdToMob, which made every later client hit
                // look like a missing sync id. Recover only a unique live same-level owner.
                Mob? reverseCandidate = null;
                var reverseCandidates = 0;
                foreach (var pair in MobToId)
                {
                    if (pair.Value != syncId || pair.Key == null)
                        continue;
                    if (!IsStateRebindCandidateLocked(pair.Key))
                        continue;

                    reverseCandidate = pair.Key;
                    reverseCandidates++;
                    if (reverseCandidates > 1)
                        break;
                }

                if (reverseCandidates == 1 && reverseCandidate != null)
                {
                    mappedMob = reverseCandidate;
                    IdToMob[syncId] = mappedMob;
                    var repairedIndex = FindExactTrackedMobIndexLocked(mappedMob);
                    if (repairedIndex < 0)
                    {
                        trackedMobs.Add(mappedMob);
                        repairedIndex = trackedMobs.Count - 1;
                    }
                    trackedMobIndices[mappedMob] = repairedIndex;
                    _trackedMobValidationPending = true;
                    MobSyncTrace.LogBindSyncId(
                        "reverse_registry_repair",
                        syncId,
                        BuildMobStateTypeSignature(mappedMob),
                        GetWorldX(mappedMob),
                        GetWorldY(mappedMob));
                }
                else
                {
                    return false;
                }
            }

            if (mappedMob == null)
            {
                MobSyncTrace.LogStaleTrackedMapping(syncId, -1, "null_mob");
                LogRemoveAttemptLocked(null, syncId, "stale_null_mob");
                IdToMob.Remove(syncId);
                _trackedMobValidationPending = true;
                return false;
            }

            var localIndex = FindTrackedMobIndexLocked(mappedMob);
            if (localIndex < 0)
            {
                // An alive mob can be temporarily unregistered/re-wrapped when sleeping, teleporting
                // or changing elite phase. Keep its authoritative id and reattach the live object
                // instead of pruning the mapping and allocating a replacement id.
                if (IsStateRebindCandidateLocked(mappedMob))
                {
                    trackedMobs.Add(mappedMob);
                    localIndex = trackedMobs.Count - 1;
                    trackedMobIndices[mappedMob] = localIndex;
                    MobToId[mappedMob] = syncId;
                    _trackedMobValidationPending = true;
                    MobSyncTrace.LogBindSyncId(
                        "reattach_live_mapping",
                        syncId,
                        BuildMobStateTypeSignature(mappedMob),
                        GetWorldX(mappedMob),
                        GetWorldY(mappedMob));
                }
                else
                {
                    MobSyncTrace.LogStaleTrackedMapping(syncId, localIndex, "untracked_mob");
                    LogRemoveAttemptLocked(mappedMob, syncId, "stale_untracked_mob");
                    IdToMob.Remove(syncId);
                    _trackedMobValidationPending = true;
                    return false;
                }
            }

            var canonicalMob = trackedMobs[localIndex];
            if (canonicalMob == null)
            {
                LogRemoveAttemptLocked(null, syncId, "stale_canonical_null");
                IdToMob.Remove(syncId);
                _trackedMobValidationPending = true;
                return false;
            }

            if (!ReferenceEquals(mappedMob, canonicalMob))
            {
                // Repair a wrapper swap without changing the native mob identity or sync id.
                IdToMob[syncId] = canonicalMob;
                MobToId[canonicalMob] = syncId;
                mappedMob = canonicalMob;
            }

            if (!MobToId.TryGetValue(mappedMob, out var mappedSyncId) || mappedSyncId != syncId)
            {
                // Two failure modes share this branch:
                //  * the reverse mapping (MobToId) was lost while the forward entry survived, or
                //  * the same enemy was rebound to a different id — host wrapper/proxy duplication
                //    hands one native mob two NetIds, so IdToMob[syncId] points at a mob whose
                //    MobToId now names another id.
                // The old remove-and-fail turned both into dropped states and lost client damage,
                // which is exactly the registry_mismatch / missing_sync_id churn. Heal instead.

                // If another live tracked mob genuinely owns this id, repair the forward entry to
                // point at it (the previous owner is a stale wrapper of the same native enemy).
                Mob? trueOwner = null;
                var ownerCount = 0;
                for (var i = 0; i < trackedMobs.Count; i++)
                {
                    var candidate = trackedMobs[i];
                    if (candidate == null || ReferenceEquals(candidate, mappedMob))
                        continue;
                    if (MobToId.TryGetValue(candidate, out var candidateId) &&
                        candidateId == syncId &&
                        IsStateRebindCandidateLocked(candidate))
                    {
                        trueOwner = candidate;
                        ownerCount++;
                        if (ownerCount > 1)
                            break;
                    }
                }

                if (ownerCount == 1 && trueOwner != null)
                {
                    IdToMob[syncId] = trueOwner;
                    _trackedMobValidationPending = true;
                    MobSyncTrace.LogBindSyncId(
                        "registry_mismatch_repaired",
                        syncId,
                        BuildMobStateTypeSignature(trueOwner),
                        GetWorldX(trueOwner),
                        GetWorldY(trueOwner));
                    mob = trueOwner;
                    return true;
                }

                // The forward entry points at a mob that now owns a different id — usually a
                // duplicate NetId minted for a second HaxeProxy wrapper of the same native enemy.
                // Keep BOTH forward ids resolving to the canonical wrapper so peer hits addressed
                // to the duplicate id still land. Dropping IdToMob[dup] was the missing_sync_id
                // path for legitimate high syncIds after registry_alias.
                if (IsStateRebindCandidateLocked(mappedMob))
                {
                    if (mappedSyncId <= 0)
                    {
                        IdToMob[syncId] = mappedMob;
                        MobToId[mappedMob] = syncId;
                    }
                    else
                    {
                        // Canonical reverse mapping stays on mappedSyncId; duplicate syncId only
                        // keeps a forward alias so old packets/hits still resolve.
                        IdToMob[syncId] = mappedMob;
                        IdToMob[mappedSyncId] = mappedMob;
                        MobToId[mappedMob] = mappedSyncId;
                    }

                    _trackedMobValidationPending = true;
                    MobSyncTrace.LogIncomingMappingMismatch(
                        "registry_alias",
                        syncId,
                        BuildMobStateTypeSignature(mappedMob),
                        string.Empty,
                        mappedSyncId > 0 ? $"aliased_to:{mappedSyncId}" : "reverse_mapping_lost");
                    mob = mappedMob;
                    return true;
                }

                MobSyncTrace.LogStaleTrackedMapping(
                    syncId,
                    localIndex,
                    mappedSyncId == syncId ? "registry_missing" : $"registry_mismatch:{mappedSyncId}");
                LogRemoveAttemptLocked(
                    mappedMob,
                    syncId,
                    mappedSyncId == syncId ? "stale_registry_missing" : "stale_registry_mismatch");
                IdToMob.Remove(syncId);
                _trackedMobValidationPending = true;
                return false;
            }

            mob = mappedMob;
            return true;
        }

        internal void InvalidateTrackedSyncCacheLocked(int syncId, string reason)
        {
            if (syncId < 0)
                return;

            if (IdToMob.TryGetValue(syncId, out var mappedMob) && mappedMob != null)
            {
                MobSyncTrace.LogStaleTrackedMapping(syncId, FindTrackedMobIndexLocked(mappedMob), reason);
                LogRemoveAttemptLocked(mappedMob, syncId, "invalidate:" + reason);
                if (MobToId.TryGetValue(mappedMob, out var reverseSyncId) && reverseSyncId == syncId)
                    MobToId.Remove(mappedMob);
            }
            else
            {
                LogRemoveAttemptLocked(null, syncId, "invalidate:" + reason);
            }

            IdToMob.Remove(syncId);
            _trackedMobValidationPending = true;
        }

        private void ValidateTrackedIntegrityLocked(string reason)
        {
            if (!MobSyncTrace.AssertEnabled)
                return;

            _validationSeenMobsScratch.Clear();
            _validationSeenSyncIdsScratch.Clear();

            for (int i = 0; i < trackedMobs.Count; i++)
            {
                var mob = trackedMobs[i];
                if (mob == null)
                {
                    MobSyncTrace.LogInvariantViolation(reason, $"null tracked mob at localIndex={i}");
                    continue;
                }

                if (!_validationSeenMobsScratch.Add(mob))
                    MobSyncTrace.LogInvariantViolation(reason, $"duplicate tracked mob localIndex={i} type={BuildMobStateTypeSignature(mob)}");

                if (!trackedMobIndices.TryGetValue(mob, out var directIndex) || directIndex != i)
                    MobSyncTrace.LogInvariantViolation(reason, $"trackedMobIndices mismatch localIndex={i} directIndex={directIndex}");

                if (!MobToId.TryGetValue(mob, out var syncId))
                    continue;

                if (!_validationSeenSyncIdsScratch.Add(syncId))
                    MobSyncTrace.LogInvariantViolation(reason, $"duplicate syncId among tracked mobs syncId={syncId} localIndex={i}");

                if (!IdToMob.TryGetValue(syncId, out var mappedMob) || !ReferenceEquals(mappedMob, mob))
                    MobSyncTrace.LogInvariantViolation(reason, $"IdToMob mismatch syncId={syncId} localIndex={i}");
            }

            // The first pass intentionally records every tracked mob/id. Start fresh before
            // validating IdToMob itself; otherwise every valid dictionary entry is reported as a
            // duplicate merely because it was already seen through trackedMobs.
            _validationSeenMobsScratch.Clear();
            _validationSeenSyncIdsScratch.Clear();

            foreach (var pair in IdToMob)
            {
                var syncId = pair.Key;
                var mob = pair.Value;
                if (mob == null)
                {
                    MobSyncTrace.LogInvariantViolation(reason, $"IdToMob null mob syncId={syncId}");
                    continue;
                }

                if (!_validationSeenSyncIdsScratch.Add(syncId))
                    MobSyncTrace.LogInvariantViolation(reason, $"duplicate syncId in IdToMob syncId={syncId}");
                if (!_validationSeenMobsScratch.Add(mob))
                    MobSyncTrace.LogInvariantViolation(reason, $"mob mapped to multiple syncIds type={BuildMobStateTypeSignature(mob)}");

                if (trackedMobIndices.TryGetValue(mob, out var localIndex) &&
                    (localIndex < 0 || localIndex >= trackedMobs.Count || !ReferenceEquals(trackedMobs[localIndex], mob)))
                {
                    MobSyncTrace.LogInvariantViolation(reason, $"IdToMob tracked index drift syncId={syncId} localIndex={localIndex}");
                }

                if (!MobToId.TryGetValue(mob, out var reverseSyncId) || reverseSyncId != syncId)
                    MobSyncTrace.LogInvariantViolation(reason, $"IdToMob reverse lookup mismatch syncId={syncId} reverseSyncId={reverseSyncId}");
            }
        }

        internal void PruneInvalidTrackedMobsLocked()
        {
            if (trackedMobs.Count == 0)
                return;

            if (!_trackedMobValidationPending)
                return;

            _trackedMobValidationPending = false;

            for (int i = trackedMobs.Count - 1; i >= 0; i--)
            {
                var mob = trackedMobs[i];
                if (mob == null)
                {
                    RemoveTrackedMobAtIndexLocked(i, "prune_null");
                    continue;
                }

                var shouldRemove = false;
                try
                {
                    // Do not prune by life<=0: some bosses spawn/transition with temporary zero life
                    // and must stay tracked to receive authoritative host life.
                    shouldRemove = mob.destroyed || mob._level == null;
                }
                catch
                {
                    shouldRemove = true;
                }

                if (!shouldRemove)
                {
                    try
                    {
                        var mobLevel = mob._level;
                        shouldRemove = !DoesLevelMatchCurrentIdentityLocked(mobLevel);
                    }
                    catch
                    {
                        shouldRemove = true;
                    }
                }

                if (shouldRemove)
                    RemoveTrackedMobAtIndexLocked(i, "prune_invalid");
            }
        }

        internal bool IsSyncMob(Mob? mob)
        {
            if (!MultiplayerSettingsStorage.EnableMobsSync)
                return false;

            if (mob == null || ModEntry.IsSkillActor(mob))
                return false;

            try
            {
                if (mob.destroyed || mob._level == null)
                    return false;

                if (BossSyncConstants.DisableBossSyncTemporarily && BossSyncHelpers.IsBossMob(mob))
                    return false;

                // Primary rule: any combat-hostile mob (including bosses) must be synced.
                if (IsMobHostileToPlayers(mob))
                    return true;

                return IsSyncMobByType(mob);
            }
            catch
            {
                return false;
            }
        }

        private bool IsSyncMobByType(Mob mob)
        {
            return _syncMobTypeCache.GetOrAdd(mob.GetType(), static (System.Type t) =>
            {
                var typeName = t.FullName ?? t.Name;
                return typeName.Contains("dc.en.boss.", StringComparison.OrdinalIgnoreCase)
                    || typeName.Contains(".boss.", StringComparison.OrdinalIgnoreCase)
                    || typeName.Contains("dc.en.mob.", StringComparison.Ordinal)
                    || typeName.Contains(".Mob", StringComparison.Ordinal)
                    || typeName.Contains(".mob.", StringComparison.Ordinal);
            });
        }

        internal void EnsureMobTracked(Mob mob)
        {
            if (!IsSyncMob(mob))
                return;

            var shouldQueueInitialSync = false;
            lock (Sync)
            {
                var mobLevel = mob._level;
                if (!IsLevelIdentityReadyLocked(mobLevel))
                    return;

                if (FindTrackedMobIndexLocked(mob) >= 0)
                    return;

                if (mob != null)
                {
                    shouldQueueInitialSync = AddTrackedMobLocked(mob) >= 0;
                }
            }

            if (shouldQueueInitialSync && mob != null)
                session.Replication.QueueInitialMobSync(mob);
        }

        // A read-only probe must not create missing bindings. Level.entities can
        // expose a fresh managed wrapper for a native enemy already in the registry.
        internal int ReadNativeMobIdLocked(Mob mob)
        {
            if (MobToId.TryGetValue(mob, out var id))
                return id;
            var index = FindTrackedMobIndexLocked(mob);
            return index >= 0 && MobToId.TryGetValue(trackedMobs[index], out id) ? id : -1;
        }

        internal bool TryGetMobSyncId(Mob mob, out int syncId)
        {
            syncId = -1;
            if (!IsSyncMob(mob))
                return false;

            lock (Sync)
            {
                if (MobToId.TryGetValue(mob, out var directId) && directId > 0)
                {
                    syncId = directId;
                    return true;
                }

                if (_mobSyncAliases.TryGetValue(mob, out var alias) &&
                    alias.Generation == _levelIdentityGeneration &&
                    IdToMob.TryGetValue(alias.SyncId, out var aliasedCanonical) &&
                    aliasedCanonical != null &&
                    FindExactTrackedMobIndexLocked(aliasedCanonical) >= 0)
                {
                    syncId = alias.SyncId;
                    return true;
                }

                _mobSyncAliases.Remove(mob);
                var canonicalIndex = FindTrackedMobIndexLocked(mob);
                if (canonicalIndex >= 0 && canonicalIndex < trackedMobs.Count)
                {
                    var canonicalMob = trackedMobs[canonicalIndex];
                    if (canonicalMob != null && MobToId.TryGetValue(canonicalMob, out var canonicalId) && canonicalId > 0)
                    {
                        syncId = canonicalId;
                        if (!ReferenceEquals(canonicalMob, mob))
                        {
                            _mobSyncAliases.Add(mob, new MobSyncAlias
                            {
                                SyncId = syncId,
                                Generation = _levelIdentityGeneration
                            });
                        }
                        return true;
                    }
                }

                if (!IsLevelIdentityReadyLocked(mob._level))
                    return false;

                // Clients never invent NetIds — host is the sole authority (native ids diverge).
                if (LobbySession.NetRef?.IsHost != true)
                    return false;

                // A second native copy of a biome can register its entities while the
                // committed copy is live. Its seed and level token are identical, but
                // those entities do not belong to the live registry. Compare native
                // levels only on first admission; proxy wrappers can differ.
                var owner = mob._level;
                if (currentLevel == null || owner == null)
                    return false;
                if (!ReferenceEquals(owner, currentLevel) &&
                    (owner.HashlinkPointer == 0 || owner.HashlinkPointer != currentLevel.HashlinkPointer))
                {
                    // A shrine creates its guardian in the active side room. It shares
                    // the parent's generation but has its own native Level and loot.
                    if (!owner.isSubLevel || ModEntry.me?._level is not { } active ||
                        owner.HashlinkPointer == 0 || owner.HashlinkPointer != active.HashlinkPointer)
                        return false;
                }

                // Never mint a second NetId for another HaxeProxy wrapper of the same native enemy.
                // Duplicate ids are what produce registry_duplicate_twin on the client and then
                // missing_sync_id hits once the host drops the alias forward map.
                if (TryAttachAliasToMappedNativeProxyLocked(mob, out syncId))
                    return true;

                if (nextRuntimeSyncId < 1)
                    nextRuntimeSyncId = 1;
                syncId = nextRuntimeSyncId++;
                MobToId[mob] = syncId;
                IdToMob[syncId] = mob;
                StampHostBossNetIdLocked(mob, syncId);
                // Dynamic/runtime-spawned mobs must be in the canonical tracked list immediately;
                // otherwise the first dirty packet creates an IdToMob entry that is rejected as
                // untracked_mob on the next dequeue.
                if (FindExactTrackedMobIndexLocked(mob) < 0)
                {
                    trackedMobs.Add(mob);
                    trackedMobIndices[mob] = trackedMobs.Count - 1;
                }
                return true;
            }
        }

        internal Mob? ResolveTrackedMobBySyncIdLocked(int syncId)
        {
            if (syncId < 0)
                return null;

            var hadIdToMob = IdToMob.TryGetValue(syncId, out var preMob) && preMob != null;
            var hadMobToId = preMob != null && MobToId.TryGetValue(preMob, out var preRev) && preRev == syncId;
            var preDestroyed = ReadMobDestroyedSafe(preMob);

            if (TryGetTrackedMobBySyncIdLocked(syncId, out var mappedMob) && mappedMob != null)
            {
                if (IsClient(LobbySession.NetRef) &&
                    IsInvalidMappedReplicaLocked(mappedMob) &&
                    MappingOwnsSyncIdLocked(mappedMob, syncId))
                {
                    RemoveTrackedMobLocked(mappedMob, "mapped_but_invalid");
                    LogResolveFailLocked(
                        syncId,
                        hadIdToMob,
                        hadMobToId,
                        true,
                        "mapped_but_invalid");
                    return null;
                }

                LogFocusSyncLifecycleLocked(syncId, "RESOLVE_OK", "tracked");
                return mappedMob;
            }

            if (!IdToMob.TryGetValue(syncId, out var mob) || mob == null || !IsSyncMob(mob))
            {
                LogResolveFailLocked(
                    syncId,
                    hadIdToMob,
                    hadMobToId,
                    preDestroyed,
                    !hadIdToMob ? "missing_idtomob" : (mob == null ? "forward_null" : "not_sync_mob"));
                return null;
            }

            try
            {
                if (!DoesLevelMatchCurrentIdentityLocked(mob._level))
                {
                    LogResolveFailLocked(syncId, true, hadMobToId, ReadMobDestroyedSafe(mob), "level_mismatch");
                    return null;
                }
            }
            catch
            {
                LogResolveFailLocked(syncId, true, hadMobToId, true, "level_check_threw");
                return null;
            }

            if (AddTrackedMobLocked(mob) >= 0)
            {
                LogFocusSyncLifecycleLocked(syncId, "RESOLVE_OK", "readded");
                return mob;
            }

            LogResolveFailLocked(syncId, true, hadMobToId, ReadMobDestroyedSafe(mob), "add_tracked_failed");
            return null;
        }

        internal Mob? ResolveTrackedMobForIncomingStateLocked(NetNode.MobStateSnapshot state, HashSet<Mob>? reservedMobs)
        {
            // Boss identity (bid:) folded into NetId space; still used across phase/proxy rebuilds.
            var bossEntityId = BossStateSync.TryGetEntityId(state.StatePayload);

            var mappedMob = ResolveTrackedMobBySyncIdLocked(state.Index);
            if (mappedMob != null)
            {
                var reserved = reservedMobs != null && reservedMobs.Contains(mappedMob);
                if (!reserved && DoesMobMatchStateType(mappedMob, state.Type))
                {
                    if (bossEntityId > 0)
                        RememberClientBossEntityIdLocked(mappedMob, bossEntityId);
                    return mappedMob;
                }

                if (!reserved)
                {
                    // NetId is the host-owned identity. Elite rune mobs can replace their native
                    // wrapper (and therefore their type/class signature) during promotion, phase
                    // setup, or the final death transition. Rejecting that packet invalidates the
                    // only binding we have and turns the next host life=0/MOBDIE into a permanent
                    // client ghost. The resolver already validated the generation, level and
                    // forward/reverse mapping, so preserve the binding and refresh the cached type.
                    // Do not use position here: a teleport/elite transform may legitimately move
                    // the same authoritative mob between packets.
                    if (IsStateRebindCandidateLocked(mappedMob) &&
                        MappingOwnsSyncIdLocked(mappedMob, state.Index))
                    {
                        if (!string.IsNullOrWhiteSpace(state.Type))
                            session.Replication.SetHostTypeLocked(state.Index, state.Type);

                        MobSyncTrace.LogFallbackMatchResolved(
                            state.Life <= 0
                                ? "state_type_mismatch_accepted_by_authoritative_id"
                                : "state_type_changed_preserved_authoritative_id",
                            state.Index,
                            state.Type ?? string.Empty,
                            state.X,
                            state.Y,
                            candidateCount: 1,
                            rebound: false);
                        if (bossEntityId > 0)
                            RememberClientBossEntityIdLocked(mappedMob, bossEntityId);
                        return mappedMob;
                    }

                    InvalidateTrackedSyncCacheLocked(state.Index, "state_type_mismatch");
                    MobSyncTrace.LogIncomingMappingMismatch(
                        "state",
                        state.Index,
                        state.Type ?? string.Empty,
                        mappedMob != null ? BuildMobStateTypeSignature(mappedMob) : string.Empty,
                        "type_mismatch");
                }
            }

            // Boss phase/proxy rebuild: follow learned EntityId without proximity.
            if (bossEntityId > 0 &&
                TryResolveClientBossByEntityIdLocked(bossEntityId, state.Index, reservedMobs, out var identityBoss) &&
                identityBoss != null)
            {
                RememberClientBossEntityIdLocked(identityBoss, bossEntityId);
                TryRebindTrackedMobSyncIdLocked(identityBoss, state.Index);
                MobSyncTrace.LogBindSyncId(
                    "boss_identity_rebind",
                    state.Index,
                    state.Type ?? string.Empty,
                    state.X,
                    state.Y);
                return identityBoss;
            }

            // Unique authoritative boss (payload marked) when identity not yet learned.
            if (TryResolveUniqueAuthoritativeBossLocked(
                    state.Type,
                    state.StatePayload,
                    reservedMobs,
                    bossEntityId,
                    out var authoritativeBoss,
                    out _) &&
                authoritativeBoss != null)
            {
                TryRebindTrackedMobSyncIdLocked(authoritativeBoss, state.Index);
                if (bossEntityId > 0)
                    RememberClientBossEntityIdLocked(authoritativeBoss, bossEntityId);
                MobSyncTrace.LogBindSyncId(
                    "boss_authoritative_state_repair",
                    state.Index,
                    state.Type ?? string.Empty,
                    state.X,
                    state.Y);
                return authoritativeBoss;
            }

            // One-shot unbound bind: type + spawn position. No ongoing proximity combat rebind.
            if (TryBindUnboundMobByTypeAndSpawnLocked(
                    state.Index,
                    state.Type,
                    state.X,
                    state.Y,
                    reservedMobs,
                    out var unboundMob) &&
                unboundMob != null)
            {
                if (bossEntityId > 0)
                    RememberClientBossEntityIdLocked(unboundMob, bossEntityId);
                MobSyncTrace.LogBindSyncId(
                    "state_oneshot_bind",
                    state.Index,
                    state.Type ?? string.Empty,
                    state.X,
                    state.Y);
                return unboundMob;
            }

            // Level.boss anchor for encounter bosses only (proximity-free, type-checked).
            if (TryResolveLevelBossAnchorForStateLocked(state, reservedMobs, bossEntityId, out var anchoredBoss) &&
                anchoredBoss != null)
            {
                TryRebindTrackedMobSyncIdLocked(anchoredBoss, state.Index);
                if (bossEntityId > 0)
                    RememberClientBossEntityIdLocked(anchoredBoss, bossEntityId);
                MobSyncTrace.LogBindSyncId(
                    "level_boss_anchor",
                    state.Index,
                    state.Type ?? string.Empty,
                    state.X,
                    state.Y);
                return anchoredBoss;
            }

            // Last-resort client tombstone recovery: the host still owns this sync id and pushes
            // states for it, but the local replica was removed without a confirmed death. Recreate
            // the replica from the host's push data instead of dropping the state forever.
            if (TryRecoverTombstonedSyncIdLocked(
                    state.Index,
                    state.Type,
                    state.X,
                    state.Y,
                    out var tombstoneRecovered) &&
                tombstoneRecovered != null)
            {
                if (bossEntityId > 0)
                    RememberClientBossEntityIdLocked(tombstoneRecovered, bossEntityId);
                return tombstoneRecovered;
            }

            return null;
        }

        private bool TryResolveLevelBossAnchorForStateLocked(
            NetNode.MobStateSnapshot state,
            HashSet<Mob>? reservedMobs,
            int bossEntityId,
            out Mob? levelBoss)
        {
            levelBoss = null;

            try
            {
                var boss = currentLevel?.boss as Mob;
                if (boss == null || boss.destroyed)
                    return false;
                if (reservedMobs != null && reservedMobs.Contains(boss))
                    return false;
                if (!DoesMobMatchStateType(boss, state.Type))
                    return false;

                // Identity gate: if both sides carry identities and they disagree, this state
                // belongs to a different boss of the same type (duo arenas) — do not anchor.
                if (bossEntityId > 0 &&
                    _clientEntityIdByBoss.TryGetValue(boss, out var knownId) &&
                    knownId > 0 &&
                    knownId != bossEntityId)
                {
                    return false;
                }

                // The anchor must have a registry home for the rebind to land in.
                if (AddTrackedMobLocked(boss) < 0)
                    return false;

                levelBoss = boss;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool TryResolveUniqueAuthoritativeBossLocked(
            string? expectedType,
            string? statePayload,
            HashSet<Mob>? reservedMobs,
            int currentEntityId,
            out Mob? uniqueBoss,
            out int candidateCount)
        {
            uniqueBoss = null;
            candidateCount = 0;
            if (!BossStateSync.IsBossStatePayload(statePayload))
                return false;

            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var candidate = trackedMobs[i];
                if (candidate == null || (reservedMobs != null && reservedMobs.Contains(candidate)))
                    continue;
                if (!IsStateRebindCandidateLocked(candidate) || !BossSyncHelpers.IsBossMob(candidate))
                    continue;
                if (!DoesBossMatchAuthoritativeType(candidate, expectedType))
                    continue;
                // Phase 2: a boss already bound to a different, still-living identity is not a
                // candidate for this (different) id. This keeps the fallback unambiguous when one
                // boss of a duo rebuilds: only the unbound, newly rebuilt boss remains.
                if (IsBossClaimedByOtherLivingEntityLocked(candidate, currentEntityId))
                    continue;

                candidateCount++;
                uniqueBoss = candidate;
                if (candidateCount > 1)
                {
                    uniqueBoss = null;
                    return false;
                }
            }

            return candidateCount == 1 && uniqueBoss != null;
        }

        internal bool DoesBossMatchAuthoritativeType(Mob boss, string? expectedType)
        {
            if (boss == null || !BossSyncHelpers.IsBossMob(boss))
                return false;
            if (string.IsNullOrWhiteSpace(expectedType) || DoesMobMatchStateType(boss, expectedType))
                return true;

            // A proxy class can legitimately change across a native boss phase.  The stable mob
            // type id is sufficient when it is present on both peers; otherwise require the class.
            if (TrySplitStateTypeSignature(expectedType, out var expectedTypeId, out var expectedClass))
            {
                var actualTypeId = GetMobTypeIdSafe(boss);
                if (!string.IsNullOrWhiteSpace(expectedTypeId) &&
                    !string.IsNullOrWhiteSpace(actualTypeId) &&
                    string.Equals(expectedTypeId, actualTypeId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                var actualClass = GetMobRuntimeClassKeySafe(boss);
                return !string.IsNullOrWhiteSpace(expectedClass) &&
                       !string.IsNullOrWhiteSpace(actualClass) &&
                       string.Equals(expectedClass, actualClass, StringComparison.OrdinalIgnoreCase);
            }

            var legacyExpected = NormalizeMobTypeKey(expectedType);
            return string.Equals(legacyExpected, GetMobTypeIdSafe(boss), StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(legacyExpected, GetMobRuntimeClassKeySafe(boss), StringComparison.OrdinalIgnoreCase);
        }

        internal Mob? ResolveTrackedMobForIncomingAttackLocked(NetNode.MobAttack attack)
        {
            var mappedMob = ResolveTrackedMobBySyncIdLocked(attack.Index);
            var expectedType = attack.Type;
            if (string.IsNullOrWhiteSpace(expectedType))
                session.Replication.TryGetHostTypeLocked(attack.Index, out expectedType);

            if (mappedMob != null)
            {
                if (string.IsNullOrWhiteSpace(expectedType) || DoesMobMatchStateType(mappedMob, expectedType))
                    return mappedMob;

                MobSyncTrace.LogIncomingMappingMismatch(
                    "attack",
                    attack.Index,
                    expectedType ?? string.Empty,
                    mappedMob != null ? BuildMobStateTypeSignature(mappedMob) : string.Empty,
                    "type_mismatch");
                InvalidateTrackedSyncCacheLocked(attack.Index, "attack_type_mismatch");
            }

            if (string.IsNullOrWhiteSpace(expectedType))
                return null;

            if (!string.IsNullOrWhiteSpace(attack.Type))
                session.Replication.SetHostTypeLocked(attack.Index, attack.Type);

            if (TryResolveBossForIncomingAttackLocked(
                    attack,
                    expectedType,
                    out var authoritativeBoss,
                    out var bossCandidateCount) &&
                authoritativeBoss != null)
            {
                TryRebindTrackedMobSyncIdLocked(authoritativeBoss, attack.Index);
                MobSyncTrace.LogBindSyncId(
                    "boss_attack_authoritative_repair",
                    attack.Index,
                    expectedType,
                    attack.X,
                    attack.Y);
                return authoritativeBoss;
            }

            if (bossCandidateCount > 1)
            {
                MobSyncTrace.LogAmbiguousMatchRejected(
                    "boss_attack",
                    attack.Index,
                    expectedType,
                    attack.X,
                    attack.Y,
                    bossCandidateCount);
            }

            return null;
        }

        private bool TryResolveBossForIncomingAttackLocked(
            NetNode.MobAttack attack,
            string expectedType,
            out Mob? resolvedBoss,
            out int candidateCount)
        {
            resolvedBoss = null;
            candidateCount = 0;
            if (string.IsNullOrWhiteSpace(expectedType))
                return false;

            Mob? best = null;
            var bestDistanceSq = double.MaxValue;
            var secondDistanceSq = double.MaxValue;

            for (var i = 0; i < trackedMobs.Count; i++)
            {
                var candidate = trackedMobs[i];
                if (candidate == null || !IsStateRebindCandidateLocked(candidate) ||
                    !BossSyncHelpers.IsBossMob(candidate) ||
                    !DoesBossMatchAuthoritativeType(candidate, expectedType))
                {
                    continue;
                }

                candidateCount++;
                var dx = GetWorldX(candidate) - attack.X;
                var dy = GetWorldY(candidate) - attack.Y;
                var distanceSq = double.IsFinite(dx) && double.IsFinite(dy)
                    ? dx * dx + dy * dy
                    : double.MaxValue;

                if (distanceSq < bestDistanceSq)
                {
                    secondDistanceSq = bestDistanceSq;
                    bestDistanceSq = distanceSq;
                    best = candidate;
                }
                else if (distanceSq < secondDistanceSq)
                {
                    secondDistanceSq = distanceSq;
                }
            }

            if (best == null)
                return false;

            if (candidateCount == 1)
            {
                resolvedBoss = best;
                return true;
            }

            var maxDistanceSq = ClientStateRebindMaxDistancePx * ClientStateRebindMaxDistancePx;
            if (bestDistanceSq > maxDistanceSq || secondDistanceSq == double.MaxValue)
                return false;

            // Boss parts (Giant hands/eye, Conjunctivius tentacles) cluster by identical type.
            // Bind the nearest in-range candidate rather than rejecting the whole cluster on a
            // small gap; the caller reserves each bound part before resolving the next, so the
            // batch stays deterministic. Non-part bosses keep the strict gap.
            if (IsBossRelatedEntity(expectedType))
            {
                resolvedBoss = best;
                return true;
            }

            var bestDistance = System.Math.Sqrt(System.Math.Max(0.0, bestDistanceSq));
            var secondDistance = System.Math.Sqrt(System.Math.Max(0.0, secondDistanceSq));
            if (secondDistance - bestDistance < ClientStateRebindMinimumGapPx)
                return false;

            resolvedBoss = best;
            return true;
        }

        internal void TryRebindTrackedMobSyncIdLocked(Mob mob, int syncId)
        {
            // NetId 0 is reserved / retired. Rebinding onto 0 reintroduces the syncId=0 type thrash
            // seen on PrisonCourtyard (host ghost-echo + client state mismatch cascade).
            if (mob == null || syncId <= 0)
                return;

            if (!IsLevelIdentityReadyLocked(mob._level))
                return;

            var hadOldSyncId = MobToId.TryGetValue(mob, out var oldSyncId);
            if (hadOldSyncId && oldSyncId >= 0 && oldSyncId != syncId)
            {
                LogRemoveAttemptLocked(mob, oldSyncId, "rebind_vacate_old_id");
                ClearPerSyncIdCachesLocked(oldSyncId);
            }

            if (IdToMob.TryGetValue(syncId, out var displacedMob) && displacedMob != null &&
                !ReferenceEquals(displacedMob, mob))
            {
                MobToId.Remove(displacedMob);
                _mobSyncAliases.Remove(displacedMob);
            }
            ClearPerSyncIdCachesLocked(syncId);

            if (mob != null)
            {
                if (MobToId.TryGetValue(mob, out var _oldId))
                    IdToMob.Remove(_oldId);
                IdToMob.Remove(syncId);
                MobToId[mob] = syncId;
                IdToMob[syncId] = mob;
                _mobSyncAliases.Remove(mob);
                if (FindExactTrackedMobIndexLocked(mob) < 0)
                {
                    trackedMobs.Add(mob);
                    trackedMobIndices[mob] = trackedMobs.Count - 1;
                }
                if (syncId >= nextRuntimeSyncId)
                    nextRuntimeSyncId = syncId + 1;
                session.Replication.MarkAuthoritativeLocked(syncId);
            }

            ValidateTrackedIntegrityLocked("track_rebind");
        }

        internal bool IsStateRebindCandidateLocked(Mob? mob)
        {
            if (mob == null || !IsSyncMob(mob))
                return false;

            try
            {
                if (mob.destroyed || mob._level == null)
                    return false;

                if (!DoesLevelMatchCurrentIdentityLocked(mob._level))
                    return false;
            }
            catch
            {
                return false;
            }

            return true;
        }
    }
}
