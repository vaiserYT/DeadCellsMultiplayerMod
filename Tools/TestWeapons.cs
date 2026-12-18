using dc.tool;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Tools;

// Called on the game thread by the local test API only.
internal static class TestWeapons
{
#if DCMM_BETA
    internal static bool IsCosmetic(string id, int group) =>
        EquipmentCatalog.Groups().TryGetValue(id, out var actual) && actual == group;

    internal static string[] SkillList() => EquipmentCatalog.SkillList();

    internal static object EquipSkill(int slot, string id)
    {
        var hero = ModEntry.me;
        if (hero?.inventory is not { } inv || slot is not (0 or 1) ||
            (slot == 1 && inv.getActiveOn(0) == null)) return "ERR equip slot 0 first";
        if (!SkillList().Contains(id, StringComparer.Ordinal)) return "ERR unknown skill";
        var item = new InventItem(new InventItemKind.Active(id.AsHaxeString()));
        if (inv.getActiveOn(slot) is { } old) inv.replace(old, item);
        else inv.add(item);
        bool hud = true, init = false, transform = false;
        hero.onEquipedItemsChange(ref hud, ref init, ref transform);
        return new { ok = inv.getActiveOn(slot)?.HashlinkPointer == item.HashlinkPointer, id, slot };
    }

    internal static void AddTestSkill(dc.en.Hero hero)
    {
        if (hero.inventory.getActiveOn(0) != null) return;
        var groups = EquipmentCatalog.Groups();
        var id = new[] { "FastGrenade", "IceGrenade", "RootGrenade", "FireGrenade", "StunGrenade", "BigGrenade" }
            .FirstOrDefault(groups.ContainsKey);
        if (id == null) return;
        hero.inventory.add(new InventItem(new InventItemKind.Active(id.AsHaxeString())));
        bool hud = true, init = false, transform = false;
        hero.onEquipedItemsChange(ref hud, ref init, ref transform);
    }
#endif
    internal static string[] Catalog() => EquipmentCatalog.Catalog();
    internal static string[] Affixes() => EquipmentCatalog.Affixes();

    internal static object Equip(string id, int slot, string? affix = null)
    {
        var hero = ModEntry.me;
        if (hero?.inventory is not { } inv || hero.weaponsManager == null || slot is not (0 or 1))
            return new { ok = false, error = "need a live hero and slot 0 or 1" };
        if (!Catalog().Contains(id, StringComparer.Ordinal))
            return new { ok = false, error = "unknown weapon, see weaponlist" };
        if (affix != null && !Affixes().Contains(affix, StringComparer.Ordinal))
            return new { ok = false, error = "unknown affix, see affixlist" };
        // Replace an entire linked set in the isolated harness. Preserve all
        // non-weapon items and let the game assign the two weapon slots.
        string? main = id switch
        {
            "CrossBowOffHand" or "ExplosiveCrossBowOffHand" or "FrostCrossBowOffHand" or
                "MultiCrossBowOffHand" or "LanternOffHand" => id[..^7],
            "HardLightGun" => "HardLightSword",
            "TickScytheRight" => "TickScytheLeft",
            "CrossBow" or "ExplosiveCrossBow" or "FrostCrossBow" or "MultiCrossBow" or
                "Lantern" or "HardLightSword" or "TickScytheLeft" => id,
            _ => null
        };
        if (inv.hasDualWeapon() || main != null)
        {
            for (var i = 1; i >= 0; i--)
                if (inv.getEquippedWeaponOn(i) is { } part) inv.remove(part);
        }
        var old = inv.getEquippedWeaponOn(slot);
        var item = new InventItem(new InventItemKind.Weapon((main ?? id).AsHaxeString()));
        item.refillAmmo();
        if (affix != null)
        {
            bool force = true;
            item.addAffix(affix.AsHaxeString(), ref force);
        }
        if (main != null)
        {
            var linked = item.get_pairedItem() ?? item.createPairedItem();
            inv.add(item);
            if (linked != null && !inv.isEquiped(linked)) inv.add(linked);
            if (linked != null && main != id) item = linked;
        }
        else if (old != null) inv.replace(old, item);
        else
        {
            inv.add(item);
            if (inv.getEquippedWeaponOn(1 - slot)?.HashlinkPointer == item.HashlinkPointer)
                inv.swapWeapons();
        }

        bool updateHud = true, init = false, transform = false;
        hero.onEquipedItemsChange(ref updateHud, ref init, ref transform);
        var runtime = hero.weaponsManager.mainWeapons;
        var weapon = runtime != null && slot < runtime.length ? runtime.getDyn(slot) as Weapon : null;
        if (weapon is dc.tool.weap.dual.LanternRanged lantern && id == "LanternOffHand")
            lantern.gainSoul(hero);
        bool ok = inv.getEquippedWeaponOn(slot)?.HashlinkPointer == item.HashlinkPointer &&
            weapon?.item?.HashlinkPointer == item.HashlinkPointer;
        return new { ok, slot, id, affix, applied = affix != null && item.hasAffix(affix.AsHaxeString()), runtime = weapon?.GetType().Name, item.permanentId };
    }
}
