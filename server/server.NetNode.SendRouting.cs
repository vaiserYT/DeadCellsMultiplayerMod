using System.Net.Sockets;
using Steamworks;
using DeadCellsMultiplayerMod.Network;

public sealed partial class NetNode
{
    private void CloseClientConnection()
    {
        try { _stream?.Close(); } catch { }
        try { _client?.Close(); } catch { }
        _stream = null;
        _client = null;
    }

    /// <summary>
    /// Steam's unreliable P2P send is one UDP datagram: anything above 1200 bytes is rejected by
    /// SendP2PPacket outright (it returns false, nothing is fragmented). Stay under that with a
    /// margin, and upgrade anything larger to a reliable send instead of losing it.
    /// </summary>
    internal const int SteamUnreliableMaxPayloadBytes = 1100;

    /// <summary>
    /// Lines that are re-sent continuously, so a lost or late copy is repaired by the next one.
    /// </summary>
    /// <remarks>
    /// Only these may be lossy. ANIM, HEADANIM, HP and MOBDRAW used to be in this set, but all four
    /// are sent once when a value CHANGES: a single dropped datagram left the teammate frozen in
    /// the wrong animation, showed a stale health bar, or (MOBDRAW) made the host believe the
    /// client was not looking at an enemy and stop streaming it. None of that can happen on
    /// localhost, where nothing is ever lost, and all of it happens over a real connection.
    /// </remarks>
    private static bool IsLossTolerantStreamLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var trimmed = line.TrimStart();
        if (trimmed.Length == 0)
            return false;

        if (IsPositionLine(trimmed))
            return true;

        // KACT is a full repeated visual sample. KEND must stay reliable.
        return trimmed.StartsWith("MOBMOVE|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("KACT|", StringComparison.Ordinal) ||
               trimmed.StartsWith("POSE|", StringComparison.Ordinal) ||
               trimmed.StartsWith("HPOSE|", StringComparison.Ordinal);
    }

    internal static bool IsDroppableTcpRealtimeLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var trimmed = line.TrimStart();
        if (trimmed.Length == 0)
            return false;

        // A keep-alive whose predecessor is still in flight carries no information: the write that
        // is already queued proves the same thing. Queuing another behind a wedged socket would
        // just accumulate tasks on the send semaphore.
        if (trimmed.StartsWith("PING", StringComparison.OrdinalIgnoreCase))
            return true;

