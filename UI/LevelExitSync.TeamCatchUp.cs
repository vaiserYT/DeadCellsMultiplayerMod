using System.Diagnostics;
using dc.en;
using dc.en.inter;
using dc.pr;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;

/// <summary>
/// Brings a client who is in the wrong level back to the host.
/// </summary>
/// <remarks>
/// A run always begins in its first level, so a player who joined (or came back after a crash)
/// once the host had moved on stood there alone. Every exit waits for everybody, so nobody in
/// either level could leave again. Such a player is now taken to the host's level; the existing
/// join spawn then places them beside the host.
/// </remarks>
public partial class LevelExitSync
{
    /// <summary>Longer than any gap between two reports, shorter than a player's patience.</summary>
    private const double TeamCatchUpConfirmSeconds = 4.0;

    /// <summary>
    /// Once the two have been in one level together, a difference is usually a transition in
    /// progress (the host arrives first on a faster PC), so it must last much longer.
    /// </summary>
    private const double TeamCatchUpAfterSharedLevelSeconds = 25.0;

    private bool _sharedLevelWithHost;
    private long _apartFromHostSinceTicks;
    private string _apartFromHostLevelId = string.Empty;

    private void ResetTeamCatchUp()
    {
        _apartFromHostSinceTicks = 0;
        _apartFromHostLevelId = string.Empty;
    }

    /// <summary>The host's main level when it is fresh, steady knowledge and is not this one.</summary>
    private bool IsApartFromHost(Level level, NetNode net, out string hostLevelId)
    {
        hostLevelId = string.Empty;
        if (!_playerStates.TryGetValue(HostUserId, out var host) ||
            string.IsNullOrWhiteSpace(host.LevelId) ||
            Stopwatch.GetElapsedTime(host.LastTick).TotalSeconds > PeerLevelReportFreshSeconds)
        {
            return false;
        }

        var localLevelId = SafeRead(() => level.map?.id?.ToString() ?? string.Empty, string.Empty);
        if (localLevelId.Length == 0)
            return false;

        if (string.Equals(localLevelId, host.LevelId, StringComparison.Ordinal))
        {
            _sharedLevelWithHost = true;
            return false;
        }

        // Only a main level can be travelled to. A room inside one is left to the host to leave.
        if (!net.TryGetRemoteRoom(HostUserId, out var roomLevelId, out var branch) ||
            branch != 0 ||
            !string.Equals(roomLevelId, host.LevelId, StringComparison.Ordinal) ||
            SafeRead(() => level.isSubLevel, true))
        {
            return false;
        }

        hostLevelId = host.LevelId;
        return true;
    }

    private bool TryCatchUpWithTeam(Hero hero, Level? level, NetNode net)
    {
        if (net.IsHost || level == null || !IsApartFromHost(level, net, out var hostLevelId) ||
            !string.IsNullOrEmpty(_transitionDoorKey) ||
            ModEntry.IsLocalPlayerDowned() ||
            SafeRead(() => hero.life, 0) <= 0 ||
            IsCinematicRunning())
        {
            ResetTeamCatchUp();
            return false;
        }

        if (!string.Equals(_apartFromHostLevelId, hostLevelId, StringComparison.Ordinal))
        {
            _apartFromHostLevelId = hostLevelId;
            _apartFromHostSinceTicks = Stopwatch.GetTimestamp();
            return false;
        }

        var needed = _sharedLevelWithHost ? TeamCatchUpAfterSharedLevelSeconds : TeamCatchUpConfirmSeconds;
        if (Stopwatch.GetElapsedTime(_apartFromHostSinceTicks).TotalSeconds < needed)
            return false;

        // Any door will do, since its destination is replaced. Passages left by falling only have
        // the one the player arrived through.
        Exit? exit = null;
        foreach (var candidate in _exitTargetCandidates)
        {
            if (candidate is not Exit way || !IsTrackedExitTargetCandidate(level, way))
                continue;
            exit = way;
            if (!string.IsNullOrWhiteSpace(ResolveExitDestinationLevelId(way)))
                break;
        }

        ResetTeamCatchUp();
        if (exit == null)
            return false;

        _log.Information("[ExitSync] The host is in {HostLevel} and this player is not; travelling there", hostLevelId);
        MultiplayerUI.PushSystemMessage(Localize("Catching up with your team..."), 4.0, 1.0);
        try { net.RequestLevelSeed(hostLevelId); } catch { }
        try { net.RequestLevelGraph(hostLevelId); } catch { }

        exit.destLevel = hostLevelId.AsHaxeString();
        hero.cancelVelocities();
        hero.setPosCase(exit.cx, exit.cy, 0.5, 1.0);
        ModEntry.Instance?.ArmJoinSpawnBesideHost(hostLevelId);
        ApplyLocalTimerPause(false);
        TriggerExitTransition(exit, hero, null);
        return true;
    }
}
