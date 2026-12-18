using dc.h2d;
using dc.hxd;
using HaxeProxy.Runtime;
using Serilog;
using DeadCellsMultiplayerMod.Tools;
using Math = System.Math;

namespace DeadCellsMultiplayerMod.MultiplayerModUI.Connection;

internal enum MenuPage { Hub, Transport, Visibility, Join, Lan, Seats, Controls, Host, Client, Notice }

public partial class ConnectionUI
{
    private const int Slate = 0x1D2843, Lilac = 0xC1ABFF;
    private readonly List<Target> _targets = new();
    private sealed record Target(PendingButton Button, double X, double Y, double W, double H, int Tint, long Session);
    private int _focus = -1;
    private int _seatColumn;
    private long _allowKeysAt;
    private int _friendPage;

    private static string T(string en, string ru) => LobbySession.LocalText(en, ru);

    private static void Rect(Graphics g, double x, double y, double w, double h, int color, double alpha = 1)
    {
        g.beginFill(Ref<int>.From(ref color), Ref<double>.From(ref alpha));
        g.drawRect(Math.Round(x), Math.Round(y), Math.Max(1, Math.Round(x+w)-Math.Round(x)), Math.Max(1, Math.Round(y+h)-Math.Round(y)));
        g.endFill();
    }

    // Use integer pixels for the small glyphs even at fractional window scales.
    private enum Mark { Crown, Door, Pad, Save, Pen, Network, People, Key, Lock, Play, Check, Return, Sliders, Keyboard, Arrow }
    private static void Icon(Graphics g, Mark icon, double cx, double cy, double unit, int tint)
    {
        ReadOnlySpan<int> rows = icon switch
        {
            Mark.Crown => [0x040,0x0E0,0x4E4,0x7FC,0x7FC,0x3F8,0x3F8,0,0x3F8],
            Mark.Door => [0x0FC,0x084,0x024,0x014,0x7FC,0x014,0x024,0x084,0x0FC],
            Mark.Pad => [0,0x3F8,0x7FC,0x664,0x40C,0x66C,0x7FC,0x70C,0x604],
            Mark.Save => [0x7F8,0x48C,0x48C,0x404,0x7FC,0x604,0x6F4,0x604,0x7FC],
            Mark.Pen => [0x00C,0x01E,0x036,0x078,0x0F0,0x1E0,0x3C0,0x280,0x300],
            Mark.Network => [0x0E0,0x0A0,0x0E0,0x040,0x3F8,0x208,0x71C,0x514,0x71C],
            Mark.People => [0x380,0x39C,0x39C,0x01C,0x380,0x7DC,0x7DE,0x7DE,0],
            Mark.Key => [0x070,0x088,0x088,0x070,0x040,0x060,0x040,0x070,0x070],
            Mark.Lock => [0x0E0,0x110,0x110,0x3F8,0x3F8,0x3B8,0x3B8,0x3F8,0x3F8],
            Mark.Play => [0x100,0x180,0x1C0,0x1E0,0x1F0,0x1E0,0x1C0,0x180,0x100],
            Mark.Check => [0,0x004,0x00C,0x018,0x430,0x660,0x3C0,0x180,0],
            Mark.Return => [0,0x080,0x100,0x200,0x7FC,0x200,0x100,0x080,0],
            Mark.Sliders => [0x100,0x7FC,0x100,0x010,0x7FC,0x010,0x080,0x7FC,0x080],
            Mark.Keyboard => [0,0x7FE,0x402,0x552,0x402,0x5FA,0x402,0x7FE,0],
            _ => [0x100,0x180,0x0C0,0x060,0x030,0x060,0x0C0,0x180,0x100]
        };
        double p = Math.Max(1, Math.Round(unit));
        for (int j = 0; j < rows.Length; j++)
            for (int k = 0; k < 11; k++)
                if ((rows[j] & (1 << k)) != 0)
                    Rect(g, cx + (4.5-k)*p, cy + (j-4.5)*p, p, p, tint);
    }

    private static void Frame(Graphics g, double x, double y, double w, double h, double s, int tint)
    {
        double d = Math.Max(1, Math.Round(2*s));
        Rect(g, x+5*s, y+8*s, w, h, 0x040815, .62);
        Rect(g, x, y, w, h, PanelInnerEdge);
        Rect(g, x+d, y+d, w-2*d, h-2*d, PanelInner);
        foreach (int i in new[]{0, 1})
        {
            Rect(g, x+i*(w-48*s), y, 48*s, d, tint);
            Rect(g, x+i*(w-d), y, d, 16*s, tint);
            Rect(g, x+i*(w-22*s), y+h-d, 22*s, d, PanelInnerTop);
        }
    }

