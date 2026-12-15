using System.Diagnostics;
using Serilog;

namespace DeadCellsMultiplayerMod.AdvancedCoop;

/// <summary>
/// Makes every player in a session generate the run with the same DLC set.
/// </summary>
/// <remarks>
/// Dead Cells builds levels, mob rosters, item pools and biome routes (the DLC bridges and
/// doors) from the run seed AND the set of installed DLCs. Two players with different DLCs
/// fed the same seed therefore get different worlds: different rooms, different enemies, a door
/// that leads to a DLC biome for one player and is missing for the other. The run seed alone
/// cannot fix that.
///
/// Each player reports the DLC install mask its game computed; the host intersects them and
/// broadcasts the result; every game then plays with exactly that set by lowering its own
/// cached mask. Lowering only: nobody is given content they do not own, and the owner of an
/// extra DLC simply does not see it in that session. The original mask is restored when the
/// session ends.
/// </remarks>
internal static class DlcMaskSync
{
    private const double ResendSeconds = 10.0;

    private static readonly object Sync = new();
    private static readonly Dictionary<int, int> ClientMasks = new();

    private static int? s_ownMask;
    private static volatile int s_effectiveFromHost = -1;
    private static int s_lastBroadcast = -1;
    private static int s_applied = -1;
    private static NetNode? s_sentFor;
    private static long s_nextSendTicks;
    private static bool s_warnedReduced;

    /// <summary>The install mask this game computed for itself, or null while not known yet.</summary>
    internal static int? OwnMask => s_ownMask;

    internal static int? EffectiveMask => s_applied >= 0 ? s_applied : null;

    /// <summary>Test harness: pretend this game owns fewer DLCs (can only remove bits).</summary>
    internal static string TestReduceOwnMask(int keep)
    {
        CaptureOwnMask();
        if (s_ownMask is not int own)
            return "ERR own mask not known yet";
        s_ownMask = own & keep;
        s_sentFor = null; // resend
        return $"OK own mask {own} -> {s_ownMask}";
    }

    internal static string Describe()
    {
        var dlc = dc.tool.DLC.Class;
        string clients;
        lock (Sync)
            clients = ClientMasks.Count == 0 ? "-" : string.Join(",", ClientMasks.Select(kv => kv.Key + ":" + kv.Value));
        return $"installMask={dlc.installMask} dirty={(dlc.installMaskCacheDirty ? 1 : 0)} own={s_ownMask?.ToString() ?? "?"} " +
               $"applied={s_applied} fromHost={s_effectiveFromHost} clients={clients}";
    }

    // ------------------------------------------------------------------ network (any thread)

    internal static void ReceiveClientMask(int userId, int mask)
    {
        if (userId <= 0 || mask < 0)
            return;
        lock (Sync)
            ClientMasks[userId] = mask;
    }

    internal static void ReceiveEffectiveMask(int mask)
    {
        if (mask >= 0)
            s_effectiveFromHost = mask;
    }

    internal static void ForgetClient(int userId)
    {
        lock (Sync)
            ClientMasks.Remove(userId);
    }

    /// <summary>Client: send this game's mask now (called right before READY).</summary>
    internal static void SendOwnMaskNow(NetNode? net)
    {
        try
        {
            if (net == null || !net.IsAlive || net.IsHost || net.id <= 0)
                return;
            CaptureOwnMask();
            if (s_ownMask is int own)
            {
                net.SendDlcMask(own);
                s_sentFor = net;
                s_nextSendTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * ResendSeconds);
            }
        }
        catch (Exception ex)
        {
            Log.Warning("[NetMod][DLC] sending the DLC mask failed: {Message}", ex.Message);
        }
    }

    // ------------------------------------------------------------------ main thread

    /// <summary>Every frame, menus included.</summary>
    internal static void Tick()
    {
        try
        {
            TickCore();
        }
        catch (Exception ex)
        {
            Log.Warning("[NetMod][DLC] tick failed: {Message}", ex.Message);
        }
    }

    private static void TickCore()
    {
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
        {
            RestoreIfApplied();
            return;
        }

        CaptureOwnMask();
        if (s_ownMask is not int own)
            return;

        int effective;
        if (net.IsHost)
        {
            effective = own;
            lock (Sync)
            {
                if (NetNode.ConnectedClientCount == 0)
                    ClientMasks.Clear();
                foreach (var mask in ClientMasks.Values)
                    effective &= mask;
            }

            var now = Stopwatch.GetTimestamp();
            if (effective != s_lastBroadcast || now >= s_nextSendTicks)
            {
                if (NetNode.ConnectedClientCount > 0)
                {
                    net.SendDlcEffective(effective);
                    s_nextSendTicks = now + (long)(Stopwatch.Frequency * ResendSeconds);
                }
                if (effective != s_lastBroadcast)
                {
                    Log.Information("[NetMod][DLC] session DLC mask={Effective} (host owns {Own}, clients {Clients})",
                        effective, own, DescribeClients());
                }
                s_lastBroadcast = effective;
            }
        }
        else
        {
            var now = Stopwatch.GetTimestamp();
            if (net.id > 0 && (!ReferenceEquals(s_sentFor, net) || now >= s_nextSendTicks))
                SendOwnMaskNow(net);

            var fromHost = s_effectiveFromHost;
            if (fromHost < 0)
                return; // nothing agreed yet: keep this game's own set
            effective = own & fromHost;
        }

        Apply(effective, own);
    }

    private static void CaptureOwnMask()
    {
        if (s_ownMask.HasValue)
            return;
        var dlc = dc.tool.DLC.Class;
        // Only a mask the game has finished computing is trusted: an uncomputed 0 would switch
        // every DLC off for the whole session.
        if (dlc.installMaskCacheDirty)
            return;
        s_ownMask = dlc.installMask;
        Log.Information("[NetMod][DLC] this game's DLC install mask={Mask}", s_ownMask);
    }

    private static void Apply(int effective, int own)
    {
        var dlc = dc.tool.DLC.Class;
        if (dlc.installMask != effective || dlc.installMaskCacheDirty)
        {
            dlc.installMask = effective;
            dlc.installMaskCacheDirty = false;
        }

        if (s_applied == effective)
            return;
        s_applied = effective;

        if (effective != own)
        {
            Log.Information("[NetMod][DLC] playing with the DLCs every player owns: mask {Effective} (this game owns {Own})", effective, own);
            if (!s_warnedReduced)
            {
                s_warnedReduced = true;
                try
                {
                    DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(
                        "Not every player owns the same DLCs: this session uses only the DLCs everyone has.",
                        6.0,
                        1.0);
                }
                catch
                {
                }
            }
        }
    }

    private static void RestoreIfApplied()
    {
        if (s_applied < 0)
        {
            lock (Sync)
                ClientMasks.Clear();
            s_effectiveFromHost = -1;
            return;
        }

        try
        {
            if (s_ownMask is int own)
            {
                var dlc = dc.tool.DLC.Class;
                dlc.installMask = own;
                dlc.installMaskCacheDirty = false;
                Log.Information("[NetMod][DLC] session over: DLC install mask restored to {Own}", own);
            }
        }
        finally
        {
            s_applied = -1;
            s_lastBroadcast = -1;
            s_effectiveFromHost = -1;
            s_sentFor = null;
            s_warnedReduced = false;
            lock (Sync)
                ClientMasks.Clear();
        }
    }

    private static string DescribeClients()
    {
        lock (Sync)
            return ClientMasks.Count == 0 ? "none yet" : string.Join(",", ClientMasks.Select(kv => kv.Key + ":" + kv.Value));
    }
}
