using System.Reflection;
using System.Text.Json;
using dc.tool;
using DeadCellsMultiplayerMod;
using ModCore.Utilities;
using File = System.IO.File;
using Path = System.IO.Path;

namespace CoopFixes;

public sealed partial class Entry
{
    private static readonly Func<string> CharacterFolder = Bind<Func<string>>(Lobby, "get_CharacterFolder");
    private static readonly Func<int?, int> Slot = Bind<Func<int?, int>>(Lobby, "ResolveSaveSlotNumber");
    private static readonly FieldInfo CharacterSlot = Field(Lobby, "_characterSlot");
    private static readonly FieldInfo CharacterBlocked = Field(Lobby, "_characterBlocked");
    private static readonly FieldInfo CharacterSession = Field(Lobby, "_characterSession");
    private static readonly Func<long> Generation = Bind<Func<long>>(ModType("CoopSession"), "get_Generation");
    private static readonly Action<ItemMetaManager> SaveResearch = Bind<Action<ItemMetaManager>>(Lobby, "ResearchUnlocked");
    private static readonly Func<bool> ClientPlaying = Bind<Func<bool>>(Lobby, "IsClientInActualRun");
    private static readonly Func<bool> LoadingWorld = Bind<Func<bool>>(Lobby, "get_IsClientHostWorldLoadActive");
    private static readonly Action<dc.User, int?> Restore = Bind<Action<dc.User, int?>>(Lobby, "ApplySlotProgress");
    private delegate bool PendingRestart(out int seed);
    private static readonly PendingRestart HasRestartSeed =
        Bind<PendingRestart>(ModType("GameDataSync"), "TryPeekSameRunRestartSeed");
    private static readonly Func<bool> BossRushPending = Bind<Func<bool>>(Lobby, "HasPendingRemoteBossRushLaunch");
    private static readonly Func<dc.User, bool> IsForeign = Bind<Func<dc.User, bool>>(Lobby, "IsForeignWorldUser");
    private static readonly Action<dc.User, bool, int?> RestoreLinked =
        Bind<Action<dc.User, bool, int?>>(Lobby, "ApplyLink");
    private static readonly Func<string, int, string> ResearchPath =
        Bind<Func<string, int, string>>(Lobby, "ProgressPath");

    private static string Purchases(string folder, int slot) => Path.Combine(folder, $"slot-{slot}.purchases.json");

