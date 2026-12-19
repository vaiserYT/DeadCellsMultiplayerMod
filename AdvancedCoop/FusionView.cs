using dc.en;
using dc.h2d;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private Graphics? _altarArt, _forgePanel, _fusionLights;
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

    private static void Wisp(Graphics g, int color, double x, double y)
    {
        Rect(g, color, x - 5, y - 5, 10, 10, .18);
        Rect(g, color, x - 3, y - 3, 6, 6);
        Rect(g, color, x - 2, y - 6, 3, 3);
        Rect(g, color, x + 1, y - 8, 1, 6);
        Rect(g, 0xfff6cc, x - 1, y - 1, 2, 3);
    }

    private static void Label(Graphics g, string text, double x, double y, int color = 0xe6edff)
    {
        var label = dc.Assets.Class.makeText(text.AsHaxeString(), color, false, g);
        label.x = x;
        label.y = y;
    }

    private void DrawAltar()
    {
        if (_altar?._level?.scroller is not { } parent) return;
        var g = _altarArt = new Graphics(null) { x = (_altar.cx + .5) * 24, y = (_altar.cy + 2) * 24 };
        parent.addChildAt(g, dc.Const.Class.DP_FOREGROUND);
        g.posChanged = true;
        Rect(g, 0x11162f, -17, -7, 34, 7);
        Rect(g, 0x484267, -12, -19, 24, 13);
        Rect(g, 0x201c41, -10, -18, 20, 10);
        Rect(g, 0xe6b55c, -17, -22, 34, 3);
        Rect(g, 0x6d638a, -14, -4, 28, 2);
        Rect(g, 0xffdf87, -2, -16, 4, 5);
        Wisp(g, 0x42eedd, -7, -31);
        Wisp(g, 0xfe547d, 7, -31);
        Label(g, "Fusion altar", -31, -58, 0xffdb83);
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

    private void DrawFusionLights(Hero hero, Bond b)
    {
        var other = Array.IndexOf(clientIds, b.Peer);
        var king = other < 0 ? null : clients[other];
        if (b.Driving && king != null) king.visible = false;
        var sprite = b.Driving ? hero.spr : king?.spr;
        if (sprite == null || hero._level.scroller is not { } parent) return;
        if (_fusionLights == null)
        {
            var g = _fusionLights = new Graphics(null);
            parent.addChildAt(g, dc.Const.Class.DP_FOREGROUND);
            int own = hero.homonculusMainColor & 0xffffff;
            int first = b.Driving ? own : b.PartnerColor, second = b.Driving ? b.PartnerColor : own;
            Wisp(g, first == 0 ? 0x44ffe0 : first, -15, 0);
            Wisp(g, first == second || second == 0 ? 0xff568e : second, 15, 0);
        }
        _fusionLights.x = sprite.x;
        _fusionLights.y = sprite.y - 61 + Math.Sin(Environment.TickCount64 / 200.0) * 2;
        _fusionLights.posChanged = true;
    }

    private void ClearFusionPanel()
    {
        _forgePanel?.remove();
        _forgePanel = null;
        _fusionLights?.remove();
        _fusionLights = null;
    }

    private void ClearAltar()
    {
        _altarArt?.remove();
        _altarArt = null;
        _altar = null;
        ClearFusionPanel();
    }
}
