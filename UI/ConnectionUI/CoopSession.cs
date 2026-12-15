using DeadCellsMultiplayerMod.PortableCore;

namespace DeadCellsMultiplayerMod;

/// <summary>One transport per game. The launch coordinator owns the run within that transport.</summary>
internal static class CoopSession
{
    internal static NetNode? Current => Volatile.Read(ref ModEntry._net);
    internal static long Generation { get; private set; }
    internal static string LastStop { get; private set; } = "";
    private static readonly SessionWatchdog Watchdog = new();
    private static long _nextCheck;

    internal static void Open(NetNode node)
    {
        if (Interlocked.CompareExchange(ref ModEntry._net, node, null) != null)
        {
            node.Dispose();
            throw new InvalidOperationException("The previous session is still active.");
        }
        Generation++;
        Watchdog.Reset();
        LobbySession.SetRole(node.IsHost ? NetRole.Host : NetRole.Client);
        LobbySession.Log?.Information("[CoopSession] open generation={Generation} role={Role}", Generation, LobbySession.CurrentRole);
    }

    // Retire before flushing or disposing. Late receive callbacks must fail their identity check.
    internal static NetNode? Detach(string reason)
    {
        var node = Interlocked.Exchange(ref ModEntry._net, null);
        if (node == null) return null;
        LastStop = reason;
        LobbySession.Log?.Information("[CoopSession] stop generation={Generation} role={Role} phase={Phase} reason={Reason}",
            Generation, LobbySession.CurrentRole, RunLaunchCoordinator.GetSessionSnapshot().Phase, reason);
        if (Tools.TestHarness.Enabled) Tools.TestHarness.Retire(node);
        return node;
    }

    internal static void Tick()
    {
        var node = Current;
        if (node == null) return;
        var now = Environment.TickCount64;
        if (now < _nextCheck) return;
        _nextCheck = now + 500;
        var state = RunLaunchCoordinator.GetSessionSnapshot();
        var action = Watchdog.Observe(now, state, node.IsHost, node.IsAlive, node.HasRemote);
        if (action == SessionWatchdog.Action.None || !ReferenceEquals(node, Current)) return;
        LobbySession.Log?.Warning("[CoopSession] watchdog generation={Generation} phase={Phase} last={Last} action={Action}",
            Generation, state.Phase, state.LastReason, action);
        if (action == SessionWatchdog.Action.CancelJoin)
            LobbySession.NotifyClientConnectFailed();
        else if (action == SessionWatchdog.Action.LostHost)
            LobbySession.NotifyRemoteDisconnected(NetRole.Client);
        else if (action == SessionWatchdog.Action.DeadListener)
            LobbySession.StopNetworkFromMenu("watchdog_dead_listener");
    }
}
