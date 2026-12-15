using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Steamworks;

namespace DeadCellsMultiplayerMod.Tools;

/// <summary>
/// Test only: carries the Steam transport between two games on one PC.
/// </summary>
/// <remarks>
/// Steam refuses two sessions of one account, so local tests always ran the LAN transport, and
/// everything specific to the Steam one (its receive loop, handshake, peer registry, channels,
/// 1200-byte unreliable limit, rejoin under the same id) was never executed outside real play.
/// This stands in for Steam itself; the mod's Steam code above it is the real one. Like Steam it
/// keeps its "session" when a peer dies, and never says that the peer is gone.
///
/// Off unless DCCM_TEST_HARNESS=1 and DCCM_TEST_STEAM=1 are set when the game starts.
/// </remarks>
internal sealed class LoopbackSteamBridge : ISteamP2PBridge
{
    internal const ulong HostSteamId = 76561190000000001UL;
    private const int Port = 27961;
    private const int UnreliableLimitBytes = 1200;

    internal static readonly bool Enabled =
        TestHarness.Enabled &&
        string.Equals(Environment.GetEnvironmentVariable("DCCM_TEST_STEAM"), "1", StringComparison.Ordinal);

    private readonly NetRole _role;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<SteamP2PWorkerPacket> _packets = new();
    private readonly ConcurrentQueue<string> _warnings = new();
    private readonly ConcurrentDictionary<ulong, Peer> _peers = new();
    private readonly TcpListener? _listener;

    private sealed class Peer(TcpClient socket)
    {
        public readonly TcpClient Socket = socket;
        public readonly object Gate = new();
    }

    public bool IsRunning => !_cts.IsCancellationRequested;
    public ulong LocalSteamId { get; }
    public SteamConnect.HostLobbyResult? HostLobbyResult { get; }

    internal LoopbackSteamBridge(NetRole role)
    {
        _role = role;
        if (role == NetRole.Host)
        {
            LocalSteamId = HostSteamId;
            HostLobbyResult = new SteamConnect.HostLobbyResult { Success = true, LobbyId = 1UL, PersonaName = "Loopback" };
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Start();
            _ = Task.Run(AcceptLoop);
        }
        else
        {
            // Stable across restarts, as a real account is.
            LocalSteamId = ulong.TryParse(Environment.GetEnvironmentVariable("DCCM_TEST_STEAM_ID"), out var id) ? id : HostSteamId + 1;
        }
    }

    private async Task AcceptLoop()
    {
        while (IsRunning)
        {
            try { StartReading(await _listener!.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false), 0UL); }
            catch { return; }
        }
    }

    private void StartReading(TcpClient socket, ulong knownId)
    {
        socket.NoDelay = true;
        var link = NetConditionSimulator.Enabled
            ? new NetConditionSimulator.Link(_role == NetRole.Host ? "steam host<-client" : "steam client<-host", hostReceiver: _role == NetRole.Host)
            : null;
        var remote = knownId;
        var channel = _role == NetRole.Host ? NetNode.SteamP2PChannelClientToHost : NetNode.SteamP2PChannelHostToClient;
        void Deliver(string line) => _packets.Enqueue(new SteamP2PWorkerPacket(remote, channel, line + "\n"));

        if (link != null)
            _ = Task.Run(() => link.PumpAsync(line => { Deliver(line); return ValueTask.CompletedTask; }, _cts.Token));

        _ = Task.Run(async () =>
        {
            var header = new byte[12];
            try
            {
                var stream = socket.GetStream();
                while (IsRunning)
                {
                    await stream.ReadExactlyAsync(header, _cts.Token).ConfigureAwait(false);
                    var body = new byte[BitConverter.ToInt32(header, 0)];
                    await stream.ReadExactlyAsync(body, _cts.Token).ConfigureAwait(false);
                    remote = BitConverter.ToUInt64(header, 4);
                    _peers[remote] = _peers.TryGetValue(remote, out var known) && ReferenceEquals(known.Socket, socket) ? known : new Peer(socket);

                    foreach (var line in Encoding.UTF8.GetString(body).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (link != null) link.Enqueue(line);
                        else Deliver(line);
                    }
                }
            }
            catch
            {
                // Silent on purpose: Steam does not report a vanished peer promptly either.
            }
        });
    }

    public bool TrySend(ulong steamId, EP2PSend sendType, int channel, byte[] payload, out string error)
    {
        error = string.Empty;
        if (sendType == EP2PSend.k_EP2PSendUnreliable && payload.Length > UnreliableLimitBytes)
        {
            error = $"unreliable packet of {payload.Length} bytes refused";
            return false;
        }

        try
        {
            if (!_peers.TryGetValue(steamId, out var peer))
            {
                if (_role == NetRole.Host)
                    return true; // Steam accepts a send to anybody; nothing arrives.
                var socket = new TcpClient();
                socket.Connect(IPAddress.Loopback, Port);
                peer = _peers[steamId] = new Peer(socket);
                StartReading(socket, steamId);
            }

            var frame = new byte[12 + payload.Length];
            BitConverter.TryWriteBytes(frame.AsSpan(0), payload.Length);
            BitConverter.TryWriteBytes(frame.AsSpan(4), LocalSteamId);
            payload.CopyTo(frame, 12);
            lock (peer.Gate)
                peer.Socket.GetStream().Write(frame);
        }
        catch (Exception)
        {
            if (_role == NetRole.Client)
                _peers.TryRemove(steamId, out _);
        }
        return true;
    }

    public bool TryClosePeer(ulong steamId)
    {
        if (_peers.TryRemove(steamId, out var peer))
            peer.Socket.Close();
        return true;
    }

    public bool TrySetRichPresence(string key, string value, out string error) { error = string.Empty; return true; }
    public bool TryClearRichPresence(out string error) { error = string.Empty; return true; }
    public bool TryReadPacket(out SteamP2PWorkerPacket packet) => _packets.TryDequeue(out packet);
    public bool TryReadWarning(out string warning) => _warnings.TryDequeue(out warning!);
    public bool TryReadSessionFail(out ulong steamId) { steamId = 0UL; return false; }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        foreach (var peer in _peers.Values)
        {
            try { peer.Socket.Close(); } catch { }
        }
    }
}