    // Main.getGame can create a fresh User when the client has no user_N.dat.
    // During an in-game restart DCMM takes its nested-launch early return and
    // skips ApplySlotProgress. Restore before the game derives the loadout,
    // flask and cosmetics. Never serialize the guest's copy of the world.
    private static void BeforeGuestRestart(dc.User __1, dc.LaunchMode __6)
    {
        try
        {
            if (ModEntry._net is not { IsHost: false, IsAlive: true } || __6 is not dc.LaunchMode.NewGame ||
                __1 == null || !ClientPlaying() || LoadingWorld() || IsForeign(__1) || mergingResearch ||
                __1.HashlinkPointer != dc.Main.Class.ME?.user?.HashlinkPointer) return;

            int slot = (int)CharacterSlot.GetValue(null)!;
            if (!CoopRules.RestoreAtRestart(slot, Slot(null),
                    (long)CharacterSession.GetValue(null)! == Generation(),
                    __1.game is { destroyed: false }, HasRestartSeed(out _), BossRushPending())) return;

            string folder = CharacterFolder();
            bool research = File.Exists(ResearchPath(folder, slot));
            bool outfit = File.Exists(ProfilePath(folder, slot));
            bool purchases = File.Exists(Purchases(folder, slot));
            Restore(__1, slot);
            RestoreLinked(__1, true, slot);
            Log.Information("[CoopFixes] Guest restart slot {Slot}, files present: research={Research}, profile={Profile}, purchases={Purchases}",
                slot, research, outfit, purchases);
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Reading guest profile before restart"); }
    }

    private static void InstallProgress()
    {
        Hook_ItemMetaManager.investOnItemProgress += (orig, meta, id) =>
        {
            bool complete = orig(meta, id);
            // The Collector writes ItemProgress.unlocked directly, without calling
            // unlockItem. This can be the last frame before a transition or restart.
            if (complete) RecordPurchase(meta, id);
            return complete;
        };
    }

    private static void RecordPurchase(ItemMetaManager meta, dc.String id)
    {
        try
        {
            if (ModEntry._net is not { IsHost: false, IsAlive: true } || !ClientPlaying() ||
                LoadingWorld() || Restarting() || CharacterBlocked.GetValue(null) is not false ||
                (long)CharacterSession.GetValue(null)! != Generation() || dc.pr.Game.Class.ME?.user is not { } user ||
                meta.HashlinkPointer != user.itemMeta?.HashlinkPointer || id == null ||
                !meta.hasUnlockedItem(id)) return;
            int slot = (int)CharacterSlot.GetValue(null)!;
            if (slot < 0 || slot != Slot(null)) return;
            // Use the mod's normal profile writer immediately, even when the
            // sidecar is missing or unreadable.
            SaveResearch(meta);
            string folder = CharacterFolder();
            string path = Purchases(folder, slot);
            var ids = ReadPurchases(path, slot);
            if (!ids.Add(id.ToString())) return;
            Directory.CreateDirectory(folder);
            var data = new CoopRules.Purchases(slot, ids.Order(StringComparer.Ordinal).ToArray());
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(data));
            File.Move(path + ".tmp", path, true);
            Log.Information("[CoopFixes] Saved guest purchase {Item} in slot {Slot}", id.ToString(), slot);
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Recording guest purchase"); }
    }

    private static HashSet<string> ReadPurchases(string path, int slot)
    {
        if (!File.Exists(path)) return new(StringComparer.Ordinal);
        return CoopRules.Purchases.Read(File.ReadAllBytes(path), slot);
    }

    private static void BeforeProfileWrite(dc.User __0)
    {
        // SaveProfile normally replaces the whole slot snapshot. Merge back
        // earlier unlocks and forge contributions before it serializes a fresh run.
        try
        {
            if (__0?.itemMeta?.itemProgress == null || !ClientPlaying() || LoadingWorld() ||
                __0.HashlinkPointer != dc.pr.Game.Class.ME?.user?.HashlinkPointer) return;
            int slot = (int)CharacterSlot.GetValue(null)!;
            if (slot < 0 || slot != Slot(null) || mergingResearch) return;
            SaveGuestProfile(__0);
            mergingResearch = true;
            try { Restore(__0, slot); }
            finally { mergingResearch = false; }
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Merging prior guest research"); }
    }

    private static void AfterProfileRead(dc.User __0, int? __1)
    {
        try
        {
            if (ModEntry._net is not { IsAlive: true } || __0 == null) return;
            int slot = Slot(__1);
            RestoreGuestProfile(__0, slot);
            if (__0.itemMeta?.itemProgress is not { } items) return;
            var ids = ReadPurchases(Purchases(CharacterFolder(), slot), slot);
            if (ids.Count == 0) return;
            int restored = 0;
            for (int i = 0; i < items.length; i++)
            {
                if (items.getDyn(i) is not ItemProgress progress || progress.itemId?.ToString() is not string id ||
                    !ids.Contains(id)) continue;
                if (!progress.unlocked)
                {
                    progress.unlocked = true;
                    progress.investedCells = 0;
                    restored++;
                }
                // Restore every matching entry. hasUnlockedItem reads the first
                // duplicate, while the base mod indexes the last one.
            }
            foreach (var id in ids)
            {
                var key = id.AsHaxeString();
                if (dc.Data.Class.item.byId.get(key) == null || __0.itemMeta.hasUnlockedItem(key)) continue;
                items.push(new ItemProgress(key) { unlocked = true });
                restored++;
            }
            if (restored > 0) Log.Information("[CoopFixes] Restored {Count} purchases, slot {Slot}", restored, slot);
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Reading guest purchases"); }
    }

    private static void ClearPurchases(string __0, int __1)
    {
        try
        {
            // Mirror explicit slot removal/import only, never the end of a run.
            if (__1 >= 0 && string.Equals(Path.GetFullPath(__0), Path.GetFullPath(CharacterFolder()),
                StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(Purchases(__0, __1));
                File.Delete(ProfilePath(__0, __1));
            }
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Clearing deleted slot's purchases"); }
    }
}
