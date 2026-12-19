using dc.en;
using dc.en.inter;
using dc.tool;
using DeadCellsMultiplayerMod.Tools;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed class Bond(Guid token, int peer, bool proposer, DropItemData?[] mine)
    {
        internal readonly Guid Token = token;
        internal readonly int Peer = peer;
        internal readonly bool Proposer = proposer;
        internal readonly DropItemData?[] Mine = mine;
        internal DropItemData?[]? Pool;
        internal FusionPlan? Plan;
        internal bool Ready, PartnerReady, Armed, Active, Pooled;
        internal bool Driving => Proposer != Plan!.Swap;
        internal int Row, Buttons, TxButtons, PartnerHp, PartnerMax, PartnerColor;
        internal long Received = Environment.TickCount64, Sent, InputTime;
        internal nint Level;
        internal Hero? Body;
        internal Inventory? Personal;
        internal int OwnMax, Combined;
        internal bool WasVisible, WasLocked, Targetable;
    }

    private Bond? _bond;
    private dc.Entity? _altar;
    private nint _altarLevel;
    private bool _inPassage;
    private bool _wasNear;
    private long _inviteAt;
    private TeamMessage? _invitation;
#if DCMM_BETA
    internal object TestFusion(string command)
    {
        if (me == null || _teamNet == null) return "ERR not ready";
        if (command.Length > 6) AltarAction(me,_teamNet,command[7..]);
        var b = _bond;
        return new { _inPassage, altar = _altar == null ? null : new {_altar.cx,_altar.cy},
            me.cx, me.cy, me.life, me.maxLife, near=NearAltar(me), invited=_invitation != null,
            armed=b?.Armed, active=b?.Active, plan=b?.Plan, role=b?.Plan==null?"-":b.Driving?"move":"attack",
            input=b?.Buttons, sent=b?.TxButtons, bindings=Enumerable.Range(0,14).Select(i=>
                LobbySession.GetBinding(me.controller.parent.get_bindings().primary,i)).ToArray(),
            kit=FusionGear(me).Select(g=>g?.Id).ToArray() };
    }