        // Only packets that are superseded by a newer frame may be dropped when TCP is
        // congested. Full MOBSTATE bootstrap/resync chunks, HP, hits, deaths, change-triggered
        // animation/draw updates and control messages must remain reliable and ordered.
        return IsLossTolerantStreamLine(trimmed);
    }

    private static bool IsPositionLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var separatorIndex = line.IndexOf('|');
        if (separatorIndex <= 0)
            return false;

        for (var i = 0; i < separatorIndex; i++)
        {
            if (!char.IsDigit(line[i]))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Everything is reliable and ordered unless it is a continuously repeated stream that also
    /// fits in one datagram. An oversized stream line goes reliable rather than being rejected by
    /// Steam and silently lost.
    /// </summary>
    internal static bool ShouldSendSteamUnreliable(string line, int encodedByteCount)
    {
        return IsLossTolerantStreamLine(line) && encodedByteCount <= SteamUnreliableMaxPayloadBytes;
    }

    private static EP2PSend ResolveSteamSendType(string line, int encodedByteCount)
    {
        return ShouldSendSteamUnreliable(line, encodedByteCount)
            ? EP2PSend.k_EP2PSendUnreliable
            : EP2PSend.k_EP2PSendReliable;
    }

    private int GetSteamOutgoingChannel()
    {
        return _role == NetRole.Host
            ? SteamP2PChannelHostToClient
            : SteamP2PChannelClientToHost;
    }

    private bool HasAnyConnection()
    {
        if (_role == NetRole.Host)
        {
            lock (_clientsLock)
            {
                return _useSteamTransport ? _steamClients.Count > 0 : _clients.Count > 0;
            }
        }
        if (_useSteamTransport)
        {
            lock (_sync) return _hasRemote;
        }

        return _stream != null && _client != null && _client.Connected;
    }

    /// <summary>Sends a pre-encoded mob protocol line. Line must start with MOB.</summary>
    public Task SendMobWireLine(string line)
    {
        if (string.IsNullOrEmpty(line))
            return Task.CompletedTask;

        if (!line.StartsWith("MOB", StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        if (_role != NetRole.Host && _role != NetRole.Client)
            return Task.CompletedTask;

        if (!HasAnyConnection())
            return Task.CompletedTask;

        return SendLineSafe(line);
    }

    private Task SendLineSafe(string line)
    {
        var transport = ReadTransportSnapshot();
        if (!transport.HasConnection)
            return Task.CompletedTask;

        if (IsDroppableTcpRealtimeLine(line) && !_realtimePacketBudget.TryConsume(line.Length))
        {
            NetTrafficDiagnostics.RecordBudgetDrop();
            return Task.CompletedTask;
        }

        NetTrafficDiagnostics.TryFlush(_log, _role.ToString());

        if (transport.Role == NetRole.Host)
            return BroadcastLineSafe(line);

        if (transport.Kind == DeadCellsMultiplayerMod.Network.NetTransportKind.Steam && _steamBridge != null)
            return SendLineToSteamBridgeSafe(_steamHostId.m_SteamID, line, GetSteamOutgoingChannel());

        return SendLineToStreamSafe(_stream, _sendLock, line);
    }

    private async Task BroadcastLineSafe(string line)
    {
        if (_useSteamTransport && _steamBridge != null)
        {
            List<SteamClientConnection> steamSnapshot;
            lock (_clientsLock)
            {
                steamSnapshot = new List<SteamClientConnection>(_steamClients.Count);
                foreach (var c in _steamClients.Values)
                    steamSnapshot.Add(c);
            }
            if (steamSnapshot.Count == 0) return;
            var channel = SteamP2PChannelHostToClient;
            var encoded = ProtocolWire.Encode(line, MaxProtocolLineChars);
            if (!encoded.Success)
            {
                _log.Warning("[NetNode] Rejected Steam broadcast: {Error}", encoded.Error);
                return;
            }
            var bytes = encoded.Bytes;
            var sendType = ResolveSteamSendType(line, bytes.Length);
            NetTrafficDiagnostics.RecordSent(bytes.Length);
            foreach (var client in steamSnapshot)
            {
                if (!_steamBridge.TrySend(client.SteamId.m_SteamID, sendType, channel, bytes, out _))
                    NetTrafficDiagnostics.RecordSendError();
            }
            return;
        }

        List<ClientConnection> snapshot;
        lock (_clientsLock)
        {
            snapshot = new List<ClientConnection>(_clients.Count);
            foreach (var c in _clients.Values)
                snapshot.Add(c);
        }
        if (snapshot.Count == 0) return;
        var tasks = new Task[snapshot.Count];
        for (var i = 0; i < snapshot.Count; i++)
            tasks[i] = SendLineToClientSafe(snapshot[i], line);
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task SendKnownUsersToSteamClientSafe(SteamClientConnection connection)
    {
        List<RemotePlayerState> snapshot;
        lock (_sync)
        {
            if (_remotes.Count == 0)
                return;
            snapshot = new List<RemotePlayerState>(_remotes.Values);
        }

        foreach (var state in snapshot)
        {
            var username = state.Username;
            if (string.IsNullOrWhiteSpace(username))
                continue;
            var line = BuildTaggedLine("USER", state.Id, username);
            await SendLineToSteamClientSafe(connection, line).ConfigureAwait(false);
            await SendLineToSteamClientSafe(connection, BuildReadyLine(state.Id, state.Ready)).ConfigureAwait(false);
            await SendLineToSteamClientSafe(connection, BuildCoopStateLine(state.Id, state.CoopId, state.HasContinueSave)).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(state.Skin))
            {
                var skinLine = BuildTaggedLine("SKIN", state.Id, state.Skin);
                await SendLineToSteamClientSafe(connection, skinLine).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(state.Head))
            {
                var headLine = BuildTaggedLine("HEAD", state.Id, state.Head);
                await SendLineToSteamClientSafe(connection, headLine).ConfigureAwait(false);
            }
        }
    }

    private async Task SendLineToStreamSafe(NetworkStream? stream, SemaphoreSlim? sendLock, string line)
    {
        if (stream == null || sendLock == null || _disposed || string.IsNullOrEmpty(line))
            return;

        var encoded = ProtocolWire.Encode(line, MaxProtocolLineChars);
        if (!encoded.Success)
        {
            _log.Warning("[NetNode] Rejected TCP protocol line: {Error}", encoded.Error);
            return;
        }
        var bytes = encoded.Bytes;
        NetTrafficDiagnostics.RecordSent(bytes.Length);

        var realtime = IsDroppableTcpRealtimeLine(line);
        var token = _cts?.Token ?? CancellationToken.None;
        var locked = false;
        try
        {
            // Position and visual animation packets become obsolete immediately. If a previous TCP
            // write is still in flight, drop only those stale visual packets instead of creating an
            // unbounded chain of Tasks waiting on the send semaphore. Full mob snapshots, HP,
            // control, death and hit lines remain reliable and ordered.
            if (realtime)
            {
                locked = await sendLock.WaitAsync(0).ConfigureAwait(false);
                if (!locked)
                    return;
            }
            else
            {
                await sendLock.WaitAsync(token).ConfigureAwait(false);
                locked = true;
            }

            await stream.WriteAsync(bytes.AsMemory(0, bytes.Length), token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            NetTrafficDiagnostics.RecordSendError();
            LogSendErrorThrottled(ex.Message);
        }
        finally
        {
            if (locked)
            {
                try { sendLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private long _sendErrorLogWindowStartMs = long.MinValue;
    private int _sendErrorsSuppressed;

    /// <summary>
    /// A broken socket fails every write until it is cleaned up, hundreds per second. Logging each
    /// one on the game's process caused hitches; one line per two seconds says the same thing.
    /// </summary>
    private void LogSendErrorThrottled(string message)
    {
        var now = Environment.TickCount64;
        int suppressed;
        lock (_sendErrorLogLock)
        {
            if (now - _sendErrorLogWindowStartMs < 2000)
            {
                _sendErrorsSuppressed++;
                return;
            }

            suppressed = _sendErrorsSuppressed;
            _sendErrorsSuppressed = 0;
            _sendErrorLogWindowStartMs = now;
        }

        if (suppressed > 0)
            _log.Warning("[NetNode] send error: {msg} ({Suppressed} more send errors in the previous 2 s not logged)", message, suppressed);
        else
            _log.Warning("[NetNode] send error: {msg}", message);
    }

    private readonly object _sendErrorLogLock = new();

    private Task SendLineToSteamClientSafe(SteamClientConnection client, string line, EP2PSend? sendType = null)
    {
        if (_steamBridge == null)
            return Task.CompletedTask;
        var encoded = ProtocolWire.Encode(line, MaxProtocolLineChars);
        if (!encoded.Success)
        {
            _log.Warning("[NetNode] Rejected Steam payload for {SteamId}: {Error}", client.SteamId.m_SteamID, encoded.Error);
            return Task.CompletedTask;
        }
        var bytes = encoded.Bytes;
        NetTrafficDiagnostics.RecordSent(bytes.Length);
        var st = sendType ?? ResolveSteamSendType(line, bytes.Length);
        if (!_steamBridge.TrySend(client.SteamId.m_SteamID, st, SteamP2PChannelHostToClient, bytes, out var err))
            _log.Warning("[NetNode] Steam send failed to {SteamId}: {Error}", client.SteamId.m_SteamID, err);
        return Task.CompletedTask;
    }

    private Task SendLineToSteamBridgeSafe(ulong steamId, string line, int channel)
    {
        if (_steamBridge == null || steamId == 0UL)
            return Task.CompletedTask;

        if (!ProtocolWire.TryEncode(line, (int)Math.Min((uint)MaxProtocolLineChars, SteamMaxPacketSizeBytes), out var bytes))
        {
            _log.Warning(
                "[NetNode] Steam payload too large for {SteamId} (protocol limit {Limit} bytes)",
                steamId,
                MaxProtocolLineChars);
            return Task.CompletedTask;
        }
        NetTrafficDiagnostics.RecordSent(bytes.Length);
        var sendType = ResolveSteamSendType(line, bytes.Length);

        if (!_steamBridge.TrySend(steamId, sendType, channel, bytes, out var err))
        {
            NetTrafficDiagnostics.RecordSendError();
            var ctx = line.StartsWith("HELLO", StringComparison.Ordinal) ? " HELLO" : string.Empty;
            _log.Warning("[NetNode] Steam send failed to {SteamId}: {Error}{Context}", steamId, err, ctx);
        }
        return Task.CompletedTask;
    }
}
