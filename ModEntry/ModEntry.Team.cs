using Math = System.Math;
using dc;
using dc.en;
using dc.en.inter;
using dc.tool;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly Dictionary<int, dc.ui.Pointer> _pings = new();
    private readonly Dictionary<int, (TeamMessage Signal, long Until)> _armed = new();
    private long _pingAfter, _syncAfter;
    private nint _teamLevel;
    private NetNode? _teamNet;
    private string _teamRoom = "";
    private int _teamSeed;

    private static void TeamHint(string text) => MultiplayerUI.PushSystemMessage(text, 3, 1);

    private void ClearTeam(bool changingRoom = false)
    {
        if (!changingRoom)
        {
            EndFusion(null,false);
            ClearAltar();
            _altarLevel = 0;
            _invitation = null;
        }
        foreach (var pointer in _pings.Values)
            try { if (!pointer.destroyed) pointer.destroy(); } catch { }
        _pings.Clear();
        _armed.Clear();
        ClearDrops();
        _teamLevel = 0;
        _teamNet = null;
    }

    private TeamMessage TeamFrame(string op, Entity at, int to = 0, DropItemData? item = null) =>
        new(op, Guid.NewGuid(), _teamNet!.id, to, _teamRoom, _teamSeed, at.cx, at.cy, item);

    private void TickTeam(Hero hero, NetNode net)
    {
        if (!net.IsAlive || hero._level?.map is not { } map ||
            !TryGetLocalLevelContext(out var level, out var branch)) return;
        if (_teamLevel != hero._level.HashlinkPointer || _teamNet != net || _teamSeed != map.seed)
        {
            ClearTeam(changingRoom: _teamNet == net);
            _teamLevel = hero._level.HashlinkPointer;
            _teamNet = net;
            _teamRoom = PortableCore.InteractionState.ContextKey(level, branch);
            _teamSeed = map.seed;
        }
        var now = Environment.TickCount64;
        EnterFusionLevel(hero,net);
        bool active = !ChoosingBody && !MultiplayerModUI.LevelExit.LevelExitSync.TransitionInProgress &&
            !GameHasAnyCinematic(hero._level.game);
        if (net.ReadTeam(out var frames))
        {
            try
            {
                foreach (var m in frames)
                {
                    if (m.Room != _teamRoom || m.Seed != _teamSeed || m.From == net.id ||
                        (m.To != 0 && m.To != net.id) || m.X >= map.wid || m.Y >= map.hei) continue;
                    if (m.Fusion != null) ReceiveFusion(hero,net,m,now,active);
                    else if (m.Op == "ping") ShowTeamPing(m);
                    else if (m.Op == "sync")
                    {
                        if (active && !_localFakeDead && !IsRemotePlayerDowned(m.From))
                        {
                            _armed[m.From] = (m, now + 5000);
                            ShowTeamPing(m);
                            TryJointSwitch(hero, net, now);
                        }
                    }
                    else ReceiveDrop(hero, net, m, now, active && !_localFakeDead);
                }
            }
            finally { NetNode.ReleaseConsumedList(frames); }
        }
        TickDrops(hero, net, now);
        TickFusion(hero,net,now,active);
        if (!active || !net.HasRemote) return;

        var key = dc.hxd.Key.Class;
        Entity? actor = _localFakeDead ? _localDeadCine?.Head : hero;
        if (actor == null || hero.controller?.parent?.isLocked != false) return;
        if (now >= _pingAfter && key.isPressed(113))
        {
            _pingAfter = now + 900;
            var target = PingTarget(actor);
            var msg = TeamFrame("ping", target);
            net.SendTeam(msg);
            ShowTeamPing(msg, target);
        }
        if (_localFakeDead || hero.controller.manualLock) return;
        if (!NearAltar(hero) && now >= _syncAfter && key.isPressed(114))
        {
            _syncAfter = now + 500;
            var nearby = InteractionSync.TeamMechanism(hero._level, hero.cx, hero.cy, 3);
            if (nearby == null) TeamHint(Localize("Stand by a plate or switch."));
            else
            {
                var msg = TeamFrame("sync", nearby);
                _armed[net.id] = (msg, now + 5000);
                net.SendTeam(msg);
                if (!TryJointSwitch(hero, net, now))
                    TeamHint(Localize("Ready for 5 seconds. Waiting for your teammate."));
            }
        }
    }

    private static Entity PingTarget(Entity actor)
    {
        var level = actor._level;
        return (Entity?)Tools.LevelEntityScan.OfType<ItemDrop>(level)
            .Where(d => !d.destroyed && Math.Abs(d.cx - actor.cx) <= 2 && Math.Abs(d.cy - actor.cy) <= 2)
            .MinBy(d => Math.Abs(d.cx - actor.cx)) ??
            InteractionSync.TeamMechanism(level, actor.cx, actor.cy, 2) ??
            (Entity?)Tools.LevelEntityScan.OfType<Exit>(level).Find(d => !d.destroyed &&
                Math.Abs(d.cx - actor.cx) <= 3 && Math.Abs(d.cy - actor.cy) <= 2) ?? actor;
    }

    private void ShowTeamPing(TeamMessage m, Entity? target = null)
    {
        var level = me._level;
        if (target == null)
        {
            target = InteractionSync.TeamMechanism(level, m.X, m.Y, 0);
            target ??= Tools.LevelEntityScan.OfType<ItemDrop>(level).Find(d => !d.destroyed && d.cx == m.X && d.cy == m.Y);
            target ??= Tools.LevelEntityScan.OfType<Exit>(level).Find(d => !d.destroyed && d.cx == m.X && d.cy == m.Y);
            if (target == null && TryGetClientIndex(_teamNet!.id, m.From, out var i)) target = clients[i];
        }
        if (target == null || target.destroyed || target._level?.HashlinkPointer != _teamLevel) return;
        if (_pings.Remove(m.From, out var old) && !old.destroyed) old.destroy();
        int color = m.Op == "sync" ? 0xFFBE42 : 0x54EAD7;
        _pings[m.From] = new dc.ui.Pointer(target, "!".AsHaxeString(), 5, color)
            { forceOnIt = true, killOnReach = false, closeDistCase = 0 };
        level.fx.headDotsExplosion((m.X + .5) * 24, m.Y * 24, color);
        if (m.From != _teamNet!.id)
            TeamHint(FormatLocalized(m.Op == "sync" ? "{0} is ready at a switch." : "{0} marked a location.",
                ResolveRemotePlayerDisplayName(_teamNet, m.From)));
    }

    private bool TryJointSwitch(Hero hero, NetNode net, long now)
    {
        if (!_armed.TryGetValue(net.id, out var own) || own.Until < now ||
            Math.Abs(own.Signal.X - hero.cx) > 3 || Math.Abs(own.Signal.Y - hero.cy) > 3) return false;
        foreach (var (id, other) in _armed)
        {
            if (id == net.id || other.Until < now || IsRemotePlayerDowned(id) ||
                !NearPlayer(net, id, other.Signal.X, other.Signal.Y, 5)) continue;
            // A local press is also replicated by InteractionSync. Only one
            // player fires a shared plate, otherwise multi-use plates pulse twice.
            bool shared = other.Signal.X == own.Signal.X && other.Signal.Y == own.Signal.Y;
            if ((!shared || net.id < id) &&
                !InteractionSync.UseTeamMechanism(hero, own.Signal.X, own.Signal.Y)) return false;
            _armed.Clear();
            TeamHint(Localize("Activated together!"));
            return true;
        }
        return false;
    }

    private static bool NearPlayer(NetNode net, int id, int x, int y, int cells)
    {
        if (!net.TryGetRemotePosition(id, out var rx, out var ry, out var room) ||
            !TryGetLocalLevelContext(out var levelId, out var branch) || room != levelId) return false;
        if (net.TryGetRemoteRoom(id, out _, out var remote) && branch != remote) return false;
        double dx = rx / 24 - x - .5, dy = ry / 24 - y - 1;
        return dx * dx + dy * dy <= cells * cells;
    }
}