#endif
    private bool NearAltar(Hero hero) => _altar is { destroyed: false } altar &&
        Math.Abs(hero.cx - altar.cx) <= 4 && Math.Abs(hero.cy - altar.cy) <= 3;

    private DropItemData?[] FusionGear(Hero hero)
    {
        var inv = hero.inventory;
        var gear = new DropItemData?[4];
        for (int i = 0; i < 4; i++)
        {
            var it = i < 2 ? inv.getEquippedWeaponOn(i) : inv.getActiveOn(i - 2);
            // A linked set cannot safely be split into two independently owned items.
            if (it != null && it.pairedItem == null)
            {
                var data = SnapshotGear(it);
                if (Supported(data)) gear[i] = data;
            }
        }
        return gear;
    }

    private static bool SameGear(DropItemData?[] left, DropItemData?[] right)
    {
        for (int i = 0; i < 4; i++)
            if (left[i] is { } a ? right[i] is not { } b || !a.SameAs(b) : right[i] != null) return false;
        return true;
    }

    private void SendFusion(NetNode net, Hero hero, string op, FusionPacket data)
    {
        var b = _bond!;
        var frame = TeamFrame(op, hero, b.Peer) with { Token = b.Token, Fusion = data };
        net.SendTeam(frame);
        b.Sent = Environment.TickCount64;
    }

    private void OpenAltar(Hero hero, NetNode net)
    {
        if (!NearAltar(hero) || !net.HasRemote || _localFakeDead || _bond != null) return;
        int peer = _invitation?.From ?? clientIds.Where(id => id > 0 && id != net.id &&
            !IsRemotePlayerDowned(id) && NearPlayer(net, id, _altar!.cx, _altar.cy, 7)).Order().FirstOrDefault();
        if (peer == 0) { TeamHint("Both players must stand at the altar."); return; }
        var mine = FusionGear(hero);
        if (_invitation is { } offer)
        {
            _bond = new Bond(offer.Token, peer, false, mine) { Pool = [.. offer.Fusion!.Gear!, .. mine] };
            _invitation = null;
            SendFusion(net, hero, "accept", new(mine));
        }
        else
        {
            _bond = new Bond(Guid.NewGuid(), peer, true, mine);
            SendFusion(net, hero, "offer", new(mine));
        }
        DrawFusionPanel(hero);
    }

    private void ReceiveFusion(Hero hero, NetNode net, TeamMessage m, long now, bool active)
    {
        var data = m.Fusion!;
        var b = _bond;
        if (m.Op is "offer" or "accept")
        {
            if (!active || _localFakeDead || !NearAltar(hero) || IsRemotePlayerDowned(m.From) ||
                !NearPlayer(net, m.From, _altar!.cx, _altar.cy, 7) ||
                data.Gear!.Any(g => g != null && !Supported(g))) return;
            if (m.Op == "offer")
            {
                if (b == null)
                {
                    if (_invitation?.Token != m.Token) TeamHint("Fusion invitation · Use the altar to join.");
                    _invitation = m;
                    _inviteAt = now;
                }
                else if (b.Proposer && b.Pool == null && b.Peer == m.From && m.From < net.id)
                {
                    // Simultaneous use: both seats agree on the lower ID's proposal.
                    _bond = null;
                    _invitation = m;
                    OpenAltar(hero, net);
                }
            }
            else if (b is { Proposer: true, Pool: null } && b.Token == m.Token && b.Peer == m.From)
            {
                b.Pool = [.. b.Mine, .. data.Gear!];
                b.Plan = FusionPlan.Default(b.Pool);
                if (!b.Plan.Valid) { EndFusion("Equip a single-slot weapon first."); return; }
                SendFusion(net, hero, "build", new(Plan: b.Plan));
                b.Received = now;
                DrawFusionPanel(hero);
            }
            return;
        }
        if (m.Op == "split" && _invitation?.Token == m.Token && _invitation.From == m.From) _invitation = null;
        if (b == null || b.Token != m.Token || b.Peer != m.From) return;
        if (m.Op == "split") { EndFusion("Fusion ended.", false); return; }
        if (m.Op == "perish" && b.Active && !b.Driving)
        {
            EndFusion(null, false);
            EnterLocalFakeDeath(hero, net);
            return;
        }
        if (m.Op == "build" && b.Pool != null && !b.Active && data.Plan!.Available(b.Pool))
        {
            if (b.Proposer && b.Plan?.Same(data.Plan) != true) return;
            bool changed = !data.Plan.Same(b.Plan);
            if (changed) { b.Plan = data.Plan; b.Ready = false; }
            b.Received = now;
            if (!changed && b.PartnerReady == data.Ready) return;
            b.PartnerReady = data.Ready;
            UpdateConsent(hero, net);
        }
        if (m.Op == "bond" && b.Armed && !_inPassage)
        {
            b.Received = now;
            if (data.Ready && b.Driving) return;
            if (!data.Ready || !b.Active)
            {
                b.Pooled = data.Ready;
                b.PartnerHp = data.Hp;
                b.PartnerMax = data.Max;
            }
            if (b.Active && !b.Driving && data.Ready)
            {
                b.Combined = hero.maxLife = data.Max;
                hero.life = data.Hp;
                hero.updateLifeBar();
            }
            b.PartnerColor = data.Color;
            b.Buttons = data.Buttons;
            b.InputTime = now;
        }
    }

    private void UpdateConsent(Hero hero, NetNode net)
    {
        var b = _bond!;
        b.Armed = b.Ready && b.PartnerReady;
        if (b.Armed)
        {
            SendFusion(net, hero, "build", new(Plan: b.Plan, Ready: true));
            TeamHint("Fusion ready · Leave together. Use the altar again to cancel.");
        }
        DrawFusionPanel(hero);
    }

    private void AltarAction(Hero hero, NetNode net, string action)
    {
        var b = _bond;
        if (action == "cancel") { EndFusion("Fusion cancelled."); return; }
        if (b == null) { if (action == "open") OpenAltar(hero, net); return; }
        if (action == "open" && (b.Armed || b.Active || b.Plan == null)) { EndFusion("Fusion ended."); return; }
        if (b.Plan == null || b.Armed || b.Active || !NearAltar(hero)) return;
        switch (action)
        {
            case "next": b.Row = (b.Row + 1) % 5; break;
            case "prev": b.Row = (b.Row + 4) % 5; break;
            case "left":
            case "right":
                if (!b.Proposer || b.Ready) return;
                b.Plan = b.Plan.Cycle(b.Row, action == "left" ? -1 : 1, b.Pool!);
                b.PartnerReady = false;
                break;
            case "confirm":
            case "open":
                b.Ready = !b.Ready;
                break;
        }
        SendFusion(net, hero, "build", new(Plan: b.Plan, Ready: b.Ready));
        UpdateConsent(hero, net);
    }

    private void EnterFusionLevel(Hero hero, NetNode net)
    {
        if (_altarLevel == hero._level.HashlinkPointer) return;
        ClearAltar();
        _altarLevel = hero._level.HashlinkPointer;
        _inPassage = hero._level.map.id?.ToString()?.StartsWith("T_", StringComparison.Ordinal) == true;
        _invitation = null;
        _wasNear = false;
        if (_bond is { } b)
        {
            if (!b.Armed || b.Active || _inPassage) EndFusion(null, false);
            else { b.Received = Environment.TickCount64; b.Sent = 0; }
        }
        if (!_inPassage) return;
        _altar = LevelEntityScan.OfType<Examinable>(hero._level).Find(e => !e.destroyed &&
            e.loreMan is dc.level.lore.PerkShop && e.customId?.ToString() == "pile");
        _altar ??= LevelEntityScan.OfType<Exit>(hero._level).Where(e => !e.destroyed).MaxBy(e => e.cx);
        if (_altar != null) DrawAltar();
    }

    private void TickFusion(Hero hero, NetNode net, long now, bool active)
    {
        if (_invitation != null && (now - _inviteAt > 2400 || !NearAltar(hero))) _invitation = null;
        bool near = _inPassage && NearAltar(hero);
        if (near && !_wasNear && !_localFakeDead)
            TeamHint("Fusion altar · Up + Interact or Cooperate");
        _wasNear = near;
        if (_bond is { } b)
        {
            if (_localFakeDead || !net.HasRemote || !net.TryGetRemoteReady(b.Peer, out _) ||
                now - b.Received > (b.Active ? 4000 : b.Armed ? 60000 : 15000))
            { EndFusion("Fusion expired."); return; }
            if (b.Armed && !_inPassage)
            {
                TickBond(hero, net, b, now, active);
                return;
            }
            if (!b.Armed && !near) { EndFusion(null); return; }
            if (now - b.Sent >= 700)
            {
                if (!SameGear(b.Mine, FusionGear(hero))) { EndFusion("Equipment changed. Choose a new build."); return; }
                if (b.Plan != null) SendFusion(net, hero, "build", new(Plan: b.Plan, Ready: b.Ready));
                else SendFusion(net, hero, b.Proposer ? "offer" : "accept", new(b.Mine));
            }
        }
        if (!near || !active || _localFakeDead || hero._level.game.wasModalPause) return;
        if (dc.hxd.Key.Class.isPressed(114) || (ReadAction(hero, 10, false) && ReadAction(hero, 6, true)))
            AltarAction(hero, net, "open");
        else if (_bond is { Armed: false })
        {
            if (ReadAction(hero, 16, true)) AltarAction(hero, net, "cancel");
            else if (ReadAction(hero, 14, true) || ReadAction(hero, 6, true)) AltarAction(hero, net, "confirm");
            else if (ReadAction(hero, 10, true)) AltarAction(hero, net, "prev");
            else if (ReadAction(hero, 12, true)) AltarAction(hero, net, "next");
            else if (ReadAction(hero, 11, true)) AltarAction(hero, net, "left");
            else if (ReadAction(hero, 13, true)) AltarAction(hero, net, "right");
        }
    }
}