    private void RebuildMenuScreen()
    {
        if (_panelRoot == null) return;
        _menuHits.Clear();
        _targets.Clear();
        _focus = -1;
        _allowKeysAt = Environment.TickCount64 + 130;
        RemoveNames(_fieldLabels);
        _menuRoot?.remove();
        _menuRoot = new dc.h2d.Object(_panelRoot);
        _menuChromeRoot = new dc.h2d.Object(_menuRoot);
        _menuHoverRoot = new dc.h2d.Object(_menuRoot);
        _menuLabelRoot = new dc.h2d.Object(_menuRoot);
        _menuHitRoot = new dc.h2d.Object(_menuRoot);
        ClearHoverBorder();
        if (_keepLobbyVisible) EnsureLobbyPanel();
        else HideLobbyPanel();

        var buttons = PendingButtons;
        // Keep the fixed join actions available even with a long Steam friend list.
        if (_page == MenuPage.Join && buttons.Count > 8)
        {
            int pages = (buttons.Count - 1) / 4;
            _friendPage = Math.Clamp(_friendPage, 0, pages-1);
            var visible = buttons.Take(1).Concat(buttons.Skip(1).Take(buttons.Count-4).Skip(4*_friendPage).Take(4)).ToList();
            visible.Add(new PendingButton {
                Label = T("More friends", "Другие друзья") + $"   {_friendPage+1} / {pages}",
                OnClick = () => { _friendPage = (_friendPage+1)%pages; RebuildMenuScreen(); }
            });
            visible.AddRange(buttons.TakeLast(3));
            buttons = visible;
        }
        else _friendPage = 0;
        bool seats = _page == MenuPage.Seats;
        bool notice = _page == MenuPage.Notice;
        bool hub = _page == MenuPage.Hub;
        bool lobby = _keepLobbyVisible;
        var back = notice ? null : buttons.LastOrDefault();
        _menuEscapeAction = lobby ? null : buttons.LastOrDefault()?.OnClick;
        int count = buttons.Count - (back == null ? 0 : 1);
        int firstInfo = lobby ? 0 : 1;
        int lines = Math.Max(0, PendingInfos.Count-firstInfo);
        double header = 92 + 30*lines;
        double row = hub ? 104 : count > 6 ? 68 : lobby ? 83 : 92;
        double gap = 10;
        double footer = back == null ? 0 : 66;
        double units = header + (seats ? 47 + 4*(row+gap) : count*(row+gap)) + footer + 18;
        double baseW = seats ? 950 : lobby ? SideContentWidth : 800;
        double s = Math.Min(UiScale.GetResolutionScale(), Math.Min((_layoutH-30)/units, (_layoutW-32)/baseW));
        double w = baseW*s, h = units*s;
        double x = lobby ? 28*s : (_layoutW-w)*.5;
        double y = (_layoutH-h)*.5;
        var g = new Graphics(_menuChromeRoot);
        int accent = notice ? Rose : Gold;
        Frame(g, x, y, w, h, s, accent);
        void Label(string text, int color, double size, double left, double top, double width, double height, bool center=false)
            => MenuLine(_fieldLabels, _menuLabelRoot, text, color, size*s, x+left*s, y+top*s, width*s, height*s, center);

        string title = _page switch
        {
            MenuPage.Host => T("Your lobby", "Ваше лобби"),
            MenuPage.Client => T("Party lobby", "Лобби группы"),
            _ => PendingInfos.FirstOrDefault()?.Text ?? ""
        };
        Label(title, accent, 39, 30, 13, baseW-60, 50, true);
        for (int i = 0; i < lines; i++)
        {
            var info = PendingInfos[firstInfo+i];
            Label(info.Text, info.Color == 0xE0E0E0 ? TextColor : HelpColor, 22, 24, 63+30*i, baseW-48, 28, true);
        }
        double left = x+24*s, width = w-48*s;
        double top = y+header*s;
        Rect(g, left, top-15*s, width, 1, PanelInnerEdge);
        Rect(g, x+w/2-25*s, top-16*s, 50*s, 3*s, accent);

        if (seats)
        {
            double col = (baseW-64)/2;
            for (int i = 0; i < 2; i++)
            {
                double offset = i*(col+16);
                int tint = i == 0 ? AccentColor : Lilac;
                Label(i == 0 ? T("Player 1", "Игрок 1") : T("Player 2", "Игрок 2"), tint, 26, 24+offset, header, col, 38, true);
                for (int j = 0; j < 2; j++)
                    DrawChoice(g, buttons[2*i+j], left+offset*s, top+(47+j*(row+gap))*s, col*s, row*s, s,
                        j == 0 ? Mark.Pen : Mark.Save, tint);
            }
            top += (47+2*(row+gap))*s;
        }
        for (int i = seats ? 4 : 0; i < count; i++)
        {
            var btn = buttons[i];
            bool chosen = _page == MenuPage.Controls && btn.Color == 0x59D5FF;
            var (icon, tint) = ChoiceStyle(i, count, btn, chosen);
            DrawChoice(g, btn, left, top, width, row*s, s, icon, tint);
            top += (row+gap)*s;
        }
        if (back != null)
        {
            Rect(g, left, top+4*s, width, 1, PanelInnerEdge);
            DrawChoice(g, back, left, top+14*s, width, 52*s, s, Mark.Return, lobby ? Rose : HelpColor, true);
            if (hub) Label("v"+BuildInfo.Version, HelpColor, 19, baseW-170, units-53, 140, 28, true);
        }
        lobbyCodeFlow?.set_visible(false);
        _menuVisible = true;
        _menuRoot.set_visible(true);
    }

