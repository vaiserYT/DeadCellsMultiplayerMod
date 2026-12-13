using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.hl.types;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Events.Interfaces.Game.Hero;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.AdvancedCoop;

/// <summary>
/// Lobby heartbeat and permanent unlock progression layer on top of the multiplayer base.
/// This is not enemy/mob sync — combat entities are owned by <c>MobsSynchronization</c>.
/// It deliberately avoids constructing fake heroes/items during HeroInit.
/// </summary>
public sealed class CoopAdvancedHardening :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IOnHeroUpdate
{
    private static readonly object Sync = new();
    // True means an explicit gain. A later snapshot must never downgrade a queued gain.
    private static readonly Dictionary<string, bool> PendingPermanentItems = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<User, RuneProgress> ProgressByUser = new();
    private static ILogger? _log;
    private static long _nextLobbyHeartbeatTicks;
    private static long _nextProgressSyncTicks;
    private static long _nextProgressFullResendTicks;
    private static long _nextHudStatusTicks;
    private static string _lastSentProgress = string.Empty;
    private static string _lastAppliedProgress = string.Empty;
    private static int _lastKnownRemoteCount = -1;
    private static bool _wasConnected;
    private static NetNode? _hudSessionNet;
    private static bool _connectedHudMessageShown;

    private const double LobbyHeartbeatSeconds = 0.50;
    private const double ProgressSyncSeconds = 1.50;
    private const double ProgressFullResendSeconds = 10.0;
    private const double HudStatusSeconds = 3.00;
    private const int MaxPermanentProgressItems = 4096;
    private const int MaxPermanentItemIdChars = 128;

    public CoopAdvancedHardening(ModEntry entry)
    {
        _log = entry.Logger;
        EventSystem.AddReceiver(this);
    }

    void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
    {
        _log = entry.Logger;
        entry.Logger.Information("\x1b[32m[[CoopAdvancedHardening] Initializing advanced co-op hardening...]\x1b[0m ");
    }

    void IOnFrameUpdate.OnFrameUpdate(double dt)
    {
        DlcMaskSync.Tick();
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
        {
            _wasConnected = false;
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_nextLobbyHeartbeatTicks == 0 || now >= _nextLobbyHeartbeatTicks)
        {
            _nextLobbyHeartbeatTicks = now + SecondsToTicks(LobbyHeartbeatSeconds);
            SendLobbyHeartbeat(net);
            LobbySession.RefreshRoomStatusMenuIfVisible();
        }

        if (_nextProgressSyncTicks == 0 || now >= _nextProgressSyncTicks)
        {
            _nextProgressSyncTicks = now + SecondsToTicks(ProgressSyncSeconds);
            // Before anything is compared or reported: unlocks recorded in an earlier session are
            // part of this save, not something gained now.
            RestoreUnlockRecord(net);
            ReportLocalProgressGains(net);
            ApplyPendingPermanentProgress();
            SendPermanentProgress(net);
        }

        if (_nextHudStatusTicks == 0 || now >= _nextHudStatusTicks)
        {
            _nextHudStatusTicks = now + SecondsToTicks(HudStatusSeconds);
            PushConnectionHudStatus(net);
        }
    }

    void IOnHeroUpdate.OnHeroUpdate(double dt)
    {
        if (LobbySession.NetRef is not { IsAlive: true } net)
            return;
        // Take the baseline before the first pickup, even if the next heartbeat is far away.
        if (LiveUser() is { } user && !ReferenceEquals(user, _baselineUser))
        {
            RestoreUnlockRecord(net);
            ReportLocalProgressGains(net);
        }
        ApplyPendingPermanentProgress();
    }

    private static long SecondsToTicks(double seconds) => (long)(Stopwatch.Frequency * seconds);

    private static void SendLobbyHeartbeat(NetNode net)
    {
        try
        {
            var level = ModEntry.me?._level?.map?.id?.ToString() ?? ModEntry.Instance?.levelId ?? string.Empty;
            var seed = LobbySession.TryGetKnownSeed(out var knownSeed) ? knownSeed : 0;
            net.SendLobbyState(LobbySession.Username, level, seed, GetLocalPermanentProgressSignature());
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Lobby heartbeat failed: {Message}", ex.Message);
        }
    }

