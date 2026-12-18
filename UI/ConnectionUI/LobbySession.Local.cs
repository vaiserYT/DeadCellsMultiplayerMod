using dc.pr;
using ModCore.Modules;
using DeadCellsMultiplayerMod.LocalCoop;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    private enum LocalStart { WaitForTitle, Preparing, Starting, Connected, Finished }
    private static LocalStart _localStart;
    private static long _localTitleAt;
    private static int _shownGuestProgress;

    private static Task? _guest;
    private static (string ip, int port, string user) _beforeLocal;
    private static bool _closingGuest;
    internal static string LocalText(string en, string ru) =>
        dc.Main.Class.ME?.options?.lang?.ToString()?.StartsWith("ru", StringComparison.OrdinalIgnoreCase) == true ? ru : en;

    private static int _localHostSlot = -1, _localGuestSlot;
    private static string _localHostName = "", _localGuestName = "Player 2";
    private static string _controls = "keyboard";

    private static void InitLocalSettings()
    {
        if (_localHostSlot >= 0) return;
        _localHostSlot = Math.Clamp(ResolveSaveSlotNumber(null), 0, LocalControls.SlotCount - 1);
        _localGuestSlot = _localHostSlot == 0 ? 1 : 0;
        _localHostName = string.IsNullOrWhiteSpace(_username) || _username == "guest" ? "Player 1" : _username;
    }

    private static void ShowLocalSetup(TitleScreen screen)
    {
        InitLocalSettings();
        UiBegin();
        UiInfo(LocalText("Local co-op", "Локальная игра"), 0xF7FC65);
        UiInfo(LocalText("Choose a name and a different save for each player.", "Выберите имена и разные сохранения для игроков."), 0x9098A8);
        for (int i = 0; i < 2; i++)
        {
            bool host = i == 0;
            string name = host ? _localHostName : _localGuestName;
            int slot = host ? _localHostSlot : _localGuestSlot;
            string player = LocalText("Player ", "Игрок ") + (i + 1);
            UiButton(name, () => OpenTextInput(screen, player, name, value =>
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    string clean = string.Concat(CleanUsername(value).EnumerateRunes().Take(24));
                    if (host) _localHostName = clean;
                    else _localGuestName = clean;
                }
                ShowLocalSetup(screen);
            }), LocalText("Edit name", "Изменить имя"));
            UiButton(FormatLocalized("Save: Slot {0}", slot + 1), () => ShowLocalSlots(screen, host),
                LocalText("Choose save", "Выбрать сохранение"));
        }
        string device = _controls switch
        {
            "mixed" => LocalText("Keyboard and gamepad", "Клавиатура и геймпад"),
            "pads" => LocalText("Two gamepads", "Два геймпада"),
            _ => LocalText("Shared keyboard", "Одна клавиатура")
        };
        UiButton(device, () => ShowLocalControls(screen), LocalText("Change controls", "Изменить управление"));
        UiButton(LocalText("Create lobby", "Создать лобби"), () => CreateLocalLobby(screen, _controls),
            LocalText("Auto displays   F8 layout   F9 swap", "Автоэкраны   F8 вид   F9 поменять"), LocalControls.ValidSlots(_localHostSlot, _localGuestSlot), 0x59D5FF);
        UiButton(Localize("Back"), () => ShowMultiplayerMenu(screen), Localize("Back to multiplayer menu"));
        UiCommit(page: MenuPage.Seats);
    }

    // The native picker belongs to the title screen. Only remember whose choice
    // is being edited here. Neither seat takes over options.curSlot until launch.
    private static bool? _pickingLocalHost;
    private static int _localHighlight;

    private static void ShowLocalSlots(TitleScreen screen, bool host)
    {
        _pickingLocalHost = host;
        _localHighlight = host ? _localHostSlot : _localGuestSlot;
        OpenMultiplayerSlotMenu(screen);
    }

    private static bool LocalSlotAllowed(int slot) => _pickingLocalHost switch
    {
        true => LocalControls.ValidSlots(slot, _localGuestSlot),
        false => LocalControls.ValidSlots(_localHostSlot, slot),
        null => true
    };

    private static string LocalPickerTitle(bool busy)
    {
        string player = _pickingLocalHost == true ? "1" : "2";
        string other = player == "1" ? "2" : "1";
        return busy ? LocalText($"In use by Player {other}", $"Занято игроком {other}") :
            LocalText($"Player {player}  /  Co-op saves", $"Игрок {player}  /  Сохранения");
    }

    private static void ShowLocalControls(TitleScreen screen)
    {
        void Select(string mode) { _controls = mode; ShowLocalSetup(screen); }
        UiBegin();
        UiInfo(LocalText("Controls", "Управление"), 0xF7FC65);
        UiInfo(LocalText("F8 changes layout. F9 swaps screens.", "F8 меняет разделение экрана. F9 меняет игроков местами."), 0x9098A8);
        UiButton(LocalText("Shared keyboard", "Одна клавиатура"), () => Select("keyboard"),
            LocalText("P1   WASD + J/K      P2   Custom keys", "И1   WASD + J/K      И2   Свои клавиши"), textColor: _controls == "keyboard" ? 0x59D5FF : null);
        UiButton(LocalText("Keyboard and gamepad", "Клавиатура и геймпад"), () => Select("mixed"),
            LocalText("P1 WASD + J/K    P2 Gamepad", "И1 WASD + J/K    И2 Геймпад"), textColor: _controls == "mixed" ? 0x59D5FF : null);
        UiButton(LocalText("Two gamepads", "Два геймпада"), () => Select("pads"),
            LocalText("Connect both controllers first.", "Подключите оба геймпада."), textColor: _controls == "pads" ? 0x59D5FF : null);
        UiButton(LocalText("Player 2 keys", "Клавиши игрока 2"), () => ShowBindings(screen, 0),
            LocalText("Change keyboard bindings", "Настроить клавиши"));
        var bindings = LocalBindings.Load();
        UiButton(LocalText("USB adapter", "USB-адаптер") + (bindings.AdapterMode switch
        {
            1 => "   Square 4 / Triangle 1",
            2 => "   Square 1 / Triangle 4",
            _ => "   " + LocalText("Auto", "Авто")
        }), () =>
        {
            bindings.AdapterMode = (bindings.AdapterMode + 1) % 3;
            bindings.Save();
            ShowLocalControls(screen);
        }, LocalText("Switch PS2 button layout", "Сменить раскладку PS2"));
        UiButton(Localize("Back"), () => ShowLocalSetup(screen), Localize("Back to multiplayer menu"));
        UiCommit(page: MenuPage.Controls);
    }

    private static void CreateLocalLobby(TitleScreen screen, string controls)
    {
        InitLocalSettings();
        if (!LocalControls.ValidSlots(_localHostSlot, _localGuestSlot) || LocalSeat.Current != null || _role != NetRole.None || NetRef?.IsAlive == true ||
            controls is not ("keyboard" or "mixed" or "pads")) return;
        _beforeLocal = (_mpIp, _mpPort, _username);
        try
        {
            var pair = Guid.NewGuid();
            var port = LocalLaunch.PickPort();
            // No game level exists here. A launcher error must not cause a
            // save deserialization, a network session or a world teardown.
            _localStart = LocalStart.Preparing;
            LocalSeat.StartMenuHost(pair, controls == "pads" ? Device.Pad1 : Device.KeyboardLeft, port);
            _localTitleAt = Environment.TickCount64;
            _guest = LocalGuest.Start(pair, port, controls, _localGuestName, _localHostSlot, _localGuestSlot);
            ShowLocalPreparation(screen, 0);
            screen.ShouldAutoHideConnectionUI(true);
        }
        catch (Exception ex)
        {
            _log?.Error(ex, "[LocalCoop] Creation failed");
            LocalFailed(screen);
        }
    }

    private static void ShowLocalPreparation(TitleScreen screen, int progress)
    {
        _shownGuestProgress = progress;
        UiBegin();
        UiInfo(LocalText("Local co-op", "Локальная игра"), 0xF7FC65);
        UiInfo(GuestLoadingText(progress), 0x9098A8);
        UiButton(LocalText("Cancel", "Отмена"), () =>
        {
            if (_localStart != LocalStart.Preparing) return;
            EndLocalLobby();
            ShowLocalSetup(screen);
        });
        UiCommit();
    }

    private static void StartPreparedLocalHost(TitleScreen screen, LocalSeat seat)
    {
        _localStart = LocalStart.Starting;
        _mpPort = seat.Port;
        _mpIp = "127.0.0.1";
        _username = _localHostName;
        _preferredMultiplayerSaveSlot = _localHostSlot;
        if (dc.Main.Class.ME?.options is { } options) options.curSlot = _localHostSlot;
        _menuTransport = ConnectionTransport.Lan;
        _menuSelection = NetRole.Host;
        StartHostServerOnly();
        if (NetRef?.IsAlive != true || NetRef.ListenerEndpoint?.Port != _mpPort)
            throw new InvalidOperationException("Local listener unavailable");
        seat.PublishHost();
        ShowHostStatusMenu(screen);
    }

    internal static string GuestLoadingText(int progress) => progress switch
    {
        >= 103 => LocalText("Starting Player 2…", "Запускаем игру для игрока 2…"),
        102 => LocalText("Preparing the mod for Player 2…", "Подготовка мода для игрока 2…"),
        >= 1 => LocalText("Copying game data", "Копирование ресурсов") + $"   {progress - 1}%",
        _ => LocalText("Preparing Player 2…", "Подготовка игрока 2…")
    };

    private static void LocalFailed(TitleScreen screen)
    {
        bool windowFault = LocalSeat.Current?.Fault == true;
        if (_localStart == LocalStart.Preparing) EndLocalLobby();
        else StopNetworkFromMenu("local_failed");
        ShowConnectionErrorPopup(screen, LocalText("Local co-op", "Локальная игра"),
            windowFault
                ? LocalText("Split-screen setup failed. See [LocalCoop] in log_latest.log.",
                    "Ошибка разделения экрана. См. [LocalCoop] в log_latest.log.")
                : LocalText("Player 2 could not start. See [LocalCoop] in log_latest.log.",
                    "Игрок 2 не запущен. См. [LocalCoop] в log_latest.log."), () => ShowLocalSetup(screen));
    }

    private static void EndLocalLobby()
    {
        if (LocalSeat.Current is not { MenuHost: true } seat) return;
        seat.Stop();
        _guest = null;
        (_mpIp, _mpPort, _username) = _beforeLocal;
        _localStart = LocalStart.WaitForTitle;
        _localTitleAt = 0;
    }

    // Both copies use the usual co-op launch handshake, including save ownership
    // and level generation. Only initial pairing and Ready are automated.
    private static void TickLocalPair(LocalSeat seat)
    {
        if (seat.SharedGuest && (_closingGuest || seat.ShouldExit() || seat.Fault))
        {
            if (!_closingGuest)
            {
                _closingGuest = true;
                seat.HideGuest();
                _localTitleAt = Environment.TickCount64;
                bool run = NeedsRunExit();
                StopNetworkFromMenu("local_guest_exit");
                if (run) ForceExitToMainMenu();
                return;
            }
            if ((GetTitleScreen() != null && !NeedsRunExit()) || Environment.TickCount64 - _localTitleAt > 5000)
            {
                seat.Stop();
                dc.hxd.System.Class.exit.Invoke();
            }
            return;
        }
        if (seat.MenuHost && !_inActualRun && (seat.Fault || _guest?.IsCompleted == true) && GetTitleScreen() is { } title)
        {
            LocalFailed(title);
            return;
        }
        if (_localStart == LocalStart.Finished) return;
        if (_inActualRun)
        {
            _localStart = LocalStart.Finished;
            return;
        }
        var screen = GetTitleScreen();
        if (screen == null) return;
        var now = Environment.TickCount64;
        if (_localTitleAt == 0) _localTitleAt = now;
        if (now - _localTitleAt < 1500) return;
        if (now - _localTitleAt > (seat.MenuHost ? 300000 : 90000))
        {
            _log?.Warning("[LocalCoop] Lobby startup timed out");
            if (seat.MenuHost) LocalFailed(screen);
            else _localStart = LocalStart.Finished;
            return;
        }
        if (seat.MenuHost && _localStart == LocalStart.Preparing)
        {
            if (!seat.GuestWindowReady)
            {
                var progress = seat.GuestProgress;
                if (_shownGuestProgress != progress) ShowLocalPreparation(screen, progress);
                return;
            }
            try { StartPreparedLocalHost(screen, seat); }
            catch (Exception ex)
            {
                _log?.Error(ex, "[LocalCoop] Host startup failed");
                LocalFailed(screen);
            }
            return;
        }
        if (_localStart == LocalStart.WaitForTitle)
        {
            if (_role != NetRole.None || (seat.Seat == 1 && !seat.HostReady)) return;
            _localStart = LocalStart.Starting;
            _mpIp = "127.0.0.1";
            _mpPort = seat.Port;
            var name = Environment.GetEnvironmentVariable("DCMM_LOCAL_NAME");
            _username = string.IsNullOrWhiteSpace(name) ? $"Player {seat.Seat + 1}" : CleanUsername(name);
            _menuTransport = ConnectionTransport.Lan;
            if (seat.Seat == 0)
            {
                _menuSelection = NetRole.Host;
                StartHostServerOnly();
                ShowHostStatusMenu(screen);
            }
            else
            {
                _menuSelection = NetRole.Client;
                StartNetwork(NetRole.Client, screen);
                ShowClientWaitingMenu(screen);
            }
            screen.ShouldAutoHideConnectionUI(true);
            return;
        }
        var net = NetRef;
        if (net == null || !net.IsAlive) return;
        if (seat.Seat == 0 && !seat.HostReady && net.ListenerEndpoint?.Port == seat.Port)
            seat.PublishHost();
        if (!net.HasRemote || net.id <= 0) return;
        if (_localStart == LocalStart.Starting)
        {
            _localStart = LocalStart.Connected;
            SetLocalReady(true, sendToRemote: true, refreshMenu: true);
        }
        if (seat.Seat == 0 && AllPlayersReady())
        {
            _localStart = LocalStart.Finished;
            switch (seat.MenuHost ? "lobby" : Environment.GetEnvironmentVariable("DCMM_LOCAL_RUN"))
            {
                case "new": StartHostRunNormalMode(screen); break;
                case "continue" when IsHostContinueCompatible(out _): ContinueHostRun(screen); break;
                default: ShowHostStatusMenu(screen); break;
            }
        }
    }
}
