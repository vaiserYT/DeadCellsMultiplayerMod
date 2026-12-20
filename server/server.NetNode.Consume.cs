using System.Collections.Concurrent;
using DeadCellsMultiplayerMod.Interaction;

public sealed partial class NetNode
{
    private static class EmptyListCache<T>
    {
        internal static readonly List<T> Instance = new(0);
    }

    private static class ConsumedListPool<T>
    {
        internal static readonly ConcurrentBag<List<T>> Pool = new();
    }

    private const int RetainedConsumedListCapacity = 1024;

    private static List<T> RentConsumedList<T>(int minCapacity = 0)
    {
        if (!ConsumedListPool<T>.Pool.TryTake(out var list))
            return minCapacity > 0 ? new List<T>(minCapacity) : new List<T>();

        if (list.Capacity < minCapacity)
            list.Capacity = minCapacity;

        return list;
    }

    public static void ReleaseConsumedList<T>(List<T>? list)
    {
        if (list == null || ReferenceEquals(list, EmptyListCache<T>.Instance))
            return;

        list.Clear();
        if (list.Capacity > RetainedConsumedListCapacity)
            list = new List<T>(RetainedConsumedListCapacity);

        ConsumedListPool<T>.Pool.Add(list);
    }

    public bool TryGetRemote(out int remoteId, out double rx, out double ry)
    {
        lock (_sync)
        {
            if (_primaryRemoteId != 0 && _remotes.TryGetValue(_primaryRemoteId, out var state) && state.HasRemote && state.HasPosition)
            {
                remoteId = state.Id;
                rx = state.X;
                ry = state.Y;
                return true;
            }
            remoteId = 0;
            rx = 0;
            ry = 0;
            return false;
        }
    }

    public bool TryGetRemotePosition(int userId, out double x, out double y, out string? levelId)
    {
        lock (_sync)
        {
            if (userId > 0 && _remotes.TryGetValue(userId, out var state) && state.HasRemote && state.HasPosition)
            {
                x = state.X;
                y = state.Y;
                levelId = state.LevelId;
                return true;
            }

            x = 0;
            y = 0;
            levelId = null;
            return false;
        }
    }

    /// <summary>
    /// Latest level context a remote player reported: its main level id and the branch token that
    /// distinguishes the main level (0) from each sub-room. False until that player has sent one.
    /// </summary>
    public bool TryGetRemoteRoom(int userId, out string? levelId, out int branchToken)
    {
        lock (_sync)
        {
            if (userId > 0 &&
                _remotes.TryGetValue(userId, out var state) &&
                state.HasRemote &&
                state.HasRoom &&
                state.RoomId.HasValue &&
                !string.IsNullOrWhiteSpace(state.RoomLevelId))
            {
                levelId = state.RoomLevelId;
                branchToken = state.RoomId.Value;
                return true;
            }
        }

        levelId = null;
        branchToken = -1;
        return false;
    }

    internal bool AllPeersInRoom(string levelId, int branch)
    {
        lock (_sync)
        {
            var found = false;
            foreach (var peer in _remotes.Values)
            {
                if (!peer.HasRemote) continue;
                if (!peer.HasRoom || peer.RoomLevelId != levelId || peer.RoomId != branch)
                    return false;
                found = true;
            }
            return found;
        }
    }

    /// <summary>
    /// Latest accepted position, or interpolated playback when explicitly enabled.
    /// </summary>
    public bool TryGetSmoothedRemotePosition(int remoteId, out double x, out double y)
    {
        lock (_sync)
        {
            if (_remotes.TryGetValue(remoteId, out var state) && state.HasPosition)
                return state.Motion.TryGet(LocalClockMs(), out x, out y);
        }

        x = 0;
        y = 0;
        return false;
    }

