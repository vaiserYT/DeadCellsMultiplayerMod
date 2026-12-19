using dc.en;
using dc.tool;
using dc.hxd;
using Math = System.Math;
using System.Runtime.InteropServices;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    internal static bool FusionBody(Hero? hero) => Instance?._bond is { Active: true, Body: { } body }
        && body.HashlinkPointer == hero?.HashlinkPointer;

    internal static double FusionDamage(dc.tool.atk.AttackData attack, double damage) =>
        damage > 0 && Instance?._bond is { Active: true, Driving: true, Body: { } hero } &&
        attack.source?.HashlinkPointer == hero.HashlinkPointer
            ? Math.Min(int.MaxValue, Math.Round(damage * 1.75)) : damage;

    private static bool ReadAction(Hero hero, int action, bool pressed)
    {
        var c = hero.controller.parent;
        var keys = c.get_bindings();
        bool Read(dc.hl.types.ArrayBytes_Int a, bool pad)
        {
            if (a == null || a.length <= action) return false;
            int k = LobbySession.GetBinding(a, action);
            return k >= 0 && (pad ? (pressed ? c.padIsPressed(k) : c.padIsDown(k))
                : (pressed ? Key.Class.isPressed(k) : Key.Class.isDown(k)));
        }
        return Read(keys.primary, false) || Read(keys.secondary, false) || Read(keys.third, false) ||
            Read(keys.padA, true) || Read(keys.padB, true) || Read(keys.padC, true);
    }

    private void RegisterFusion()
    {
        Hook_Hero.canReceiveAttack += (orig, h, a) =>
            !(FusionBody(h) && _bond is { Driving: false }) && orig(h, a);
        Hook_Hero.updateMaxLife += (orig, h) =>
        {
            orig(h);
            if (FusionBody(h) && _bond is { } b && b.Combined > 0)
            {
                b.OwnMax = h.maxLife;
                h.maxLife = b.Combined = b.OwnMax + b.PartnerMax;
            }
        };
        dc.tool.atk.Hook__AttackUtils.computeFinalDmg += (orig, a, x, y) => (int)FusionDamage(a, orig(a, x, y));
        // The host serializes the entire native graph. Split before it can
        // capture a borrowed item, a hidden player or pooled health.
        dc.pr.Hook_Game.prepareSave += (orig, g) =>
        {
            if (FusionBody(g.hero)) EndFusion("Fusion ended before saving.");
            return orig(g);
        };
    }

    private static void EquipFusion(Hero hero, Inventory inv)
    {
        hero.inventory = inv;
        hero._level.game.data.inventory = inv;
        bool hud = true, init = false, transform = false;
        hero.onEquipedItemsChange(ref hud, ref init, ref transform);
    }

    // Keep the owner's original equipment (including linked gear and backpack).
    // Carry over the current run's other items, including acquired and spent keys.
    private static void CarryRunItems(Inventory current, Inventory personal)
    {
        static IEnumerable<InventItem> OtherItems(Inventory inv)
        {
            for (int i = inv.items.length - 1; i >= 0; --i)
                if (inv.items.getDyn(i) is InventItem item &&
                    item.kind is not (InventItemKind.Weapon or InventItemKind.Active))
                    yield return item;
        }
        foreach (var item in OtherItems(personal)) personal.remove(item);
        foreach (var item in OtherItems(current).Reverse()) personal.add(item);
    }

    private void ActivateBond(Hero hero, Bond b)
    {
        if (!SameGear(b.Mine, FusionGear(hero))) { EndFusion("Equipment changed."); return; }
        var inv = hero.inventory.clone();
        for (int i = 1; i >= 0; i--)
        {
            if (inv.getEquippedWeaponOn(i) is { } weapon) inv.remove(weapon);
            if (inv.getActiveOn(i) is { } skill) inv.remove(skill);
        }
        foreach (int i in b.Plan!.Slots)
            if (i >= 0) inv.add(CreateSharedItem(b.Pool![i]!));
        b.Body = hero;
        b.Level = hero._level.HashlinkPointer;
        b.Personal = hero.inventory;
        b.OwnMax = hero.maxLife;
        b.WasLocked = hero.controller.manualLock;
        b.WasVisible = hero.visible;
        b.Targetable = hero._targetable;
        b.Active = true;
        int hp = hero.life;
        EquipFusion(hero, inv);
        b.Combined = b.Pooled ? b.PartnerMax : b.OwnMax + b.PartnerMax;
        hero.maxLife = b.Combined;
        hero.life = Math.Min(b.Combined, b.Pooled ? b.PartnerHp : hp + b.PartnerHp);
        hero.updateLifeBar();
        if (!b.Driving) hero.set_targetable(false);
        PlayBodyFx(hero, hero.spr.x, hero.spr.y, true);
        TeamHint(b.Driving ? "Fusion · Move, roll and heal. Cooperate to split." :
            "Fusion · Weapons and skills. Cooperate to split.");
    }

    private void TickBond(Hero hero, NetNode net, Bond b, long now, bool active)
    {
        if (b.Active && (b.Level != hero._level.HashlinkPointer ||
            b.Body?.HashlinkPointer != hero.HashlinkPointer)) { EndFusion(null); return; }
        if (b.Active && (IsRemotePlayerDowned(b.Peer) || _localFakeDead))
        {
            bool die = !_localFakeDead && !b.Driving;
            EndFusion(null);
            if (die) EnterLocalFakeDeath(hero, net);
            return;
        }
        if (active && b.Active && (Key.Class.isPressed(114) ||
            ReadAction(hero, 10, false) && ReadAction(hero, 6, true))) { EndFusion("Fusion ended."); return; }
        bool play = active && !hero._level.game.wasModalPause;
        int buttons = 0;
        if (play && b.Active && !b.Driving)
            for (int i = 0; i < 4; i++)
                if (ReadAction(hero, i + 2, false) || ReadAction(hero, i + 2, true)) buttons |= 1 << i;
        if (hero.life > 0 && (now - b.Sent >= (b.Active ? 120 : 350) || buttons != b.TxButtons))
        {
            b.TxButtons = buttons;
            // Before activation both sides advertise personal HP. Afterwards
            // only the driver publishes authoritative pooled HP.
            int hp = b.Active && !b.Driving ? FusionPlan.SplitLife(hero.life, b.Combined, b.OwnMax) : hero.life;
            int max = b.Active && !b.Driving ? b.OwnMax : hero.maxLife;
            SendFusion(net, hero, "bond", new(Hp: Math.Min(hp, max), Max: max, Buttons: buttons,
                Color: hero.homonculusMainColor & 0xffffff, Ready: b.Active && b.Driving));
        }
        if (!b.Active)
        {
            if (!play || b.PartnerMax <= 0 || hero.life <= 0 || now - b.InputTime > 2000 ||
                hero.controller.manualLock) return;
            ActivateBond(hero, b);
            return;
        }
        if (!b.Driving)
        {
            hero.controller.manualLock = true;
            hero.visible = false;
            hero.cancelVelocities();
            if (play && net.TryGetRemotePosition(b.Peer, out var x, out var y, out var room) &&
                room == GetCurrentLevelId() && double.IsFinite(x) && double.IsFinite(y))
                hero.setPosPixel(x, y - 1);
        }
        DrawFusionLights(hero, b);
    }

    private void EndFusion(string? reason, bool send = true)
    {
        var b = _bond;
        if (b == null) return;
        _bond = null;
        _sourceKeys = _combatKeys = null;
        ReleasePanelControls();
        ClearFusionPanel();
        if (send && _teamNet is { IsAlive: true } net && me is { destroyed: false } here)
        {
            try { net.SendTeam(TeamFrame("split", here, b.Peer) with { Token = b.Token, Fusion = new() }); }
            catch (Exception ex) { Tools.HookGuard.Report("Fusion split signal", ex); }
        }
        if (b.Active && b.Body is { destroyed: false } hero)
        {
            int i = Array.IndexOf(clientIds, b.Peer);
            if (b.Driving && i >= 0 && clients[i] is { destroyed: false } other) other.visible = true;
            int health = FusionPlan.SplitLife(hero.life, b.Combined, b.OwnMax);
            hero.controller.manualLock = b.WasLocked;
            hero.visible = b.WasVisible;
            hero.set_targetable(b.Targetable);
            hero.maxLife = b.OwnMax;
            hero.life = health;
            try { CarryRunItems(hero.inventory, b.Personal!); }
            finally { EquipFusion(hero, b.Personal!); }
            hero.life = Math.Min(health, hero.maxLife);
            hero.updateLifeBar();
            EnsureHeroVisibilityAfterRoomChange(hero);
        }
        if (reason != null) TeamHint(reason);
    }

    internal static void SplitAtExit(Hero hero)
    {
        if (FusionBody(hero)) Instance!.EndFusion("Fusion complete.");
    }

    private int _virtualButtons;
    private const int FirstFusionKey = 135;
    private BindingProfiles? _combatKeys, _sourceKeys;

    private static BindingProfiles CombatBindings(BindingProfiles source)
    {
        var clone = new BindingProfiles
        {
            primary = source.primary.copy(),
            secondary = source.secondary.copy(),
            third = source.third.copy(),
            padA = source.padA.copy(),
            padB = source.padB.copy(),
            padC = source.padC.copy()
        };
        foreach (var a in new[] { clone.primary, clone.secondary, clone.third, clone.padA, clone.padB, clone.padC })
            for (int i = 0; i < 4; i++)
                Marshal.WriteInt32(a.bytes, (i + 2) * 4, a.HashlinkPointer == clone.primary.HashlinkPointer ? FirstFusionKey + i : -1);
        return clone;
    }

    // Install a private binding table for the simulation only. No edits to
    // player settings. Short presses and sustained charges use native key edges.
    private void FusionUpdate(dc.Hook_Boot.orig_update orig, dc.Boot boot, double dt)
    {
        var b = _bond;
        var driver = b is { Active: true, Driving: true, Body: { destroyed: false } } && !b.Body._level.game.wasModalPause;
        int next = driver && Environment.TickCount64 - b!.InputTime <= 450 ? b.Buttons : 0;
        for (int i = 0; i < 4; i++)
        {
            if (((next ^ _virtualButtons) & 1 << i) == 0) continue;
            double x = 0, y = 0;
            EventKind kind = (next & 1 << i) != 0 ? new EventKind.EKeyDown() : new EventKind.EKeyUp();
            Key.Class.onEvent.Invoke(new dc.hxd.Event(kind, ref x, ref y) { keyCode = FirstFusionKey + i });
        }
        _virtualButtons = next;
        if (!driver) { orig(boot, dt); return; }
        var c = b!.Body!.controller.parent;
        var source = c.get_bindings();
        if (_sourceKeys?.HashlinkPointer != source.HashlinkPointer)
        {
            _combatKeys = CombatBindings(source);
            _sourceKeys = source;
        }
        bool custom = c.useCustomBindings;
        if (custom) c.customBindings = _combatKeys; else c.normalBindings = _combatKeys;
        try { orig(boot, dt); }
        finally
        {
            if (custom) c.customBindings = source; else c.normalBindings = source;
        }
    }
}
