using dc.en;
using dc.h2d;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private Graphics? _altarArt, _forgePanel, _leftFlame, _rightFlame;
    private dc.tool.ControllerAccess? _panelControls;

    private void ReleasePanelControls()
    {
        if (_panelControls != null) _panelControls.manualLock = false;
        _panelControls = null;
    }

    private static void Rect(Graphics g, int color, double x, double y, double w, double h, double alpha = 1)
    {
        g.beginFill(ref color, ref alpha);
        g.drawRect(x, y, w, h);
        g.endFill();
    }

    // Draw once on the level's pixel grid. The mirrored flames share the
    // silhouette, but each has its own outer glow, core and bobbing phase.
    private static Graphics AltarFlame(Graphics stone, int side)
    {
        var flame = new Graphics(stone) { x = side * 10, y = -41 };
        int rim = side < 0 ? 0x007485 : 0x9d1955;
        int fire = side < 0 ? 0x17e7da : 0xff397b;
        int light = side < 0 ? 0x91fff0 : 0xffb478;
        void Pixel(int c, int x, int y, int w, int h) =>
            Rect(flame, c, side < 0 ? x : -x - w, y, w, h);
        for (int r = 15; r >= 7; r -= 4)
        {
            Rect(flame, fire, -r, -r / 2, r * 2, r, .06);
            Rect(flame, fire, -r / 2, -r, r, r * 2, .06);
        }
        Pixel(rim, -5, -3, 10, 8);
        Pixel(rim, -3, 4, 6, 3);
        Pixel(fire, -4, -3, 8, 7);
        Pixel(fire, -3, 3, 6, 3);
        Pixel(fire, -6, -7, 2, 8);
        Pixel(fire, -5, -5, 4, 4);
        Pixel(fire, -3, -9, 3, 7);
        Pixel(fire, -2, -11, 2, 4);
        Pixel(fire, 0, -13, 1, 4);
        Pixel(fire, 2, -6, 2, 4);
        Pixel(light, -2, -3, 4, 8);
        Pixel(light, -3, 0, 6, 3);
        Pixel(light, -3, -6, 1, 5);
        Pixel(0xfffdee, 0, -2, 2, 6);
        Pixel(0xfffdee, -1, 0, 4, 2);
        Pixel(light, -8, -10, 1, 2);
        Pixel(fire, 4, -15, 2, 2);
        return flame;
    }

    private void AnimateAltar(long now)
    {
        if (_leftFlame == null || _rightFlame == null) return;
        double offset = Math.Round(2 * Math.Sin(now * .004));
        if (_leftFlame.y == -41 + offset) return;
        _leftFlame.y = -41 + offset;
        _rightFlame.y = -41 - offset;
        _leftFlame.posChanged = _rightFlame.posChanged = true;
    }

    private static void Label(Graphics g, string text, double x, double y, int color = 0xe6edff)
    {
        var label = dc.Assets.Class.makeText(text.AsHaxeString(), color, false, g);
        label.x = x;
        label.y = y;
    }

    private void DrawAltar(Hero hero)
    {
        if (_altar == null || hero._level.scroller is not { } parent) return;
        var g = _altarArt = new Graphics(null) { x = (_altar.cx + .5) * 24, y = (_altar.cy + 1) * 24 };
        parent.addChildAt(g, dc.Const.Class.DP_ROOM_MAIN_BACK);
        g.posChanged = true;
        const int ink = 0x0c1024, shadow = 0x21213f, stone = 0x423957, edge = 0x776184;
        const int bronze = 0x844134, gold = 0xe69b48, shine = 0xffdf87;
        Rect(g, ink, -30, -3, 60, 4, .52);
        Rect(g, ink, -24, -6, 48, 6);
        Rect(g, ink, -20, -10, 40, 5);
        Rect(g, ink, -17, -24, 34, 14);
        Rect(g, shadow, -15, -22, 30, 14);
        Rect(g, stone, -19, -9, 38, 3);
        Rect(g, edge, -17, -9, 34, 1);
        Rect(g, stone, -23, -5, 46, 4);
        Rect(g, edge, -22, -5, 22, 1);
        Rect(g, shadow, -5, -4, 18, 3);
        Rect(g, ink, -22, -26, 44, 5);
        Rect(g, bronze, -21, -25, 42, 3);
        Rect(g, shine, -20, -25, 40, 1);
        Rect(g, ink, -7, -19, 14, 9);
        foreach (int side in new[] { -1, 1 })
        {
            void Side(int c, int x, int y, int w, int h) =>
                Rect(g, c, side > 0 ? x : -x - w, y, w, h);
            int accent = side < 0 ? 0x3affea : 0xff4f88;
            Side(stone, 9, -21, 6, 12);
            Side(edge, 9, -20, 2, 10);
            Side(bronze, 12, -18, 2, 6);
            Side(gold, 9, -21, 6, 2);
            Side(ink, 18, -30, 5, 8);
            Side(ink, 21, -33, 3, 6);
            Side(gold, 20, -30, 2, 7);
            Side(shine, 22, -33, 1, 4);
            Side(bronze, 5, -27, 11, 2);
            Side(gold, 4, -29, 13, 2);
            Side(shine, 4, -29, 13, 1);
            Side(accent, 7, -30, 7, 1);
            Side(accent, 9, -33, 2, 2);
            Side(gold, 15, -5, 3, 2);
            Side(bronze, 15, -3, 3, 2);
            for (int i = 0; i < 5; i++)
            {
                Side(gold, i, -23 + i * 2, 2, 2);
                Side(gold, i, -7 - i * 2, 2, 2);
                if (i < 4) Side(accent, i, -19 + i, 1, 8 - i * 2);
            }
        }
        Rect(g, 0xfffdee, -1, -18, 2, 6);
        _leftFlame = AltarFlame(g, -1);
        _rightFlame = AltarFlame(g, 1);
        Label(g, "Fusion altar", -37, -81, 0xffdb83);
    }

    private void DrawFusionPanel(Hero hero)
    {
        _forgePanel?.remove();
        _forgePanel = null;
        if (_bond is not { Armed: false } b || hero._level.game.hud?.root?.getScene() is not { } scene)
        {
            ReleasePanelControls();
            return;
        }
        if (!hero.controller.manualLock)
        {
            _panelControls = hero.controller;
            _panelControls.manualLock = true;
        }
        double scale = Math.Min(scene.width / 430.0, scene.height / 330.0);
        var g = _forgePanel = new Graphics(scene)
        {
            scaleX = scale,
            scaleY = scale,
            x = (scene.width - 384 * scale) / 2,
            y = (scene.height - 246 * scale) / 2
        };
        Rect(g, 0x080c1f, 0, 0, 384, 246, .97);
        Rect(g, 0xf5bb61, 0, 0, 384, 2);
        Label(g, "FUSION ALTAR", 17, 12, 0xffdc87);
        Label(g, "One biome   /   Shared HP   /   +75% damage", 17, 32);
        if (b.Plan == null)
        {
            Label(g, "Waiting for your partner at the altar...", 17, 97, 0x52ece0);
            Label(g, "Cancel / Esc to close", 17, 195);
            return;
        }
        string[] names = ["Weapon I", "Weapon II", "Skill I", "Skill II", "Movement"];
        for (int i = 0; i < 5; i++)
        {
            int y = 58 + i * 25;
            bool highlight = b.Proposer && b.Row == i && !b.Ready;
            Rect(g, highlight ? 0x145058 : 0x17203a, 14, y, 356, 23);
            Label(g, names[i], 22, y + 3, highlight ? 0x65ffed : 0xadbad9);
            string value;
            if (i == 4) value = b.Driving ? "You" : "Partner";
            else
            {
                int j = b.Plan.Slots[i];
                value = j < 0 ? "Empty" : ((j < 4) == b.Proposer ? "You" : "Partner") + "  /  " + b.Pool![j]!.Id;
            }
            Label(g, value, 125, y + 3);
        }
        Label(g, (b.Ready ? "You: Ready" : "You: Waiting") + "    /    " + (b.PartnerReady ? "Partner: Ready" : "Partner: Waiting"), 18, 189, 0xffdb83);
        Label(g, b.Proposer ? "Arrows / WASD  ·  Interact to confirm" : "Interact to confirm  ·  Esc to cancel", 18, 215, 0x62efde);
    }

    private void ClearFusionPanel()
    {
        _forgePanel?.remove();
        _forgePanel = null;
    }

    private void ClearAltar()
    {
        _altarArt?.remove();
        _altarArt = _leftFlame = _rightFlame = null;
        _altar = null;
        ClearFusionPanel();
    }
}
