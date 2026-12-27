using System.Collections;
using dc.level;
using dc.hl.types;
using ModCore.Utilities;
using Link = Hashlink.Virtuals.virtual_contentClue_dest_doorId_id_;
using Passage = CoopFixes.CoopRules.Passage;

namespace CoopFixes;

public sealed partial class Entry
{
    private static object? Read(object source, string name) =>
        source.GetType().GetProperty(name)?.GetValue(source);

    // DCMM reconstructs parent/child portals via addZChild. PurpleGarden
    // also has an independent bridge shortcut with no parent relationship.
    // Rebuild both directions from the host, including IDs and array order.
    private static void RestorePassages(LevelStruct __0, object __1, bool __result)
    {
        if (!__result) return;
        try
        {
            if (Read(__1, "LevelId") as string != "PurpleGarden" ||
                Read(__1, "Nodes") is not IList nodes || nodes.Count > 4096) return;
            var rooms = new Dictionary<string, RoomNode>(StringComparer.Ordinal);
            var edges = new List<Passage>();
            for (int i = 0; i < __0.all.length; i++)
                if (__0.all.getDyn(i) is RoomNode room && room.uid?.ToString() is string uid)
                    rooms.Add(uid, room);
            foreach (var node in nodes)
            {
                if (node == null || Read(node, "Uid") is not string from || !rooms.ContainsKey(from)) return;
                if (Read(node, "ZLinks") is not IList links) continue;
                foreach (var link in links)
                {
                    if (link == null || Read(link, "DestUid") is not string to || !rooms.ContainsKey(to) ||
                        Read(link, "Id") is not int id || edges.Count >= 8192) return;
                    edges.Add(new Passage(from, to, id, Read(link, "DoorId") as string, Read(link, "ContentClue") as int?));
                }
            }
            if (!CoopRules.Paired(edges))
            {
                Log.Warning("[CoopFixes] Incomplete PurpleGarden links, preserving existing layout");
                return;
            }

            var clue = Bind<Func<int, ZDoorContentClue?>>(ModType("GameDataSync"), "CreateZDoorContentClueFromIndex");
            var changes = new List<(RoomNode room, ArrayObj links)>();
            foreach (var group in edges.GroupBy(e => e.From))
            {
                var array = ArrayUtils.CreateDyn().array;
                foreach (var edge in group)
                {
                    var item = new Link
                    {
                        id = edge.Id,
                        dest = rooms[edge.To],
                        doorId = edge.Door?.AsHaxeString(),
                        contentClue = edge.Clue.HasValue ? clue(edge.Clue.Value) : null
                    };
                    array.pushDyn(item);
                }
                changes.Add((rooms[group.Key], (ArrayObj)array));
            }
            foreach (var change in changes) change.room.zLinks = change.links;
            Log.Information("[CoopFixes] PurpleGarden restored {Count} door pairs", edges.Count / 2);
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Restoring PurpleGarden doors"); }
    }
}