    internal static void PrimeHostProgressSnapshot(NetNode? net)
    {
        if (net == null || !net.IsHost)
            return;

        try
        {
            var payload = BuildLocalPermanentProgressPayload();
            if (string.IsNullOrWhiteSpace(payload))
                return;

            // This may run before any friend is fully connected. NetNode caches the payload even
            // with zero peers so TCP and Steam initial-state replay can deliver host progression
            // before GEN/RUNCOMMIT and before the client's first procedural generation.
            _lastSentProgress = payload;
            _nextProgressFullResendTicks = Stopwatch.GetTimestamp() + SecondsToTicks(ProgressFullResendSeconds);
            net.SendRuneProgress(payload);
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Initial host progress snapshot failed: {Message}", ex.Message);
        }
    }

    private static void SendPermanentProgress(NetNode net)
    {
        if (net == null || !net.IsHost)
            return;

        try
        {
            var payload = BuildLocalPermanentProgressPayload();
            if (string.IsNullOrWhiteSpace(payload))
                return;

            var now = Stopwatch.GetTimestamp();
            var changed = !string.Equals(payload, _lastSentProgress, StringComparison.Ordinal);
            var fullResendDue = _nextProgressFullResendTicks == 0 || now >= _nextProgressFullResendTicks;
            if (!changed && !fullResendDue)
                return;

            _lastSentProgress = payload;
            _nextProgressFullResendTicks = now + SecondsToTicks(ProgressFullResendSeconds);
            net.SendRuneProgress(payload);
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Progress sync send failed: {Message}", ex.Message);
        }
    }

    private static User? _baselineUser;
    private const int MaxProgressGainsPerReport = 16;

    private static void ReportLocalProgressGains(NetNode net)
    {
        try
        {
            var user = LiveUser();
            if (user?.itemMeta?.permanentItems == null || (!net.IsHost && net.id <= 0))
                return;

            var gains = ProgressByUser.GetOrCreateValue(user)
                .ObserveLocal(GetLocalPermanentProgressIds(), MaxProgressGainsPerReport);
            _baselineUser = user;
            if (gains == null)
                return;

            // A guest cannot save the reconstructed world. Keep the pickup locally even if
            // the connection closes before the host can echo its confirmation.
            if (!net.IsHost)
                WriteUnlockRecord(gains);
            net.SendRuneGain(string.Join(",", gains));
            _log?.Information("[CoopAdvanced] Reported {Count} local unlock(s) earned this session", gains.Count);
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Reporting session unlocks failed: {Message}", ex.Message);
        }
    }

    // Guest rewards survive in a per-slot file until the player hosts and saves.
    // Legacy records have no provenance. Preserve them rather than deleting real pickups.
    private static User? _unlockRecordRestoredUser;
    private static readonly object UnlockRecordSync = new();

