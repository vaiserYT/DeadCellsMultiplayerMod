using System.Globalization;
using DeadCellsMultiplayerMod;

public sealed partial class NetNode
{
    private void CleanupClient()
    {
        lock (_sync)
        {
            _hasRemote = false;
            _connectedClientCount = 0;
            _remotes.Clear();
            _primaryRemoteId = 0;
            _pendingAttacks.Clear();
            _pendingMobStates.Clear();
            _pendingMobMoves.Clear();
            _pendingMobHits.Clear();
            _pendingMobDies.Clear();
            _pendingMobAttacks.Clear();
            _pendingMobDraws.Clear();
            _pendingMobRegistry.Clear();
            _pendingExitReadyStates.Clear();
            _pendingBossCineLevelIds.Clear();
            _pendingBossHeroTeleports.Clear();
            _pendingPlayerDownStates.Clear();
            _pendingPlayerReviveRequests.Clear();
            _pendingInterDoorEvents.Clear();
            _teamInbox.Clear();
            _pendingInterElevatorEvents.Clear();
            _pendingInterElevatorStateEvents.Clear();
            _pendingInterPressurePlateEvents.Clear();
            _pendingInterTreasureChestEvents.Clear();
            _pendingInterVineLadderEvents.Clear();
            _pendingInterTeleportEvents.Clear();
            _pendingInterFixtureEvents.Clear();
            _pendingInterBreakableGroundEvents.Clear();
            _pendingBossRuneUpdateCells.Clear();
            _pendingInterPortalEvents.Clear();
        }
        if (_useSteamTransport)
        {
            if (_steamHostId.m_SteamID != 0UL)
                _steamBridge?.TryClosePeer(_steamHostId.m_SteamID);
        }
        else
        {
            CloseClientConnection();
        }
        MainThreadPump.EnqueueCriticalMainThreadCoalesced("net:remote-disconnected", () =>
        {
            if (IsCurrentNetworkSession())
                LobbySession.NotifyRemoteDisconnected(_role);
        });
    }

    private RemotePlayerState GetOrCreateRemoteLocked(int id)
    {
        if (!_remotes.TryGetValue(id, out var state))
        {
            state = new RemotePlayerState(id, _smoothRemoteMotion);
            _remotes[id] = state;
        }
        return state;
    }

    private void RemoveRemoteLocked(int id)
    {
        _remotes.Remove(id);
        if (_primaryRemoteId == id)
        {
            _primaryRemoteId = 0;
            foreach (var key in _remotes.Keys)
            {
                if (_primaryRemoteId == 0 || key < _primaryRemoteId)
                    _primaryRemoteId = key;
            }
        }
    }

    private void RemovePendingPeerStateLocked(int userId)
    {
        RemoveRemoteLocked(userId);
        _pendingAttacks.RemoveAll(a => a.Id == userId);
        _pendingMobHits.RemoveAll(h => h.UserId == userId);
        _pendingMobDies.RemoveAll(d => d.UserId == userId);
        _pendingExitReadyStates.RemoveAll(s => s.UserId == userId);
        _pendingPlayerDownStates.RemoveAll(s => s.UserId == userId);
        _pendingPlayerReviveRequests.RemoveAll(s => s.ReviverId == userId || s.TargetId == userId);
    }

    /// <summary>
    /// Host: tell the players who stay that somebody left. Only the host sees a connection end, so
    /// the others kept the departed player in their world and waited for them at every exit.
    /// </summary>
    private void AnnounceDepartedPlayer(int userId, bool othersRemain)
    {
        if (othersRemain)
            _ = SendLineSafe(string.Create(CultureInfo.InvariantCulture, $"LEFT|{userId}\n"));
    }

    private void HandleDepartedPlayer(string payload)
    {
        if (!int.TryParse(payload, NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId) ||
            userId <= 1 || userId == ID)
        {
            return;
        }

        lock (_sync)
            RemovePendingPeerStateLocked(userId);
        ModEntry.Instance?.RemoveDepartedPlayer(userId);
    }

    private static int? ResolvePayloadId(string payload, int? senderId, out string cleanedPayload)
    {
        cleanedPayload = payload;
        var parts = payload.Split(new[] { '|' }, 2);
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
        {
            cleanedPayload = parts[1];
            return parsedId;
        }
        return senderId;
    }
}
