using dc.pr;
using DeadCellsMultiplayerMod.LocalCoop;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using System.Runtime.InteropServices;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    private static readonly string[] _actionNames =
        ["Left","Right","Up","Down","Jump","Roll","Primary attack","Secondary attack","Skill 1","Skill 2",
         "Interact","Heal","Homunculus","Map","Menu","Confirm","Camera left","Camera right","Camera up",
         "Camera down","Swap","Alternate swap","Ping","Cooperate"];
    private static readonly string[] _actionNamesRu =
        ["Влево","Вправо","Вверх","Вниз","Прыжок","Перекат","Осн. атака","Вторая атака","Навык 1","Навык 2",
         "Взаимодействие","Лечение","Гомункул","Карта","Меню","Выбор","Камера влево","Камера вправо","Камера вверх",
         "Камера вниз","Обмен","Доп. обмен","Метка","Помощь"];
    private static Action<int>? _bindingCapture;
    private static readonly HashSet<int> _ignoreHeld = [];

    [DllImport("user32", EntryPoint = "GetAsyncKeyState")]
    private static extern short ReadLocalKey(int code);
    [DllImport("user32", EntryPoint = "GetForegroundWindow")]
    private static extern nint ActiveBindingWindow();
    [DllImport("user32", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint BindingWindowThread(nint hwnd, out uint pid);

    internal static string BindingLabel(int action) => LocalText(_actionNames[action], _actionNamesRu[action]);

    internal static string BindingName(int key) => key switch
    {
        >= 48 and <= 57 or >= 65 and <= 90 => ((char)key).ToString(),
        >= 96 and <= 105 => "Num " + (key - 96),
        >= 112 and <= 123 => "F" + (key - 111),
        37 => "Left", 39 => "Right", 38 => "Up", 40 => "Down", 8 => "Backspace", 13 => "Enter",
        106 => "Num *", 107 => "Num +", 109 => "Num -", 110 => "Num .", 111 => "Num /",
        161 => "R Shift", 162 => "L Ctrl", 163 => "R Ctrl", 45 => "Ins", 46 => "Del",
        33 => "PgUp", 34 => "PgDn", 35 => "End", 36 => "Home",
        >= 186 and <= 192 => ";=,-./`"[key-186].ToString(),
        >= 219 and <= 222 => "[\\]'"[key-219].ToString(),
        _ => "VK " + key
    };

    private static void ShowBindings(TitleScreen screen, int page, string? message = null)
    {
        _bindingCapture = null;
        var settings = LocalBindings.Load();
        UiBegin();
        UiInfo(LocalText("Player 2 keys", "Клавиши игрока 2") + $"    {page+1}/4", 0xF7FC65);
        UiInfo(message ?? LocalText("Select an action to change its key.", "Выберите действие для переназначения."), 0x9098A8);
        for (int i = page * 6; i < page * 6 + 6; i++)
        {
            int index = i;
            string label = BindingLabel(i);
            UiButton(label + "     " + BindingName(settings.Keys[i]), () =>
            {
                UiBegin();
                UiInfo(label, 0xF7FC65);
                UiInfo(LocalText("Press a key. Esc cancels.", "Нажмите клавишу. Esc для отмены."), 0xFFFFFF);
                UiButton(Localize("Back"), () => ShowBindings(screen, page));
                UiCommit();
                _ignoreHeld.Clear();
                for (int code = 8; code <= 222; code++)
                    if (ReadLocalKey(code) < 0) _ignoreHeld.Add(code);
                _bindingCapture = code =>
                {
                    if (code == 27) { ShowBindings(screen, page); return; }
                    if (!LocalBindings.Allowed(code))
                    {
                        ShowBindings(screen, page, LocalText("Reserved key. Choose another.", "Клавиша занята. Выберите другую."));
                        return;
                    }
                    settings.Assign(index, code);
                    ShowBindings(screen, page, settings.Save() ? null : LocalText("Save failed", "Ошибка сохранения"));
                };
            });
        }
        UiButton(LocalText("Next page", "Дальше"), () => ShowBindings(screen, (page+1)%4));
        UiButton(LocalText("Reset keys", "Сбросить клавиши"), () =>
        {
            settings.Keys = LocalControls.Right.ToArray();
            ShowBindings(screen, page, settings.Save() ? null : LocalText("Save failed", "Ошибка сохранения"));
        });
        UiButton(Localize("Back"), () => ShowLocalControls(screen));
        UiCommit(page: MenuPage.Controls);
    }

    internal static bool TickBindingCapture()
    {
        if (_bindingCapture is not { } finish) return false;
        BindingWindowThread(ActiveBindingWindow(), out uint pid);
        if (pid != Environment.ProcessId) return true;
        for (int code = 8; code <= 222; code++)
        {
            if (code is 16 or 17 or 18) continue; // left/right variants are polled separately
            int state = ReadLocalKey(code);
            if (state >= 0 && (state & 1) == 0) { _ignoreHeld.Remove(code); continue; }
            if (_ignoreHeld.Contains(code)) continue;
            _bindingCapture = null;
            finish(code);
            break;
        }
        return true;
    }
}