    /// <summary>Test harness: the jitter buffer's current delay and fill for each remote.</summary>
    public string DescribeRemoteMotion()
    {
        lock (_sync)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var state in _remotes.Values)
            {
                sb.Append("remote").Append(state.Id)
                  .Append(" delayMs=").Append(state.Motion.DelayMs.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture))
                  .Append(" buffered=").Append(state.Motion.Count).Append(' ');
            }
            return sb.Length == 0 ? "no remotes" : sb.ToString().TrimEnd();
        }
    }

    public bool TryConsumeRemoteSnapshot(out List<RemoteSnapshot> snapshot)
    {
        lock (_sync)
        {
            if (_remotes.Count == 0)
            {
                snapshot = EmptyListCache<RemoteSnapshot>.Instance;
                return false;
            }

            snapshot = RentConsumedList<RemoteSnapshot>(_remotes.Count);
            foreach (var state in _remotes.Values)
            {
                if (!state.HasRemote || !state.HasPosition)
                    continue;

                var hasAnim = state.HasAnim;
                var hasHeadAnim = state.HasHeadAnim;
                var hasRoom = state.HasRoom;
                var anim = hasAnim ? state.Anim : null;
                var animQueue = hasAnim ? state.AnimQueue : null;
                var animG = hasAnim ? state.AnimG : null;
                var headAnim = hasHeadAnim ? state.HeadAnim : null;
                var roomLevelId = hasRoom ? state.RoomLevelId : null;
                var roomId = hasRoom ? state.RoomId : null;

                snapshot.Add(new RemoteSnapshot(
                    state.Id,
                    state.X,
                    state.Y,
                    state.Dir,
                    state.LevelId,
                    roomLevelId,
                    roomId,
                    hasRoom,
                    anim,
                    animQueue,
                    animG,
                    hasAnim,
                    state.Username,
                    headAnim,
                    hasHeadAnim));

                if (hasAnim)
                    state.HasAnim = false;
                if (hasHeadAnim)
                    state.HasHeadAnim = false;
            }

            return snapshot.Count > 0;
        }
    }

    public bool TryConsumeRemoteWeaponSnapshots(out List<RemoteWeaponSnapshot> snapshot)
    {
        lock (_sync)
        {
            if (_remotes.Count == 0)
            {
                snapshot = EmptyListCache<RemoteWeaponSnapshot>.Instance;
                return false;
            }

            snapshot = RentConsumedList<RemoteWeaponSnapshot>(_remotes.Count);
            foreach (var state in _remotes.Values)
            {
                if (state.HasRemote && state.HasPosition)
                    state.Loadout.Drain(snapshot);
            }

            return snapshot.Count > 0;
        }
    }

    public bool TryConsumeRemoteAttacks(out List<RemoteAttack> attacks)
        => TryConsumePending(_pendingAttacks, out attacks);

    public void ClearMobSyncQueues()
    {
        lock (_sync)
        {
            _pendingMobStates.Clear();
            _pendingMobMoves.Clear();
            _pendingMobHits.Clear();
            _pendingMobDies.Clear();
            _pendingMobAttacks.Clear();
            _pendingMobDraws.Clear();
            _pendingMobRegistry.Clear();
        }
    }

    /// <summary>
    /// After Continue/LoadSave the session stays alive, but cached peer level/room markers still
    /// describe the previous world. Clear them so ghost visibility uses fresh LEVEL/ROOM packets
    /// instead of disposing the new GhostKing as "wrong room/level".
    /// </summary>
    public void ClearRemoteRoomMarkers()
    {
        lock (_sync)
        {
            foreach (var state in _remotes.Values)
            {
                // The cached coordinates belong to the world being left. Keeping HasPosition=true
                // let the ghost bootstrap immediately recreate a remote player at an old-world
                // coordinate before the first fresh position packet arrived (especially visible
                // after restart/Continue as a teammate inside a wall). Hide the remote until a new
                // packet re-establishes both position and level identity.
                state.HasPosition = false;
                state.LevelId = null;
                state.RoomLevelId = null;
                state.RoomId = null;
                state.HasRoom = false;
            }
        }
    }

    public bool TryConsumeMobStates(out List<MobStateSnapshot> snapshot)
        => TryConsumePending(_pendingMobStates, out snapshot);

    public bool TryConsumeMobMoves(out List<MobMoveSnapshot> moves)
    {
        lock (_sync)
        {
            return _pendingMobMoves.TryConsume(out moves);
        }
    }

    public bool TryConsumeMobHits(out List<MobHit> hits)
        => TryConsumePending(_pendingMobHits, out hits);

    public bool TryConsumeMobDies(out List<MobDie> dies)
        => TryConsumePending(_pendingMobDies, out dies);

    public bool TryConsumeMobAttacks(out List<MobAttack> attacks)
        => TryConsumePending(_pendingMobAttacks, out attacks);

    public bool TryConsumeMobDraws(out List<MobDraw> draws)
        => TryConsumePending(_pendingMobDraws, out draws);

    public bool TryConsumeMobRegistry(out List<MobRegistryEntry> entries)
        => TryConsumeMobRegistry(out entries, out _, out _);

    internal bool TryConsumeMobRegistry(out List<MobRegistryEntry> entries, out int generation,
        out DeadCellsMultiplayerMod.WorldStamp? stamp)
    {
        lock (_sync)
        {
            if (_pendingMobRegistry.TryDequeue(out var batch))
            {
                (entries, generation, stamp) = batch;
                return true;
            }
            entries = EmptyListCache<MobRegistryEntry>.Instance;
            generation = 0;
            stamp = null;
            return false;
        }
    }

    private static bool TryConsumePendingListLocked<T>(ref List<T> pending, out List<T> snapshot)
    {
        if (pending.Count == 0)
        {
            snapshot = EmptyListCache<T>.Instance;
            return false;
        }

        snapshot = pending;
        pending = RentConsumedList<T>(snapshot.Count);
        return true;
    }

    private bool TryConsumePending<T>(PendingQueue<T> pending, out List<T> snapshot)
    {
        lock (_sync)
        {
            return pending.TryConsume(out snapshot);
        }
    }

    public bool TryConsumeExitReadyStates(out List<ExitReadyState> states)
        => TryConsumePending(_pendingExitReadyStates, out states);

    public bool TryConsumeExitTransitionCommits(out List<ExitTransitionCommit> commits)
        => TryConsumePending(_pendingExitTransitionCommits, out commits);

    public bool TryConsumeBossCineLevelIds(out List<string> levelIds)
        => TryConsumePending(_pendingBossCineLevelIds, out levelIds);

    public bool TryConsumeBossHeroTeleportEvents(out List<BossHeroTeleportEvent> events)
        => TryConsumePending(_pendingBossHeroTeleports, out events);

    public bool TryConsumePlayerDownStates(out List<PlayerDownState> states)
        => TryConsumePending(_pendingPlayerDownStates, out states);

    public bool TryConsumePlayerReviveRequests(out List<PlayerReviveRequest> requests)
        => TryConsumePending(_pendingPlayerReviveRequests, out requests);

    public bool TryConsumeInterDoorEvents(out List<InterDoorEvent> events)
        => TryConsumePending(_pendingInterDoorEvents, out events);

    public bool TryConsumeInterElevatorEvents(out List<InterElevatorEvent> events)
        => TryConsumePending(_pendingInterElevatorEvents, out events);

    public bool TryConsumeInterElevatorStateEvents(out List<InterElevatorStateEvent> events)
        => TryConsumePending(_pendingInterElevatorStateEvents, out events);

    public bool TryConsumeInterPressurePlateEvents(out List<InterPressurePlateEvent> events)
        => TryConsumePending(_pendingInterPressurePlateEvents, out events);

    public bool TryConsumeInterTreasureChestEvents(out List<InterTreasureChestEvent> events)
        => TryConsumePending(_pendingInterTreasureChestEvents, out events);

    public bool TryConsumeInterVineLadderEvents(out List<InterVineLadderEvent> events)
        => TryConsumePending(_pendingInterVineLadderEvents, out events);

    public bool TryConsumeInterTeleportEvents(out List<InterTeleportEvent> events)
        => TryConsumePending(_pendingInterTeleportEvents, out events);

    public bool TryConsumeInterFixtureEvents(out List<InterFixtureEvent> events)
        => TryConsumePending(_pendingInterFixtureEvents, out events);

    public bool TryConsumeInterBreakableGroundEvents(out List<InterBreakableGroundEvent> events)
        => TryConsumePending(_pendingInterBreakableGroundEvents, out events);

    public bool TryConsumeBossRuneUpdateCells(out List<InterBossRuneUpdateCellsEvent> events)
        => TryConsumePending(_pendingBossRuneUpdateCells, out events);

    public bool TryConsumeInterPortalEvents(out List<InterPortalEvent> events)
        => TryConsumePending(_pendingInterPortalEvents, out events);

    public bool TryGetRemoteHpSnapshots(out List<RemoteHpSnapshot> snapshot)
    {
        lock (_sync)
        {
            if (_remotes.Count == 0)
            {
                snapshot = EmptyListCache<RemoteHpSnapshot>.Instance;
                return false;
            }

            snapshot = RentConsumedList<RemoteHpSnapshot>(_remotes.Count);
            foreach (var state in _remotes.Values)
            {
                if (!state.HasRemote)
                    continue;

                snapshot.Add(new RemoteHpSnapshot(state.Id, state.Life, state.MaxLife, state.Lif, state.BonusLife, state.Recover, state.Username));
            }

            return snapshot.Count > 0;
        }
    }

    public bool TryGetRemoteUserSnapshots(out List<RemoteUserSnapshot> snapshot)
    {
        lock (_sync)
        {
            if (_remotes.Count == 0)
            {
                snapshot = EmptyListCache<RemoteUserSnapshot>.Instance;
                return false;
            }

            snapshot = RentConsumedList<RemoteUserSnapshot>(_remotes.Count);
            foreach (var state in _remotes.Values)
            {
                if (!state.HasRemote)
                    continue;

                snapshot.Add(new RemoteUserSnapshot(state.Id, state.Username));
            }

            return snapshot.Count > 0;
        }
    }

    public bool TryGetRemoteReady(int userId, out bool ready)
    {
        lock (_sync)
        {
            if (userId > 0 && _remotes.TryGetValue(userId, out var state) && state.HasRemote)
            {
                ready = state.Ready;
                return true;
            }

            ready = false;
            return false;
        }
    }

    public bool TryGetRemoteLevelId(out string? levelId)
    {
        lock (_sync)
        {
            if (_primaryRemoteId != 0 && _remotes.TryGetValue(_primaryRemoteId, out var state))
            {
                levelId = state.LevelId;
                return state.HasRemote && !string.IsNullOrEmpty(levelId);
            }
            levelId = null;
            return false;
        }
    }

    public bool TryGetRemoteHP(out int life, out int maxLife, out int lif, out int bonusLife, out int recover)
    {
        lock (_sync)
        {
            if (_primaryRemoteId != 0 && _remotes.TryGetValue(_primaryRemoteId, out var state))
            {
                life = state.Life;
                maxLife = state.MaxLife;
                lif = state.Lif;
                bonusLife = state.BonusLife;
                recover = state.Recover;
                return state.HasRemote;
            }
            life = 0;
            maxLife = 0;
            lif = 0;
            bonusLife = 0;
            recover = 0;
            return false;
        }
    }

    public bool TryGetRemoteAnim(out string? anim, out int? queueAnim, out bool? g)
    {
        lock (_sync)
        {
            if (_primaryRemoteId != 0 && _remotes.TryGetValue(_primaryRemoteId, out var state))
            {
                if (!state.HasAnim)
                {
                    anim = null;
                    queueAnim = null;
                    g = null;
                    return false;
                }
                anim = state.Anim;
                queueAnim = state.AnimQueue;
                g = state.AnimG;
                state.HasAnim = false;
                return state.HasRemote && anim != null;
            }
            anim = null;
            queueAnim = null;
            g = null;
            return false;
        }
    }

    public bool TryGetRemoteUsername(int userId, out string? username)
    {
        lock (_sync)
        {
            if (userId > 0 && _remotes.TryGetValue(userId, out var state) && state.HasRemote)
            {
                username = state.Username;
                return !string.IsNullOrWhiteSpace(username);
            }

            username = null;
            return false;
        }
    }

    public bool TryGetRemoteSkin(int userId, out string? skin)
    {
        lock (_sync)
        {
            if (userId > 0 && _remotes.TryGetValue(userId, out var state) && state.HasRemote)
            {
                skin = state.Skin;
                return !string.IsNullOrWhiteSpace(skin);
            }

            skin = null;
            return false;
        }
    }

    public void CopyRemoteUserIdsTo(HashSet<int> target, bool includePrimary = true)
    {
        if (target == null)
            return;

        lock (_sync)
        {
            foreach (var state in _remotes.Values)
            {
                if (!state.HasRemote)
                    continue;
                if (!includePrimary && state.Id == _primaryRemoteId)
                    continue;
                if (state.Id > 0)
                    target.Add(state.Id);
            }
        }
    }

    /// <summary>
    /// A hero reports its position every frame. After this long without one the player has quit to
    /// the menu (the connection stays up there); it is longer than a slow level load.
    /// </summary>
    private const double InRunPositionSeconds = 60.0;

    /// <summary>Remote players whose hero is in the run.</summary>
    public void CopyPlayersInRunTo(HashSet<int> target)
    {
        lock (_sync)
        {
            foreach (var state in _remotes.Values)
            {
                if (state.Id > 0 && state.HasPosition &&
                    System.Diagnostics.Stopwatch.GetElapsedTime(state.LastPositionTicks).TotalSeconds < InRunPositionSeconds)
                    target.Add(state.Id);
            }
        }
    }

    public void CopyConnectedClientIdsTo(HashSet<int> target)
    {
        if (target == null)
            return;

        lock (_clientsLock)
        {
            foreach (var pair in _clients)
            {
                if (pair.Key > 0 && pair.Value.HandshakeComplete)
                    target.Add(pair.Key);
            }
            foreach (var pair in _steamClients)
            {
                if (pair.Key > 0 && pair.Value.HandshakeComplete)
                    target.Add(pair.Key);
            }
        }
    }

    private bool IsHostClientHandshakeComplete(int userId)
    {
        if (userId <= 0)
            return false;

        lock (_clientsLock)
        {
            return (_clients.TryGetValue(userId, out var tcpClient) && tcpClient.HandshakeComplete) ||
                (_steamClients.TryGetValue(userId, out var steamClient) && steamClient.HandshakeComplete);
        }
    }
}
