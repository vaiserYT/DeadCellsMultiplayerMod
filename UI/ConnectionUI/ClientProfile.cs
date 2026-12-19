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
    internal sealed record Blueprint(string Id, int Cells, bool Unlocked);
    internal sealed record SlotProgress(int Slot, int[] Forge, Blueprint[] Items,
        int? Runs = null, int Completed = 0, string[]? Tutorials = null, int CollectorFlags = 0)
    {
        // The old format was only written from a running client character.
        // It proves one run was started, even when the native slot is empty.
        internal int StartedRuns => Runs ?? 1;
        internal static SlotProgress? Read(byte[] bytes, int slot)
        {
            var saved = JsonSerializer.Deserialize<SlotProgress>(bytes);
            return saved != null && saved.Slot == slot && saved.Forge is { Length: 3 } &&
                saved.Items is { Length: <= 4096 } && saved.Runs is not (< 0 or int.MaxValue) &&
                saved.Completed >= 0 && saved.Completed <= saved.StartedRuns &&
                saved.Tutorials is not { Length: > 1024 } ? saved : null;
        }
    }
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
        // Never journal another player's tutorial/Collector flags on Continue.
        user.tutorial = local?.tutorial ?? new Tutorial();
        user.flags = local?.flags ?? new dc.hxbit.EnumFlagsData();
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
        ApplySlotProgress(user, _characterSlot);
        // A first-time join via Continue skips User.newGame entirely.
        if (user.userStats.runs == 0) user.userStats.runs = 1;
    }

    internal static void ResearchUnlocked(ItemMetaManager meta)
    {
        if (_role != NetRole.Client || !_inActualRun || _characterBlocked ||
            _characterSession != CoopSession.Generation) return;
        // Do not wait for the next character checkpoint. The client may die
        // or leave before that tick. Ignore previews and users being loaded.
        if (dc.pr.Game.Class.ME?.user is { } user && user.itemMeta?.HashlinkPointer == meta.HashlinkPointer)
            SaveProfile(user);
    }

    // Client User saves are blocked. Only personal progression belongs here.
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
            var tutorials = new List<string>();
            if (user.tutorial?.dones is { } dones)
            {
                var keys = dones.keys();
                while (keys.hasNext.Invoke()) tutorials.Add(keys.next.Invoke().ToString());
                tutorials.Sort(StringComparer.Ordinal);
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new SlotProgress(_characterSlot, forge, items.ToArray(),
                user.userStats?.runs, user.userStats?.runsCompleted ?? 0, tutorials.ToArray(), (user.flags?.value ?? 0) & 3));
            if (bytes.AsSpan().SequenceEqual(_lastProfile)) return;
            Directory.CreateDirectory(CharacterFolder);
            var path = ProgressPath(CharacterFolder, _characterSlot);
            File.WriteAllBytes(path + ".tmp", bytes);
            File.Move(path + ".tmp", path, true);
            _lastProfile = bytes;
        }
        catch (Exception ex) { _log?.Warning(ex, "[Continue] Cannot save research"); }
    }

    internal static void ApplySlotProgress(dc.User user, int? pinnedSlot = null)
    {
        try
        {
            int slot = pinnedSlot ?? ResolveSaveSlotNumber(null);
            var path = ProgressPath(CharacterFolder, slot);
            if (!File.Exists(path)) return;
            var saved = SlotProgress.Read(File.ReadAllBytes(path), slot);
            if (saved == null) return;
            // Merge before native User.newGame checks for the first run and
            // increments runs. Applying twice (including Continue) is idempotent.
            var stats = user.userStats ??= new dc.UserStats();
            stats.runs = Math.Max(stats.runs, saved.StartedRuns);
            stats.runsCompleted = Math.Max(stats.runsCompleted, saved.Completed);
            if (user.flags != null) user.flags.value |= saved.CollectorFlags & 3;
            if (saved.Tutorials is { Length: > 0 })
            {
                var tutorial = user.tutorial ??= new Tutorial();
                var dones = tutorial.dones ??= new dc.haxe.ds.StringMap();
                foreach (var id in saved.Tutorials)
                    if (!string.IsNullOrWhiteSpace(id) && id.Length <= 128)
                        dones.set(id.AsHaxeString(), true);
            }
            if (user.itemMeta is not { } meta) return;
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
