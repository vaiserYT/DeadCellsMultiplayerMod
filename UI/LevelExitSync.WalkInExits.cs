using System.Diagnostics;
using dc;
using dc.en;
using dc.en.inter;
using dc.pr;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;

/// <summary>
/// Level changes that are walked or fallen into rather than opened with the interact key. They
/// never pass through the exit rendezvous, so they need their own ordering rule: the host first.
/// </summary>
/// <remarks>
/// A client cannot build a level on its own - its generator waits for the layout the host produces.
/// A client that went first started loading a level the host had not generated and was dropped from
/// the session when the wait timed out.
///
/// These volumes fire from trigger(), which the game calls for every member of the hero's team.
/// Their canBeActivated is a constant false that nothing asks, so a rule placed there does nothing.
/// Teammates' avatars are team members too: without the check on who touched it, one player walking
/// in started the level change in everybody's game.
/// </remarks>
public partial class LevelExitSync
{
    private const double CellPx = 24.0;

    private static long s_nextWalkInExitHintTicks;

    private static void InstallWalkInExitHooks()
    {
        Hook_FallToLevelTrigger.trigger += (orig, self, by) =>
        {
            if (MayTriggerWalkInExit(by)) orig(self, by);
        };
        Hook_ExitToQueenTrigger.trigger += (orig, self, by) =>
        {
            if (MayTriggerWalkInExit(by)) orig(self, by);
        };
        Hook_ExitToDookuTrigger.trigger += (orig, self, by) =>
        {
            if (MayTriggerWalkInExit(by)) orig(self, by);
        };
        Hook_ExitToDeathTrigger.trigger += (orig, self, by) =>
        {
            if (MayTriggerWalkInExit(by)) orig(self, by);
        };

        // These two are real interactions.
        Hook_ExitToRichterCastle.canBeActivated += (orig, self, by) => MayLeaveBeforeHost() && orig(self, by);
        Hook_TopLighthouseGetAway.canBeActivatedByHomunculus += (orig, self, by) => MayLeaveBeforeHost() && orig(self, by);
    }

    // Native triggers iterate the hero team. The free head isn't always a
    // member. Test the same trigger rectangles, once cached for this map.
    private nint _walkLevel;
    private readonly List<(Entity Trigger, double X, double Y, double W, double H)> _walkTargets = new();
    private bool _issuingHeadExit;
    private static void CheckHeadWalkIn(Hero hero, Level level)
    {
        if (s_instance is not { } sync || !ModEntry.IsLocalPlayerDowned() ||
            ModEntry.FreeHeadAtExit is not { } head || TransitionInProgress) return;
        if (sync._walkLevel != level.HashlinkPointer)
        {
            sync._walkTargets.Clear();
            sync._walkLevel = level.HashlinkPointer;
            foreach (var e in Tools.LevelEntityScan.OfType<Interactive>(level))
            {
                var r = e switch
                {
                    FallToLevelTrigger a => a.r,
                    ExitToQueenTrigger b => b.r,
                    ExitToDeathTrigger c => c.r,
                    ExitToDookuTrigger d => d.r,
                    _ => null
                };
                if (r != null) sync._walkTargets.Add((e, r.x, r.y, r.w, r.h));
            }
        }
        double x = (head.cx + head.xr) * CellPx, y = (head.cy + head.yr) * CellPx - head.hei * .5;
        foreach (var (trigger, left, top, w, h) in sync._walkTargets)
        {
            if (trigger.destroyed || x <= left || x >= left + w || y <= top || y >= top + h ||
                trigger._level.HashlinkPointer != level.HashlinkPointer) continue;
            if (level.game.hasCinematic() || !MayLeaveBeforeHost())
            {
                head.cancelVelocities();
                head.dy = 0;
                return;
            }
            sync._issuingHeadExit = true;
            try
            {
                ModEntry.PrepareDownedExit(head, walkIn: true);
                switch (trigger)
                {
                    case FallToLevelTrigger a: a.trigger(hero); break;
                    case ExitToQueenTrigger b: b.trigger(hero); break;
                    case ExitToDeathTrigger c: c.trigger(hero); break;
                    case ExitToDookuTrigger d: d.trigger(hero); break;
                }
            }
            finally { sync._issuingHeadExit = false; }
            break;
        }
    }

    private static bool MayTriggerWalkInExit(Entity? by)
    {
        if (ModEntry.TeamRestartInProgress) return false;
        try
        {
            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive)
                return true;

            if (ModEntry.IsLocalPlayerDowned()) return s_instance?._issuingHeadExit == true;
            if (by is Ghost.GhostBase.GhostKing)
                return false;
            if (MayLeaveBeforeHost())
                return true;

            var hero = ModEntry.me;
            if (hero != null && ReferenceEquals(by, hero))
                ReturnFromWalkInExit(hero, net);
            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>True for the host, and for a client once the host is really in another level.</summary>
    private static bool MayLeaveBeforeHost()
    {
        try
        {
            var net = LobbySession.NetRef;
            if (net == null || !net.IsAlive || net.IsHost || net.id <= 0)
                return true;

            // A shop or challenge room has a level id of its own, but the host comes back from it.
            var hostInSideRoom = net.TryGetRemoteRoom(HostUserId, out _, out var branch) && branch != 0;
            if (s_hostLeftThisLevel && !hostInSideRoom)
                return true;

            var now = Stopwatch.GetTimestamp();
            if (now >= s_nextWalkInExitHintTicks)
            {
                s_nextWalkInExitHintTicks = now + Stopwatch.Frequency * 4L;
                MultiplayerUI.PushSystemMessage(Localize("The host has to lead the way through here."), 4.0, 1.0);
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// There is no floor under most of these volumes, so refusing alone would leave the player
    /// falling. They go back to the host, or to the door they came in by.
    /// </summary>
    private static void ReturnFromWalkInExit(Hero hero, NetNode net)
    {
        var level = hero._level;
        var levelId = level?.map?.id?.ToString() ?? string.Empty;
        int cx, cy;
        if (net.TryGetRemotePosition(HostUserId, out var x, out var y, out var hostLevelId) &&
            string.Equals(hostLevelId, levelId, StringComparison.Ordinal))
        {
            cx = (int)(x / CellPx);
            cy = (int)((y - 1.0) / CellPx);
        }
        else
        {
            var door = level == null ? null : Tools.LevelEntityScan.OfType<Exit>(level).FirstOrDefault();
            if (door == null)
                return;
            cx = door.cx;
            cy = door.cy;
        }

        hero.cancelVelocities();
        hero.setPosCase(cx, cy, 0.5, 1.0);
    }
}
