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

            switch (action)
            {
                case "host":
                    _menuSelection = NetRole.Host;
                    _menuTransport = ConnectionTransport.Lan;
                    StartHostServerOnly();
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

                case "slot":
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
