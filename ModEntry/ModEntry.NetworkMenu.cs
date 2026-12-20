using System.Net;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;

namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        private IPEndPoint BuildEndpoint(string ipText, int port)
        {
            if (port <= 0 || port > 65535) port = 1234;
            if (!IPAddress.TryParse(ipText, out var ip))
            {
                ip = IPAddress.Loopback;
            }
            return new IPEndPoint(ip, port);
        }

        /// <summary>
        /// Hosting binds EVERY interface. Binding the address typed in the menu meant the default
        /// 127.0.0.1 produced a loopback-only listener, so no second machine could ever connect
        /// over LAN, VPN or a forwarded port — the IP field is what a joining CLIENT dials, not
        /// what the host binds. IPAddress.Any covers loopback (same-PC testing), LAN, VPN and WAN
        /// from a single listener.
        /// </summary>
        private static IPEndPoint BuildHostBindEndpoint(int port)
        {
            if (port <= 0 || port > 65535) port = 1234;
            return new IPEndPoint(IPAddress.Any, port);
        }

        public void StartHostFromMenu(string ipText, int port)
            => StartHostFromMenu(ipText, port, false);

        internal void StartHostFromMenu(string ipText, int port, bool testLoopback)
        {
            var ep = LocalCoop.LocalSeat.Current != null || (testLoopback && Tools.TestHarness.Enabled)
                ? new IPEndPoint(IPAddress.Loopback, port)
                : BuildHostBindEndpoint(port);
            StartHostWithEndpoint(ep);
        }

        public void StartClientFromMenu(string ipText, int port)
        {
            var ep = BuildEndpoint(ipText, port);
            StartClientWithEndpoint(ep);
        }

        internal void StartSteamHostFromMenu(
            int hostPort,
            SteamConnect.SteamLobbyVisibility visibility)
        {
            StartHostWithSteamTransport(hostPort, visibility);
        }

        public void StartSteamClientFromMenu(ulong hostSteamId)
        {
            StartClientWithSteamTransport(hostSteamId);
        }

        private void StartHostCore(Func<NetNode> createHost)
        {
            BeginNetworkSession(createHost);
            _net?.SendHpMultipliers();
        }

        private void BeginNetworkSession(Func<NetNode> create)
        {
            if (CoopSession.Current != null)
                ReleaseNetworkSession("replace", notify: false);
            else
                ResetNetworkState();
            CoopSession.Open(create());
            // The title screen can still hold the single-player User. Now the
            // multiplayer store is active, resolve both cosmetics before joining.
            _ConnectionUI.RefreshLocalHeroCosmeticsForSaveSlot();
            ConnectionUI.NotifyConnectionsChanged();
        }

        private void StartHostWithEndpoint(IPEndPoint ep)
        {
            StartHostCore(() => NetNode.CreateHost(Logger, ep));
            var lep = _net?.ListenerEndpoint;
            if (lep != null)
                Logger.Information($"[NetMod] Host listening at {lep.Address}:{lep.Port}");
            LogHostJoinAddresses(ep.Port);
        }

        /// <summary>
        /// Logs exactly what a joining player should type. Without this, a LAN/port-forward host
        /// has no in-game way to discover which address to share or which port to forward.
        /// </summary>
        private void LogHostJoinAddresses(int port)
        {
            try
            {
                var addresses = new List<string>();
                foreach (var addr in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                        continue;
                    if (IPAddress.IsLoopback(addr))
                        continue;
                    addresses.Add(addr.ToString());
                }

                if (addresses.Count > 0)
                {
                    Logger.Information(
                        "[NetMod] Same-network players join at: {Addresses} (port {Port})",
                        string.Join(" or ", addresses),
                        port);
                }
                else
                {
                    Logger.Information(
                        "[NetMod] No LAN IPv4 address detected; only same-PC joins (127.0.0.1:{Port}) will work",
                        port);
                }

                Logger.Information(
                    "[NetMod] Over the internet: forward TCP port {Port} to this PC, then share your public IP",
                    port);
            }
            catch (Exception ex)
            {
                Logger.Debug("[NetMod] Could not enumerate local addresses: {Message}", ex.Message);
            }
        }

        private void StartClientCore(Func<NetNode> createClient)
        {
            var main = dc.Main.Class.ME;
            if (main?.user != null)
                GameDataSync.RestoreOriginalUserState(main.user, true);
            BeginNetworkSession(createClient);
        }

        private void StartClientWithEndpoint(IPEndPoint ep)
        {
            StartClientCore(() => NetNode.CreateClient(Logger, ep));
            Logger.Information($"[NetMod] Client connecting to {ep.Address}:{ep.Port}");
        }

        private void StartHostWithSteamTransport(
            int hostPort,
            SteamConnect.SteamLobbyVisibility visibility)
        {
            if (!_ready)
            {
                Logger.Warning("[NetMod] Steam host start rejected: OnGameEndInit not yet run");
                return;
            }
            StartHostCore(() => NetNode.CreateSteamHost(Logger, hostPort, visibility));
            var lobby = _net?.HostLobbyResult;
            if (lobby?.Success == true)
            {
                Logger.Information(
                    "[NetMod] Host started with Steam P2P transport lobbyId={LobbyId}",
                    lobby.LobbyId);
            }
            else
            {
                Logger.Warning(
                    "[NetMod] Steam host worker/lobby did not start: {Error}",
                    lobby?.Error ?? "No worker startup result");
            }
        }

        private void StartClientWithSteamTransport(ulong hostSteamId)
        {
            if (!_ready)
            {
                Logger.Warning("[NetMod] Steam client start rejected: OnGameEndInit not yet run");
                return;
            }
            StartClientCore(() => NetNode.CreateSteamClient(Logger, hostSteamId));
            Logger.Information("[NetMod] Client connecting via Steam P2P to hostSteamId={HostSteamId}", hostSteamId);
        }

        public void StopNetworkFromMenu() => LobbySession.StopNetworkFromMenu("external");

        internal void ReleaseNetworkSession(string reason, bool notify = true)
        {
            EndFusion(null,false);
            var node = CoopSession.Detach(reason);
            if (node == null) return;
            try
            {
                if (notify && node.IsAlive)
                    node.SendControlAndFlush(node.IsHost ? "KICK" : "BYE", 500);
            }
            catch (Exception ex) { Logger.Warning(ex, "[CoopSession] Could not flush disconnect"); }
            finally
            {
                try { node.Dispose(); }
                catch (Exception ex) { Logger.Warning(ex, "[CoopSession] Transport disposal failed"); }
                if (!node.IsHost)
                {
                    try
                    {
                        var localUser = dc.Main.Class.ME?.user ?? game?.user;
                        if (localUser != null)
                            GameDataSync.RestoreOriginalUserState(localUser, clearRemote: true);
                    }
                    catch (Exception ex) { Logger.Warning(ex, "[CoopSession] User restore failed"); }
                }
                LobbySession.SetRole(NetRole.None);
                try { MultiplayerModUI.lifeUI.MultiplayerUI.ReleaseSession(); }
                catch (Exception ex) { Logger.Warning(ex, "[CoopSession] HUD cleanup failed"); }
                try { MultiplayerModUI.LevelExit.LevelExitSync.ReleaseSession(); }
                catch (Exception ex) { Logger.Warning(ex, "[CoopSession] Door cleanup failed"); }
                try { Interaction.InteractionSync.ReleaseSession(); }
                catch (Exception ex) { Logger.Warning(ex, "[CoopSession] Interaction cleanup failed"); }
                ResetNetworkState();
                DisposeCoopGhostRuntimeForWorldTeardown();
                ConnectionUI.NotifyConnectionsChanged();
            }
        }
    }
}