    private (Mark, int) ChoiceStyle(int i, int count, PendingButton b, bool selected) => _page switch
    {
        MenuPage.Hub => i switch { 0 => (Mark.Crown, Gold), 1 => (Mark.Door, AccentColor), _ => (Mark.Pad, Lilac) },
        MenuPage.Seats => i == 4 ? (Mark.Pad, Lilac) : (Mark.Play, AccentColor),
        MenuPage.Controls => selected ? (Mark.Check, AccentColor) : (i == 0 ? Mark.Keyboard : Mark.Pad, HelpColor),
        MenuPage.Transport => i == 0 ? (Mark.Network, AccentColor) : (Mark.People, Lilac),
        MenuPage.Visibility => i == 0 ? (Mark.Lock, Gold) : (Mark.People, AccentColor),
        MenuPage.Join => i == 0 ? (Mark.Network, AccentColor) : i == count-1 ? (Mark.Key, Gold) : (Mark.People, Lilac),
        MenuPage.Lan => b.FieldStyle ? (i == 0 ? Mark.Pen : Mark.Network, HelpColor) : (Mark.Door, AccentColor),
        MenuPage.Host => i switch { 0 => (Mark.Return, Gold), 1 => (Mark.Play, AccentColor), 2 => (Mark.Sliders, Lilac),
            3 => (Mark.Check, AccentColor), _ => b.Label == LobbySession.GetMultiplayerSaveButtonLabel() ? (Mark.Save, Gold) : (Mark.People, Lilac) },
        MenuPage.Client => i == 0 ? (Mark.Check, AccentColor) : (Mark.Save, Gold),
        _ => (Mark.Return, HelpColor)
    };

