using dc.tool;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Tools;

// Called on the game thread by the local test API only.
internal static class TestWeapons
{
    private static Dictionary<string, int> Groups()
    {
        var groups = new Dictionary<string, int>(StringComparer.Ordinal);
        var rows = dc.Data.Class.item.byIndex;
        for (int i = 0; i < rows.get_length(); i++)
        {
            if (rows.getDyn(i) is not HaxeDynObj obj) continue;
            var row = obj.ToVirtual<virtual_ambiantDesc_castCD_cellCost_commonProps_dlc_droppable_gameplayDesc_group_icon_id_legendAffixes_moneyCost_name_props_synergy_tags_tier1_tier2_>();
            if (row?.id != null && row.commonProps != null) groups[row.id.ToString()] = row.group;
        }
        return groups;
    }

    internal static string[] Catalog()
    {
        var groups = Groups();
        var weapons = new HashSet<int>();
        foreach (var id in new[] { "StartSword", "StartBow", "Shield" })
            if (groups.TryGetValue(id, out var group)) weapons.Add(group);
        return groups.Where(x => weapons.Contains(x.Value)).Select(x => x.Key).Order(StringComparer.Ordinal).ToArray();
    }

    internal static string[] Affixes()
    {
        var result = new List<string>();
        var rows = dc.Data.Class.affix.byIndex;
        for (int i = 0; i < rows.get_length(); i++)
            if (rows.getDyn(i) is HaxeDynObj obj &&
                obj.ToVirtual<virtual_allowStacking_bonusItem_chance_color_commonProps_costImpact_desc_forbiddenAffixes_forbiddenItem_forbiddenTags_group_icon_id_index_itemRestriction_keepOnReroll_pickForTwitch_props_requiredTags_sortPriority_synergy_>()?.id is { } id)
                result.Add(id.ToString());
        return result.ToArray();
    }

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