    private static string GetUnlockRecordPath(int slot) =>
        LobbySession.GetAbsoluteSavePath(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{LobbySession.MultiplayerSaveFolderName}/coop_unlocks_{slot}.json"));

    private static HashSet<string> ReadUnlockRecord(int slot)
    {
        var record = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = GetUnlockRecordPath(slot);
            if (!System.IO.File.Exists(path))
                return record;

            var stored = System.Text.Json.JsonSerializer.Deserialize<string[]>(System.IO.File.ReadAllText(path));
            if (stored == null)
                return record;

            foreach (var raw in stored)
            {
                if (record.Count >= MaxPermanentProgressItems)
                    break;

                var id = SanitizePermanentItemId(raw ?? string.Empty);
                if (id.Length > 0 && IsProgressPermanentItem(id))
                    record.Add(id);
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Unlock record for slot {Slot} could not be read: {Message}", slot, ex.Message);
        }

        return record;
    }

    private static void WriteUnlockRecord(IEnumerable<string> ids)
    {
        try
        {
            if (ids == null || !LobbySession.ShouldUseMultiplayerSaveStore())
                return;

            var slot = LobbySession.ResolveSaveSlotNumber(null);
            lock (UnlockRecordSync)
            {
                var record = ReadUnlockRecord(slot);
                var changed = false;
                foreach (var raw in ids)
                {
                    var id = SanitizePermanentItemId(raw ?? string.Empty);
                    if (id.Length == 0 || !IsProgressPermanentItem(id))
                        continue;
                    changed |= record.Add(id);
                }

                if (!changed)
                    return;

                LobbySession.EnsureMultiplayerSaveFolderExists();
                var path = GetUnlockRecordPath(slot);
                var temp = path + ".tmp";
                System.IO.File.WriteAllText(
                    temp,
                    System.Text.Json.JsonSerializer.Serialize(record.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray()));
                System.IO.File.Move(temp, path, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Unlock record could not be written: {Message}", ex.Message);
        }
    }

    internal static void DeleteUnlockRecord(int slot)
    {
        try
        {
            lock (UnlockRecordSync)
            {
                var path = GetUnlockRecordPath(slot);
                if (System.IO.File.Exists(path))
                    System.IO.File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Unlock record for slot {Slot} could not be deleted: {Message}", slot, ex.Message);
        }
    }

    /// <summary>
    /// Puts recorded unlocks back into the save being played, once per loaded save. Runs for the
    /// host role too: a player who earned a rune as a guest and hosts next time still has it only
    /// in the record until that first hosted session saves.
    /// </summary>
    private static void RestoreUnlockRecord(NetNode net)
    {
        try
        {
            if (net == null || !LobbySession.ShouldUseMultiplayerSaveStore())
                return;

            // Same readiness rule as the gain baseline: a live hero means the save has loaded.
            var user = LiveUser();
            if (user == null || ReferenceEquals(_unlockRecordRestoredUser, user))
                return;

            _unlockRecordRestoredUser = user;
            HashSet<string> record;
            lock (UnlockRecordSync)
                record = ReadUnlockRecord(LobbySession.ResolveSaveSlotNumber(null));
            if (record.Count == 0)
                return;

            var meta = user.itemMeta ?? new ItemMetaManager(user);
            meta.itemProgress ??= (ArrayObj)ArrayUtils.CreateDyn().array;
            meta.permanentItems ??= (ArrayObj)ArrayUtils.CreateDyn().array;
            user.itemMeta = meta;

            var restored = 0;
            foreach (var id in record)
            {
                // A replay may have temporarily granted this ID before the record loaded.
                ProgressByUser.GetOrCreateValue(user).ObserveRemote(id, added: false, earned: true);
                var hx = id.AsHaxeString();
                if (!meta.hasPermanentItem(hx) && meta.addPermanentItem(hx))
                    restored++;
            }

            if (restored > 0)
                _log?.Information("[CoopAdvanced] Restored {Count} unlock(s) recorded in earlier co-op sessions", restored);
        }
        catch (Exception ex)
        {
            // Retry on a later tick rather than marking a half-applied save as done.
            _unlockRecordRestoredUser = null;
            _log?.Warning("[CoopAdvanced] Restoring the unlock record failed: {Message}", ex.Message);
        }
    }

    private static void PushConnectionHudStatus(NetNode net)
    {
        try
        {
            if (!ReferenceEquals(_hudSessionNet, net))
            {
                _hudSessionNet = net;
                _connectedHudMessageShown = false;
                _lastKnownRemoteCount = -1;
                _wasConnected = false;
            }

            var connected = net.HasRemote;
            var remoteCount = net.IsHost ? NetNode.ConnectedClientCount : (connected ? 1 : 0);
            if (connected == _wasConnected && remoteCount == _lastKnownRemoteCount)
                return;

            var previousRemoteCount = _lastKnownRemoteCount;
            _wasConnected = connected;
            _lastKnownRemoteCount = remoteCount;
            if (connected)
            {
                // HasRemote can briefly flap while changing levels or while Steam renegotiates its
                // P2P route. Treat the notification as session state, not a heartbeat, so chat is
                // never flooded with repeated "connected" messages during an otherwise healthy run.
                if (!_connectedHudMessageShown || (net.IsHost && remoteCount > System.Math.Max(0, previousRemoteCount)))
                {
                    var status = net.IsHost
                        ? string.Format(CultureInfo.CurrentCulture, LobbySession.Localize("Co-op: {0} friend(s) connected"), remoteCount)
                        : LobbySession.Localize("Co-op: connected to host");
                    MultiplayerUI.PushSystemMessage(status, 4.0, 1.0);
                    _connectedHudMessageShown = true;
                }
            }
        }
        catch
        {
        }
    }

    public static void ReceiveLobbyState(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return;

        // Live-room heartbeat only. Username updates are applied when the value actually changes
        // (ReceiveRemoteUsername is change-gated) so this path must not spam logs/UI refreshes.
        try
        {
            var parts = payload.Split('|');
            var nameIndex = parts.Length >= 2 ? 1 : 0;
            if (parts.Length > nameIndex && !string.IsNullOrWhiteSpace(parts[nameIndex]))
            {
                var name = parts[nameIndex].Trim();
                if (name.Length > 64)
                    name = name[..64];
                LobbySession.ReceiveRemoteUsername(name);
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Lobby state parse failed: {Message}", ex.Message);
        }
    }

    internal static void ReceiveRuneProgress(NetNode source, string payload, bool earned)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return;

        lock (Sync)
        {
            if (!ReferenceEquals(source, LobbySession.NetRef) || !source.IsAlive)
                return;
            var processed = 0;
            foreach (var raw in payload.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (processed++ >= MaxPermanentProgressItems || PendingPermanentItems.Count >= MaxPermanentProgressItems)
                    break;

                var id = SanitizePermanentItemId(raw);
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                if (!IsProgressPermanentItem(id))
                    continue;
                PendingPermanentItems[id] = earned || PendingPermanentItems.GetValueOrDefault(id);
            }
        }

        // Initial-state replay deliberately sends RUNEPROG before GEN/RUNCOMMIT. Apply that
        // snapshot on the game thread immediately instead of waiting for the 1.5s heartbeat: on a
        // fresh/different save the client's first LevelGen can otherwise start before the host's
        // mobility/rune state is visible, recreating the old "same seed but only same save works"
        // race. The coalesced action is also safe when no User exists yet; the normal frame/hero
        // retry keeps the pending items until one becomes available.
        MainThreadPump.EnqueueCriticalMainThreadCoalesced(
            "coop:apply-host-progress",
            ApplyPendingPermanentProgress);
    }

    private static void ApplyPendingPermanentProgress()
    {
        if (LobbySession.NetRef is not { IsAlive: true } net)
            return;

        KeyValuePair<string, bool>[] pending;
        User? user;
        lock (Sync)
        {
            if (PendingPermanentItems.Count == 0)
                return;
            // Allow the initial snapshot before generation, but apply rewards only to
            // the live run, never to a title-screen user or an outgoing save.
            user = LiveUser();
            if (user == null && PendingPermanentItems.ContainsValue(true))
                return;
            user ??= GetUser();
            if (user == null)
                return;
            pending = PendingPermanentItems.ToArray();
            PendingPermanentItems.Clear();
        }

        try
        {
            var meta = user.itemMeta ?? new ItemMetaManager(user);
            meta.itemProgress ??= (ArrayObj)ArrayUtils.CreateDyn().array;
            meta.permanentItems ??= (ArrayObj)ArrayUtils.CreateDyn().array;
            user.itemMeta = meta;

            var progress = ProgressByUser.GetOrCreateValue(user);
            var added = 0;
            List<string>? rewards = null;
            foreach (var (id, earned) in pending)
            {
                var hx = id.AsHaxeString();
                var isNew = !meta.hasPermanentItem(hx) && meta.addPermanentItem(hx);
                progress.ObserveRemote(id, isNew, earned);
                if (isNew)
                    added++;
                // A snapshot may have arrived just before the award. Promote even an
                // already visible unlock on guests. Only the host rebroadcasts new IDs.
                if (earned && (!net.IsHost || isNew))
                    (rewards ??= new()).Add(id);
            }

            if (rewards != null)
            {
                if (net.IsHost)
                    net.SendRuneGain(string.Join(",", rewards));
                else
                    WriteUnlockRecord(rewards);
            }

            if (added > 0)
            {
                var sig = string.Join(",", pending.Select(x => x.Key).OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                if (!string.Equals(sig, _lastAppliedProgress, StringComparison.Ordinal))
                {
                    _lastAppliedProgress = sig;
                    MultiplayerUI.PushSystemMessage(
                        string.Format(CultureInfo.CurrentCulture, LobbySession.Localize("Co-op progression synced: +{0} unlock(s)"), added),
                        6.0,
                        1.5);
                    _log?.Information("[CoopAdvanced] Applied {Count} synced permanent unlocks", added);
                }
            }
        }
        catch (Exception ex)
        {
            // Hashlink objects can be temporarily unavailable during a transition. Requeue instead
            // of losing progression permanently; the next Hero/Frame update will retry.
            lock (Sync)
            {
                if (ReferenceEquals(net, LobbySession.NetRef))
                    foreach (var (id, earned) in pending)
                        PendingPermanentItems[id] = earned || PendingPermanentItems.GetValueOrDefault(id);
            }
            _log?.Warning("[CoopAdvanced] Applying permanent progress failed: {Message}", ex.Message);
        }
    }

    private static string BuildLocalPermanentProgressPayload()
    {
        var ids = GetLocalPermanentProgressIds();
        return ids.Count == 0 ? string.Empty : string.Join(",", ids.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
    }

    private static string GetLocalPermanentProgressSignature()
    {
        var ids = GetLocalPermanentProgressIds();
        return ids.Count.ToString(CultureInfo.InvariantCulture);
    }

    private static List<string> GetLocalPermanentProgressIds()
    {
        var result = new List<string>();
        var user = GetUser();
        var arr = user?.itemMeta?.permanentItems;
        if (arr == null)
            return result;

        try
        {
            for (int i = 0; i < arr.length; i++)
            {
                var id = SanitizePermanentItemId(arr.getDyn(i)?.ToString() ?? string.Empty);
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                if (!IsProgressPermanentItem(id))
                    continue;
                if (!result.Any(existing => string.Equals(existing, id, StringComparison.OrdinalIgnoreCase)))
                    result.Add(id);
            }
        }
        catch
        {
        }

        return result;
    }

    // A client can stay in the same game after disconnect. Remove only IDs that
    // this session actually injected. Keep failed cleanups tagged for the save guard.
    internal static bool TryReleaseBorrowedRunes(User user, bool endSession = false)
    {
        if (user == null || !ProgressByUser.TryGetValue(user, out var progress))
            return true;
        try
        {
            if (!endSession && !progress.HasBorrowed)
                return true;
            if (progress.HasBorrowed && user.itemMeta?.permanentItems is { } items)
            {
                for (int i = items.length - 1; i >= 0; i--)
                {
                    var item = items.getDyn(i);
                    if (item?.ToString() is string id && progress.IsBorrowed(id) && !items.remove(item))
                        return false;
                }
            }
            ProgressByUser.Remove(user);
            return true;
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Could not remove temporary unlocks: {Message}", ex.Message);
            return false;
        }
    }

    internal static void ResetSessionState()
    {
        lock (Sync)
        {
            PendingPermanentItems.Clear();
            _lastSentProgress = string.Empty;
            _lastAppliedProgress = string.Empty;
        }

        foreach (var (user, _) in ProgressByUser)
            TryReleaseBorrowedRunes(user, endSession: true);
        _baselineUser = null;
        _unlockRecordRestoredUser = null;

        _nextLobbyHeartbeatTicks = 0;
        _nextProgressSyncTicks = 0;
        _nextProgressFullResendTicks = 0;
        _nextHudStatusTicks = 0;
        _lastKnownRemoteCount = -1;
        _wasConnected = false;
        _hudSessionNet = null;
        _connectedHudMessageShown = false;
    }

    // On a host disconnect the menu can keep a reference to the destroyed hero
    // and its foreign save until another hero spawns.
    internal static User? LiveUser()
    {
        try { return ModEntry.me is { destroyed: false } hero ? hero._level?.game?.user : null; }
        catch { return null; }
    }

    private static User? GetUser()
    {
        if (LiveUser() is { } live) return live;
        try { if (ModEntry.me is { destroyed: true }) return dc.Main.Class.ME?.user; }
        catch { return null; }
        try { if (ModEntry.Instance?.game?.user != null) return ModEntry.Instance.game.user; } catch { }
        try { if (dc.pr.Game.Class.ME?.user != null) return dc.pr.Game.Class.ME.user; } catch { }
        try { if (dc.Main.Class.ME?.user != null) return dc.Main.Class.ME.user; } catch { }
        return null;
    }

    private static string SanitizePermanentItemId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return string.Empty;
        var safe = id.Trim().Replace("|", "/").Replace(",", ";").Replace("\r", string.Empty).Replace("\n", string.Empty);
        return safe.Length <= MaxPermanentItemIdChars ? safe : safe[..MaxPermanentItemIdChars];
    }

    private static bool IsProgressPermanentItem(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        // Mobility/rune/progression unlocks. Kept broad because Dead Cells internal IDs vary by version/DLC.
        var lower = id.ToLowerInvariant();
        return lower.Contains("rune") ||
               lower.Contains("key") ||
               lower.Contains("teleport") ||
               lower.Contains("spider") ||
               lower.Contains("belier") ||
               lower.Contains("ram") ||
               lower.Contains("gardener") ||
               lower.Contains("vine") ||
               lower.Contains("wall") ||
               lower.Contains("challenger") ||
               lower.Contains("homunculus") ||
               lower.Contains("explokey") ||
               lower.Contains("pokebomb") ||
               lower.Contains("mirror") ||
               lower.Contains("backpack") ||
               lower.Contains("armory") ||
               lower.Contains("recycling") ||
               lower.Contains("shopcategor");
    }
}
