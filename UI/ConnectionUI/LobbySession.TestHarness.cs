using dc.pr;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;

namespace DeadCellsMultiplayerMod
{
    /// <summary>
    /// Menu actions for Tools/TestHarness. Each one runs exactly what the matching menu button
    /// runs, so a test driven this way exercises the same code as a player clicking through.
    /// </summary>
    internal static partial class LobbySession
    {
        internal static string RunTestMenuCommand(string action, string? argument)
        {
            var screen = GetTitleScreen();
            if (screen == null)
                return "ERR no title screen";

            if ((action == "host" || action == "join") && argument != null)
            {
                if (!int.TryParse(argument, out var port) || port < 1024 || port > 65535)
                    return "ERR invalid loopback port";
                _mpIp = "127.0.0.1";
                _mpPort = port;
            }

            switch (action)
            {
                case "localseats" when _role == NetRole.None && Environment.GetEnvironmentVariable("DCMM_TEST_PROFILE_ROOT") != null:
                    var seats = argument?.Split(',');
                    if (seats?.Length != 3 || !int.TryParse(seats[0], out int host) || !int.TryParse(seats[1], out int guest) ||
                        !LocalCoop.LocalControls.ValidSlots(host - 1, guest - 1)) return "ERR invalid local slots";
                    InitLocalSettings();
                    _localHostSlot = host - 1;
                    _localGuestSlot = guest - 1;
                    _localGuestName = CleanUsername(seats[2]);
                    ShowLocalSetup(screen);
                    return "OK local slots";
                case "local" when _role == NetRole.None && Environment.GetEnvironmentVariable("DCMM_TEST_PROFILE_ROOT") != null:
                    if (argument == null) ShowLocalSetup(screen);
                    else CreateLocalLobby(screen, argument);
                    return $"OK local role={_role}";
                case "setup" when _role == NetRole.None:
                    ShowConnectionMenu(screen, NetRole.Host);
                    return "OK setup";
                case "username" when _role == NetRole.None:
                    EditUsername(screen);
                    return "OK username";
                case "host":
                    _menuSelection = NetRole.Host;
                    _menuTransport = ConnectionTransport.Lan;
                    StartHostServerOnly(testLoopback: argument != null);
                    ShowHostStatusMenu(screen);
                    screen.ShouldAutoHideConnectionUI(true);
                    return $"OK hosting role={_role}";

                case "join":
                    _menuSelection = NetRole.Client;
                    _menuTransport = ConnectionTransport.Lan;
                    StartNetwork(NetRole.Client, screen);
                    ShowClientWaitingMenu(screen);
                    screen.ShouldAutoHideConnectionUI(true);
                    return $"OK joining {_mpIp}:{_mpPort} role={_role}";

                // The same two over the Steam transport, carried by Tools/LoopbackSteamBridge.
                case "hoststeam" when Tools.LoopbackSteamBridge.Enabled:
                    _menuSelection = NetRole.Host;
                    _menuTransport = ConnectionTransport.Steam;
                    StartHostServerOnly();
                    ShowHostStatusMenu(screen);
                    screen.ShouldAutoHideConnectionUI(true);
                    return $"OK hosting over loopback Steam role={_role}";

                case "joinsteam" when Tools.LoopbackSteamBridge.Enabled:
                    _menuSelection = NetRole.Client;
                    _menuTransport = ConnectionTransport.Steam;
                    _steamHostSteamId = Tools.LoopbackSteamBridge.HostSteamId;
                    StartNetwork(NetRole.Client, screen);
                    ShowClientWaitingMenu(screen);
                    screen.ShouldAutoHideConnectionUI(true);
                    return $"OK joining over loopback Steam role={_role}";

                case "slot" when LocalCoop.LocalSeat.Current == null:
                {
                    if (!int.TryParse(argument, out var slotNumber) || slotNumber < 1)
                        return "ERR slot number";
                    _preferredMultiplayerSaveSlot = slotNumber - 1;
                    SetCurrentSaveSlot(slotNumber - 1);
                    NotifyMultiplayerSaveSlotChanged();
                    return $"OK slot {slotNumber}";
                }

                case "ready":
                    SetLocalReady(true, sendToRemote: true, refreshMenu: true);
                    return "OK ready";

                case "newgame":
                    StartHostRunNormalMode(screen);
                    return "OK newgame requested";

                case "continue":
                    ContinueHostRun(screen);
                    return "OK continue requested";

                default:
                    return "ERR unknown menu action";
            }
        }
    }
}
