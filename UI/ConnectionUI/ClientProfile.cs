using dc.tool;
using File = System.IO.File;
using Path = System.IO.Path;
using ModCore.Utilities;
using System.Text.Json;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    private static dc.User? _continueProfile;
    private static byte[]? _lastProfile;
    private sealed record Blueprint(string Id, int Cells, bool Unlocked);
    private sealed record SlotProgress(int Slot, int[] Forge, Blueprint[] Items);
    private static string ProgressPath(string folder, int slot) => Path.Combine(folder, $"slot-{slot}.progress");

    // Read the selected native slot BEFORE redirecting Save to the host's scratch file.
    private static void CaptureContinueProfile()
    {
        _continueProfile = null;
        var previous = _forceMultiplayerSaveStore;
        try
        {
            _forceMultiplayerSaveStore = true;
            int slot = ResolveSaveSlotNumber(null);
            bool includeUser = true;
            var slots = Save.Class.listSlots.Invoke(HaxeProxy.Runtime.Ref<bool>.From(ref includeUser));
            for (int i = 0; i < slots.length; i++)
            {
                var info = slots.getDyn(i);
                if (info.index != slot) continue;
                _continueProfile = info.user;
                break;
            }
        }
        catch (Exception ex) { _log?.Warning(ex, "[Continue] Cannot read local profile"); }
        finally { _forceMultiplayerSaveStore = previous; }
    }

    private static void RestoreContinueProfile(dc.User user)
    {
        var local = _continueProfile;
        _continueProfile = null;
        if (local?.itemMeta is { } meta)
        {
            user.itemMeta = meta;
            meta._user = user;
            user.userStats = local.userStats ?? new dc.UserStats();
        }
        else
        {
            _log?.Warning("[Continue] Empty local slot {Slot}, using base unlocks", _characterSlot);
            user.userStats = new dc.UserStats();
            user.itemMeta = new ItemMetaManager(user);
            user.itemMeta.revealAllBaseItems();
        }
        ApplySlotProgress(user);
    }

    // Client User saves are blocked. Only persistent research belongs here.
    // Equipped mutations are in Inventory, borrowed runes must never enter this file.
    private static void SaveProfile(dc.User user)
    {
        try
        {
            var meta = user.itemMeta;
            if (meta?.itemProgress == null || meta.forgeInvestedCells == null) return;
            var items = new List<Blueprint>(meta.itemProgress.length);
            for (int i = 0; i < meta.itemProgress.length; i++)
                if (meta.itemProgress.getDyn(i) is ItemProgress entry && entry.itemId?.ToString() is string id)
                    items.Add(new(id, entry.investedCells, entry.unlocked));
            var forge = Enumerable.Range(1, 3).Select(i => (int)meta.f_getInvestedCells(i)).ToArray();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new SlotProgress(_characterSlot, forge, items.ToArray()));
            if (bytes.AsSpan().SequenceEqual(_lastProfile)) return;
            Directory.CreateDirectory(CharacterFolder);
            var path = ProgressPath(CharacterFolder, _characterSlot);
            File.WriteAllBytes(path + ".tmp", bytes);
            File.Move(path + ".tmp", path, true);
            _lastProfile = bytes;
        }
        catch (Exception ex) { _log?.Warning(ex, "[Continue] Cannot save research"); }
    }

    internal static void ApplySlotProgress(dc.User user)
    {
        try
        {
            int slot = ResolveSaveSlotNumber(null);
            var path = ProgressPath(CharacterFolder, slot);
            if (!File.Exists(path) || user.itemMeta is not { } meta) return;
            var saved = JsonSerializer.Deserialize<SlotProgress>(File.ReadAllBytes(path));
            if (saved == null || saved.Slot != slot || saved.Forge is not { Length: 3 } ||
                saved.Items is not { Length: <= 4096 }) return;
            for (int i = 1; i <= 3; i++)
                if (saved.Forge[i-1] > meta.f_getInvestedCells(i))
                    meta.forgeInvestedCells.set(i, saved.Forge[i-1]);
            var entries = new Dictionary<string, ItemProgress>();
            for (int i = 0; i < meta.itemProgress.length; i++)
                if (meta.itemProgress.getDyn(i) is ItemProgress entry && entry.itemId?.ToString() is string id)
                    entries[id] = entry;
            foreach (var item in saved.Items)
            {
                if (!entries.TryGetValue(item.Id, out var entry))
                {
                    var id = item.Id.AsHaxeString();
                    if (dc.Data.Class.item.byId.get(id) == null) continue;
                    entries[item.Id] = entry = new ItemProgress(id);
                    meta.itemProgress.push(entry);
                }
                if (entry.unlocked) continue;
                entry.unlocked = item.Unlocked;
                entry.investedCells = Math.Max(entry.investedCells, item.Cells);
            }
        }
        catch (Exception ex) { _log?.Warning(ex, "[Continue] Cannot restore research"); }
    }

    internal static void DeleteProfile(string folder, int slot)
    {
        // The characters directory is created only on the first client checkpoint.
        // File.Delete tolerates missing files but can throw for a missing parent.
        try { File.Delete(ProgressPath(folder, slot)); }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Warning(ex, "[Continue] Could not clear research for slot {Slot}", slot);
        }
    }
}
