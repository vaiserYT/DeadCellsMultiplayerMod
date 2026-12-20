using dc.en;
using dc.en.inter;
using dc.tool;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private static DropItemData SnapshotGear(InventItem gear)
    {
        if (gear.hasTag("DualWeaponOffhand".AsHaxeString()) && gear.pairedItem != null)
            gear = gear.pairedItem;
        static string[] Ids(dc.hl.types.ArrayObj? a) => a == null ? [] :
            Enumerable.Range(0, a.length).Select(i => ((object?)a.getDyn(i))?.ToString() ?? "").ToArray();
        return new(gear.getItemKind().ToString(), gear.kind is InventItemKind.Active,
            gear.getRawItemLevel(), gear.ammo, Ids(gear.affixes), Ids(gear.inactiveAffixes));
    }

    private HashSet<string>? _weaponIds, _skillIds, _affixIds;

    private bool Supported(DropItemData item)
    {
        if (!item.Valid) return false;
        // Repeated altar offers must not rescan the game's CDB on each heartbeat.
        var items = item.Skill
            ? _skillIds ??= EquipmentCatalog.SkillList().ToHashSet(StringComparer.Ordinal)
            : _weaponIds ??= EquipmentCatalog.Catalog().ToHashSet(StringComparer.Ordinal);
        _affixIds ??= EquipmentCatalog.Affixes().ToHashSet(StringComparer.Ordinal);
        return items.Contains(item.Id) && item.Affixes.All(_affixIds.Contains) && item.Inactive.All(_affixIds.Contains);
    }

    private sealed class SharedDrop(ItemDrop entity, TeamMessage frame)
    {
        internal readonly ItemDrop Entity = entity;
        internal readonly TeamMessage Frame = frame;
        internal int Holder;
        internal long RequestedUntil;
        internal bool LongPress;
        internal bool Picking;
        internal bool Removed => Entity.destroyed || Entity.life <= 0;
    }

    private readonly Dictionary<Guid, SharedDrop> _drops = new();
    private readonly Dictionary<nint, SharedDrop> _byEntity = new();
    private readonly Dictionary<nint, long> _releasedItems = new();
    private readonly HashSet<nint> _initializingDrops = new();
    private readonly HashSet<nint> _borrowedDrops = new();
    private readonly List<SharedDrop> _expiredDrops = new();
    private SharedDrop? _activatingDrop;

    private void ClearDrops()
    {
        _weaponIds = _skillIds = _affixIds = null;
        _drops.Clear();
        _byEntity.Clear();
        _releasedItems.Clear();
        _initializingDrops.Clear();
        _borrowedDrops.Clear();
        _expiredDrops.Clear();
        _activatingDrop = null;
    }

    private void RegisterSharedDrops()
    {
        // Native swapping and backpack removal both return the unequipped
        // item here. initItem may clone it, so match the input before cloning.
        Hook_Hero.dropAndUpdateItem += (orig, hero, gear) =>
        {
            var item = orig(hero, gear);
            if (item != null && _teamNet is { IsAlive: true, HasRemote: true } &&
                hero.HashlinkPointer == me?.HashlinkPointer && hero._level?.HashlinkPointer == _teamLevel &&
                item.kind is InventItemKind.Weapon or InventItemKind.Active)
                _releasedItems[item.HashlinkPointer] = FusionBody(hero) ? -1 : Environment.TickCount64 + 2000;
            return item;
        };
        Hook_ItemDrop.initItem += (orig, drop, item) =>
        {
            if (item != null && _releasedItems.Remove(item.HashlinkPointer, out long until))
            {
                if (until == -1) _borrowedDrops.Add(drop.HashlinkPointer);
                else if (Environment.TickCount64 < until) _initializingDrops.Add(drop.HashlinkPointer);
            }
            return orig(drop, item);
        };
        Hook_ItemDrop.init += (orig, drop) =>
        {
            orig(drop);
            if (_borrowedDrops.Remove(drop.HashlinkPointer))
            {
                if (!drop.destroyed) drop.destroy();
                return;
            }
            if (!_initializingDrops.Remove(drop.HashlinkPointer)) return;
            try
            {
                if (drop.destroyed || drop._level?.HashlinkPointer != _teamLevel ||
                    _teamNet is not { IsAlive: true, HasRemote: true } net || drop.item == null) return;
                var info = SnapshotGear(drop.item);
                if (!Supported(info)) return;
                var frame = TeamFrame("drop", drop, item: info);
                TrackDrop(drop, frame);
                net.SendTeam(frame);
            }
            catch (Exception ex) { Tools.HookGuard.Report("Share native drop", ex); }
        };
        Hook_ItemDrop.onActivate += (orig, drop, hero, lp) =>
        {
            if (FusionBody(hero) && drop.item?.kind is InventItemKind.Active or InventItemKind.Weapon)
            {
                TeamHint("Split before swapping gear.");
                return;
            }
            if (!_byEntity.TryGetValue(drop.HashlinkPointer, out var d) || _teamNet is not { IsAlive: true } net)
            {
                orig(drop, hero, lp);
                return;
            }
            if (d.Removed || hero.HashlinkPointer != me?.HashlinkPointer || _localFakeDead) return;
            if (_activatingDrop != d)
            {
                if (d.Holder != 0 || d.RequestedUntil > Environment.TickCount64) return;
                if (d.Frame.From != net.id)
                {
                    d.LongPress = lp;
                    d.RequestedUntil = Environment.TickCount64 + 2500;
                    DropSignal(net, d, "claim", d.Frame.From);
                    return;
                }
                d.Holder = net.id;
            }
            // Native onActivate handles tap, long press and recycling. A swap
            // dialog completes later via onAfterPickItem, including cancellation.
            try { orig(drop, hero, lp); }
            finally { if (!d.Picking || d.Removed) FinishActivation(net, d); }
        };
        Hook_Hero.pickItem += (orig, hero, from, item, done) =>
        {
            if (from != null && _byEntity.TryGetValue(from.HashlinkPointer, out var d))
                d.Picking = true;
            orig(hero, from, item, done);
        };
        Hook_Hero.onAfterPickItem += (orig, hero, item) =>
        {
            orig(hero, item);
            if (_teamNet == null || _drops.Count == 0 || item == null) return;
            foreach (var d in _drops.Values)
            {
                if (!d.Picking || d.Holder != _teamNet.id || d.Entity.item?.HashlinkPointer != item.HashlinkPointer) continue;
                d.Picking = false;
                FinishActivation(_teamNet, d);
                break;
            }
        };
    }

    private void TrackDrop(ItemDrop drop, TeamMessage frame)
    {
        var d = new SharedDrop(drop, frame);
        _drops.Add(frame.Token, d);
        _byEntity.Add(drop.HashlinkPointer, d);
    }

    private static void DropSignal(NetNode net, SharedDrop d, string op, int to) =>
        net.SendTeam(d.Frame with { Op = op, To = to, From = net.id, Item = null });

    private void ForgetDrop(SharedDrop d)
    {
        _drops.Remove(d.Frame.Token);
        _byEntity.Remove(d.Entity.HashlinkPointer);
    }

    private void FinishActivation(NetNode net, SharedDrop d)
    {
        if (d.Holder != net.id) return;
        d.Holder = 0;
        bool taken = d.Removed;
        if (d.Frame.From != net.id)
            DropSignal(net, d, taken ? "taken" : "release", d.Frame.From);
        else if (taken) DropSignal(net, d, "gone", 0);
        if (taken) ForgetDrop(d);
    }

    private void ReceiveDrop(Hero hero, NetNode net, TeamMessage m, long now, bool active)
    {
        if (m.Op == "drop")
        {
            if (_drops.Count >= 128 || _drops.ContainsKey(m.Token) || m.Item is not { } info ||
                !NearPlayer(net, m.From, m.X, m.Y, 10) || !Supported(info)) return;
            var item = CreateSharedItem(info);
            bool armory = false;
            var drop = new ItemDrop(hero._level, m.X, m.Y, item, false, ref armory);
            drop.init();
            TrackDrop(drop, m);
            return;
        }
        ReceiveDropSignal(hero, net, m, now, active);
    }

    private static InventItem CreateSharedItem(DropItemData info)
    {
        var id = info.Id.AsHaxeString();
        var item = new InventItem(info.Skill ? new InventItemKind.Active(id) : new InventItemKind.Weapon(id));
        item.setItemLevel(info.Level);
        item.clearAffixes();
        foreach (var affix in info.Affixes)
        {
            bool force = true;
            item.addAffix(affix.AsHaxeString(), ref force);
        }
        foreach (var affix in info.Inactive) item.addInactiveAffix(affix.AsHaxeString());
        item.ammo = info.Ammo;
        return item;
    }

    private void ReceiveDropSignal(Hero hero, NetNode net, TeamMessage m, long now, bool active)
    {
        if (!_drops.TryGetValue(m.Token, out var d) || d.Removed) return;

        // The process that saw the original drop grants exactly one player
        // access until the native inventory selection completes.
        if (d.Frame.From == net.id)
        {
            if (m.Op == "claim")
            {
                if (d.Holder != 0 || IsRemotePlayerDowned(m.From) ||
                    !NearPlayer(net, m.From, d.Entity.cx, d.Entity.cy, 6))
                    DropSignal(net, d, "deny", m.From);
                else
                {
                    d.Holder = m.From;
                    DropSignal(net, d, "grant", m.From);
                }
            }
            else if (d.Holder == m.From)
            {
                if (m.Op == "release") d.Holder = 0;
                if (m.Op == "taken")
                {
                    ForgetDrop(d);
                    d.Entity.destroy();
                    DropSignal(net, d, "gone", 0);
                }
            }
            return;
        }
        if (m.From != d.Frame.From) return;
        if (m.Op == "gone")
        {
            ForgetDrop(d);
            d.Entity.destroy();
        }
        else if (m.Op == "deny") d.RequestedUntil = 0;
        else if (m.Op == "grant" && d.Holder == 0)
        {
            bool valid = active && now <= d.RequestedUntil &&
                Math.Abs(hero.cx - d.Entity.cx) <= 3 && Math.Abs(hero.cy - d.Entity.cy) <= 3 &&
                hero.controller?.parent?.isLocked == false && !hero.controller.manualLock &&
                d.Entity.canBeActivated(hero);
            d.RequestedUntil = 0;
            if (!valid) { DropSignal(net, d, "release", m.From); return; }
            d.Holder = net.id;
            _activatingDrop = d;
            try { d.Entity.onActivate(hero, d.LongPress); }
            finally { _activatingDrop = null; }
        }
    }

    private void TickDrops(Hero hero, NetNode net, long now)
    {
        if (_releasedItems.Count > 0)
            foreach (var key in _releasedItems.Keys)
                if (_releasedItems[key] < now) _releasedItems.Remove(key);
        if (_drops.Count == 0) return;
        _expiredDrops.Clear();
        foreach (var d in _drops.Values)
        {
            if (d.Removed || (d.Frame.From != net.id && !net.TryGetRemoteReady(d.Frame.From, out _)))
                _expiredDrops.Add(d);
            else if (d.Holder != 0 && d.Holder != net.id && !net.TryGetRemoteReady(d.Holder, out _))
                d.Holder = 0;
        }
        foreach (var d in _expiredDrops)
        {
            if (d.Frame.From == net.id) DropSignal(net, d, "gone", 0);
            else if (d.Removed && d.Holder == net.id) DropSignal(net, d, "taken", d.Frame.From);
            ForgetDrop(d);
            if (!d.Removed) d.Entity.destroy();
        }
        _expiredDrops.Clear();
    }
}
