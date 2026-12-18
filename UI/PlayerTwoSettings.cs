using System.Runtime.InteropServices;
using dc.ui;
using DeadCellsMultiplayerMod.LocalCoop;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using static DeadCellsMultiplayerMod.LobbySession;

namespace DeadCellsMultiplayerMod.UI;

// Native Options widgets edit the physical input map. The guest's dc_options.json
// remains the private translation layer between LocalSeat and the game.
internal static class PlayerTwoSettings
{
    private static int _owner = -1, _action = -1;
    private static bool _pad;
    private static readonly HashSet<int> Held = new();
    private static uint _heldPad;
    private static int _padIndex;
    private static LocalBindings _profile = new();
    private static string Title => LocalText("Player 2 controls", "Управление игрока 2");
    private static string Keyboard => LocalText("Keyboard", "Клавиатура");
    private static string Gamepad => LocalText("Gamepad", "Геймпад");

    internal static void Install()
    {
        Hook_Options.showKeyboard += (orig, self) =>
        {
            if (LocalSeat.Current?.Seat == 1 || _owner == self.uniqId) Build(self, false);
            else orig(self);
        };
        Hook_Options.showGamepad += (orig, self) =>
        {
            if (LocalSeat.Current?.Seat == 1 || _owner == self.uniqId) Build(self, true);
            else orig(self);
        };
        Hook_Options.update += (orig, self) =>
        {
            if (_action >= 0 && _owner == self.uniqId)
            {
                Capture(self);
                return;
            }
            orig(self);
        };
    }

    internal static void Close(Options self)
    {
        if (self.uniqId != _owner) return;
        _owner = _action = -1;
        Held.Clear();
    }

    internal static void AddEntry(Options self)
    {
        Close(self);
        int offset = 5;
        self.addSimpleWidget(Title.AsHaxeString(), null, new HlAction(() =>
        {
            _owner = self.uniqId;
            Open(self, LocalSeat.Current is { Seat: 1, UsesKeyboard: false });
        }), Ref<int>.From(ref offset), null);
    }

    private static void Open(Options self, bool pad)
    {
        _action = -1;
        if (pad) self.setSection(new OptionsSection.S_Gamepad());
        else self.setSection(new OptionsSection.S_Keyboard());
    }

    private static string PadName(int index) => index switch
    {
        4 => "A / Cross", 5 => "B / Circle", 6 => "X / Square", 7 => "Y / Triangle",
        8 => "LB / L1", 9 => "RB / R1", 10 => "RT / R2", 11 => "LT / L2",
        12 => "R3", 13 => "Select", 14 => "Start", 20 => "L3", _ => "-"
    };

    private static void Build(Options self, bool pad)
    {
        _owner = self.uniqId;
        _action = -1;
        _pad = pad;
        _profile = LocalBindings.Load();
        _padIndex = LocalSeat.Current?.GuestPadIndex ?? 0;
        self.title.set_text($"{Title}   /   {(pad ? Gamepad : Keyboard)}".AsHaxeString());
        self.createScroller(0);
        void Row(string label, Action choose)
        {
            int offset = 5;
            self.addSimpleWidget(label.AsHaxeString(), null, new HlAction(() => choose()),
                Ref<int>.From(ref offset), self.scrollerFlow);
        }

        Row(pad ? Keyboard : Gamepad, () => Open(self, !pad));
        for (int i = 0; i < _profile.Keys.Length; i++)
        {
            int action = i;
            if (pad && !LocalBindings.PadAction(action)) continue;
            var binding = pad ? PadName(_profile.Pad[action]) : BindingName(_profile.Keys[action]);
            Row($"{BindingLabel(action)}     [ {binding} ]", () => Begin(self, action));
        }
        Row(LocalText("Restore defaults", "Сбросить назначения"), () =>
        {
            var settings = LocalBindings.Load();
            if (_pad) settings.Pad = LocalBindings.DefaultPad();
            else settings.Keys = LocalControls.Right.ToArray();
            Apply(self, settings);
        });
        Row(Localize("Back"), () => self.onQuit());
        self.updateScroller();
    }