    private void DrawChoice(Graphics g, PendingButton btn, double x, double y, double w, double h,
        double s, Mark mark, int tint, bool footer=false)
    {
        bool hub = _page == MenuPage.Hub;
        bool primary = !footer && btn.Enabled && btn.Color == 0x59D5FF && !hub && _page != MenuPage.Visibility;
        if (!btn.Enabled) tint = DisabledColor;
        double glyph = footer ? 48 : hub ? 98 : 78;
        double edge = Math.Max(1, Math.Round(2*s));
        if (!footer)
        {
            Rect(g, x, y, w, h, primary ? 0x408A96 : btn.Enabled ? 0x324361 : 0x263048);
            Rect(g, x+edge, y+edge, w-2*edge, h-2*edge,
                primary ? 0x153D49 : btn.FieldStyle ? FieldFace : btn.Enabled ? Slate : 0x151D31);
            Rect(g, x, y+edge, 4*s, h-edge*2, tint, btn.Enabled ? 1 : .3);
            Rect(g, x+edge, y+edge, (glyph-7)*s, h-edge*2, tint, .055);
        }
        Icon(g, mark, x+glyph*s*.5, y+h*.5, (hub ? 4 : footer ? 2 : 3)*s, tint);
        double left = x+(glyph+10)*s, width = w-(glyph+58)*s;
        string label = btn.Label, help = btn.Help;
        if (btn.FieldStyle) SplitFieldCaption(btn, out help, out label);
        bool two = !footer && !string.IsNullOrWhiteSpace(help);
        int color = !btn.Enabled ? DisabledColor : footer || primary ? tint : TextColor;
        MenuLine(_fieldLabels, _menuLabelRoot!, label, color, (footer ? 23 : hub ? 31 : 27)*s,
            left, y+(two ? h*.05 : 0), width, two ? h*.49 : h);
        if (two)
            MenuLine(_fieldLabels, _menuLabelRoot!, help, btn.Enabled ? HelpColor : DisabledHelpColor, 21*s,
                left, y+h*.5, width, h*.4);
        if (!btn.Enabled || btn.OnClick == null) return;
        if (!footer) Icon(g, btn.FieldStyle ? Mark.Pen : Mark.Arrow, x+w-26*s, y+h*.5, 1.7*s, tint);
        var target = new Target(btn,x,y,w,h,tint,CoopSession.Generation);
        int index = _targets.Count;
        _targets.Add(target);
        var hit = new Interactive(w,h,_menuHitRoot,null) { x=x, y=y };
        hit.onOver = _menuHits.Bind(_ => FocusChoice(index));
        hit.onOut = _menuHits.Bind(_ => { if (_focus == index) FocusChoice(-1); });
        hit.onClick = _menuHits.Bind(_ => Activate(target));
    }

    private void Activate(Target target)
    {
        if (!ReferenceEquals(Instance, this) || target.Session != CoopSession.Generation ||
            !_menuVisible || !set_visible || _promptOpen) return;
        ClearHoverBorder();
        _focus = -1;
        try { target.Button.OnClick?.Invoke(); }
        catch (Exception ex) { Log.Debug("[ConnectionUI] Button callback failed: {Message}", ex.Message); }
    }

    private void FocusChoice(int index)
    {
        ClearHoverBorder();
        _focus = index;
        if (index < 0 || _menuHoverRoot == null) return;
        if (_page == MenuPage.Seats && index < 4) _seatColumn = index / 2;
        var t = _targets[index];
        var g = _hoverBorder = new Graphics(_menuHoverRoot);
        Rect(g, t.X, t.Y, t.W, t.H, t.Tint, .12);
        Rect(g, t.X, t.Y, t.W, 2, t.Tint);
        Rect(g, t.X, t.Y+t.H-2, t.W, 2, t.Tint);
        Rect(g, t.X, t.Y, 3, t.H, t.Tint);
        Rect(g, t.X+t.W-3, t.Y, 3, t.H, t.Tint);
    }

    private void TickNavigation(bool promptWasOpen)
    {
        int n = _targets.Count;
        if (n == 0 || !_menuVisible || !set_visible || _promptOpen || promptWasOpen ||
            Environment.TickCount64 < _allowKeysAt) return;
        var key = Key.Class;
        // LocalSeat translates both physical keyboards and pads to WASD
        // and jump/confirm. Raw arrows and Enter belong to the guest.
        bool local = LocalCoop.LocalSeat.Current != null;
        if ((key.isPressed(KeyEnter) || (local && key.isPressed(32))) && _focus >= 0) { Activate(_targets[_focus]); return; }
        bool tab = key.isPressed(KeyTab);
        bool down = key.isPressed(KeyDown) || (local && key.isPressed('S'));
        bool up = key.isPressed(KeyUp) || (local && key.isPressed('W'));
        int step = down || tab ? 1 : up ? -1 : 0;
        // Tab visits both players in order. Arrows follow the two columns
        // and return to the same player from the shared controls row.
        if (!tab && _page == MenuPage.Seats && _focus >= 0)
        {
            if (_focus < 4)
            {
                if (key.isPressed(KeyLeft)) { FocusChoice(_focus % 2); return; }
                if (key.isPressed(KeyRight)) { FocusChoice(2+_focus % 2); return; }
                if (step > 0 && _focus % 2 == 1) { FocusChoice(4); return; }
                if (step < 0 && _focus % 2 == 0) { FocusChoice(n-1); return; }
            }
            if (_focus == 4 && step < 0) { FocusChoice(2*_seatColumn+1); return; }
            if (_focus == n-1 && step > 0) { FocusChoice(2*_seatColumn); return; }
        }
        if (step != 0) FocusChoice((_focus < 0 ? (step > 0 ? 0 : n-1) : (_focus+step+n)%n));
    }
}
