using Hashlink.Virtuals;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod;

// Use actual game item and affix ids for both the gameplay and test paths.
internal static class EquipmentCatalog
{
    internal static Dictionary<string, int> Groups()
    {
        var groups = new Dictionary<string, int>(StringComparer.Ordinal);
        var rows = dc.Data.Class.item.byIndex;
        for (int i = 0; i < rows.get_length(); i++)
        {
            if (rows.getDyn(i) is not HaxeDynObj obj) continue;
            var row = obj.ToVirtual<virtual_ambiantDesc_castCD_cellCost_commonProps_dlc_droppable_gameplayDesc_group_icon_id_legendAffixes_moneyCost_name_props_synergy_tags_tier1_tier2_>();
            if (row?.id == null || row.commonProps == null) continue;
            // BeheadedActiveSkillsManager throws for group 2 without a mob (e.g. SideTurret).
            if (row.group == 2 && row.props?.mob == null) continue;
            groups[row.id.ToString()] = row.group;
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

    internal static string[] SkillList()
    {
        var groups = Groups();
        var active = new[] { "StandardTurret", "FastGrenade", "Owl", "HeavyTurret" }
            .Where(groups.ContainsKey).Select(x => groups[x]).ToHashSet();
        return groups.Where(x => active.Contains(x.Value)).Select(x => x.Key).Order(StringComparer.Ordinal).ToArray();
    }
}