    private static void Begin(Options self, int action)
    {
        LocalSeat.Current?.SuspendForCapture();
        Held.Clear();
        for (int k = 8; k <= 222; k++)
            if (GetAsyncKeyState(k) < 0) Held.Add(k);
        _heldPad = _pad ? LocalSeat.ReadPad(_padIndex, _profile) : 0;
        _action = action;
        string prompt = _pad ? LocalText("Press a button", "Нажмите кнопку") : LocalText("Press a key", "Нажмите клавишу");
        self.title.set_text($"{BindingLabel(action)}   /   {prompt}   (Esc)".AsHaxeString());
    }

    private static void Capture(Options self)
    {
        var seat = LocalSeat.Current;
        seat?.SuspendForCapture();
        if (seat != null && !seat.HasFocus) return;
        if (seat == null)
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
            if (pid != Environment.ProcessId) return;
        }
        for (int k = 8; k <= 222; k++)
        {
            if (k is 16 or 17 or 18 || (_pad && k != 27)) continue;
            var state = GetAsyncKeyState(k);
            if (state >= 0 && (state & 1) == 0) { Held.Remove(k); continue; }
            if (Held.Contains(k)) continue;
            Held.Add(k);
            if (k == 27) { Open(self, _pad); return; }
            Accept(self, k);
            return;
        }
        if (!_pad) return;
        uint current = LocalSeat.ReadPad(_padIndex, _profile);
        uint pressed = current & ~_heldPad;
        _heldPad = current;
        for (int i = 4; i <= 20; i++)
            if (LocalBindings.PadAction(i) && (pressed & (1u << i)) != 0)
            {
                Accept(self, i);
                return;
            }
    }

    private static void Accept(Options self, int code)
    {
        if (_pad ? !LocalBindings.PadAction(code) : !LocalBindings.Allowed(code))
        {
            self.title.set_text(LocalText("Reserved key. Try another (Esc)", "Клавиша занята. Выберите другую (Esc)").AsHaxeString());
            return;
        }
        var settings = LocalBindings.Load();
        if (_pad) settings.AssignPad(_action, code);
        else settings.Assign(_action, code);
        Apply(self, settings);
    }

    private static void Apply(Options self, LocalBindings settings)
    {
        bool saved = settings.Save();
        if (saved) LocalSeat.Current?.ReloadGuestProfile();
        Open(self, _pad);
        if (!saved) self.title.set_text(LocalText("Save failed", "Ошибка сохранения").AsHaxeString());
    }

#if DCMM_BETA
    internal static object Test(string[] args)
    {
        if (args.Length < 2 || !Tools.TestHarness.Enabled || LocalSeat.Current == null ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DCMM_TEST_PROFILE_ROOT")))
            return "ERR isolated local pair required";
        var menu = Options.Class.ME;
        if (args[1] == "open" && menu == null)
        {
            menu = new Options(null, null, null);
            menu.setSection(new OptionsSection.S_Main());
        }
        if (menu == null) return "ERR no options";
        switch (args[1])
        {
            case "keypage": menu.setSection(new OptionsSection.S_Keyboard()); break;
            case "padpage": menu.setSection(new OptionsSection.S_Gamepad()); break;
            case "select" when args.Length == 3 && int.TryParse(args[2], out var index):
                if (index < 0 || index >= menu.widgets.length) return "ERR invalid widget";
                bool scroll = true;
                menu.select(index, ref scroll);
                menu.onValidate();
                break;
            case "assign" when _action >= 0 && args.Length == 3 && int.TryParse(args[2], out var code):
                Accept(menu, code);
                break;
            case "back": menu.onQuit(); break;
            case "close": Close(menu); menu.destroy(); return "OK";
        }
        return new { menu.uniqId, menu.curWidgetId, count = menu.widgets.length, title = menu.title.text?.ToString(),
            editing = _owner == menu.uniqId, _action, _pad, keys = _profile.Keys, pad = _profile.Pad };
    }
#endif
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
}
