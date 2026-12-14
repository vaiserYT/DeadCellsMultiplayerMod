using System.Diagnostics;
using dc.tool;
using dc.tool.weap;
using DeadCellsMultiplayerMod.Ghost;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private const double LocalAttackRepeatBlockSeconds = 0.06;
    private const double LocalInterruptRepeatBlockSeconds = 0.06;
    private const double LocalShieldPulseSeconds = 0.08;
    private long _lastLocalAttackSendTicks;
    private string _lastLocalAttackKey = string.Empty;
    private long _lastLocalInterruptSendTicks;
    private string _lastLocalInterruptKey = string.Empty;
    private long _lastLocalShieldPulseTicks;
    private readonly HashSet<string> _visualOnlyLocalWeaponNotices = new(StringComparer.OrdinalIgnoreCase);

    internal InventItem NotifyInventoryAddFromKingWeaponHooks(Hook_Inventory.orig_add orig, Inventory self, InventItem i)
    {

        var result = orig(self, i);

        if(_netRole != NetRole.None)
            SendEquippedWeaponsSafely(self);

        return result;
    }

    /// <summary>
    /// Tells the teammate what is equipped after a vanilla inventory change.
    /// </summary>
    /// <remarks>
    /// These hooks sit inside Inventory.add/equip/swapWeapons/replace, i.e. inside the game's own
    /// pick-up and equip code. Reading an unusual item for the network (one with no weapon kind,
    /// a DLC item whose fields differ) could throw from here straight back into that vanilla call
    /// and close the game the moment a particular weapon was picked up or swapped in.
    /// </remarks>
    private void SendEquippedWeaponsSafely(Inventory self)
    {
        try
        {
            if(!KingWeaponSupport.IsInKingContext && IsLocalInventory(self))
                SendEquippedWeapons(self);
        }
        catch(Exception ex)
        {
            DeadCellsMultiplayerMod.Tools.HookGuard.Report("Inventory.SendEquippedWeapons", ex);
        }
    }

    internal bool NotifyInventoryEquipFromKingWeaponHooks(Hook_Inventory.orig_equip orig, Inventory self, InventItem i)
    {
        var result = orig(self, i);
        SendEquippedWeaponsSafely(self);
        return result;
    }

    internal void NotifyInventorySwapWeaponsFromKingWeaponHooks(Hook_Inventory.orig_swapWeapons orig, Inventory self)
    {
        orig(self);
        SendEquippedWeaponsSafely(self);
    }

    internal void NotifyInventoryReplaceFromKingWeaponHooks(Hook_Inventory.orig_replace orig, Inventory self, InventItem by, InventItem oldPos)
    {
        orig(self, by, oldPos);
        SendEquippedWeaponsSafely(self);
    }

    internal void NotifyLocalWeaponPrepareFromKingWeaponHooks(Weapon self)
    {
        if(_netRole == NetRole.None || self == null || me == null)
            return;

        if(!ReferenceEquals(self.owner, me) || KingWeaponSupport.IsInKingContext || KingWeaponSupport.IsKingWeapon(self))
            return;

        var item = self.item;
        if(item == null || !TryGetWeaponKindId(item, out var kindId) || string.IsNullOrWhiteSpace(kindId))
            return;

        _lastLocalWeaponUse = Environment.TickCount64;
        if(KingWeaponSupport.RequiresVisualOnlyRemoteReplay(kindId, self, out var visualOnlyReason))
        {
            LogVisualOnlyLocalWeaponOnce(kindId!, self, visualOnlyReason);
            return;
        }

        var isShield = self is BaseShield;

        var slot = ResolveWeaponSlotForSend(me.inventory, item, kindId!);
        if(slot < 0)
            return;

        var now = Stopwatch.GetTimestamp();
        var attackKey = $"{kindId}|{slot}|{item.permanentId}";
        if(!isShield)
        {
            var minRepeatTicks = (long)(Stopwatch.Frequency * LocalAttackRepeatBlockSeconds);
            if(_lastLocalAttackSendTicks != 0 &&
               now - _lastLocalAttackSendTicks < minRepeatTicks &&
               string.Equals(_lastLocalAttackKey, attackKey, StringComparison.Ordinal))
                return;

            _lastLocalAttackSendTicks = now;
            _lastLocalAttackKey = attackKey;
        }
        else
        {
            _lastLocalShieldPulseTicks = now;
        }

        var ammo = GetWeaponAmmoForSync(item);
        _net?.SendAttack(kindId!, slot, item.permanentId, ammo);
        Tools.GameTrace.Event("weapon", "local ATK sent kind={Kind} slot={Slot} ammo={Ammo}", kindId, slot, ammo);
    }

    internal void NotifyLocalShieldHoldingPulseFromKingWeaponHooks(BaseShield self, double ratio)
    {
        if(_netRole == NetRole.None || self == null || me == null)
            return;

        if(!ReferenceEquals(self.owner, me) || KingWeaponSupport.IsInKingContext || KingWeaponSupport.IsKingWeapon(self))
            return;

        var item = self.item;
        if(item == null || !TryGetWeaponKindId(item, out var kindId) || string.IsNullOrWhiteSpace(kindId))
            return;

        var now = Stopwatch.GetTimestamp();
        var pulseTicks = (long)(Stopwatch.Frequency * LocalShieldPulseSeconds);
        if(_lastLocalShieldPulseTicks != 0 && now - _lastLocalShieldPulseTicks < pulseTicks)
            return;

        var slot = ResolveWeaponSlotForSend(me.inventory, item, kindId!);
        if(slot < 0)
            return;

        var ammo = GetWeaponAmmoForSync(item);
        _net?.SendAttack(kindId!, slot, item.permanentId, ammo);
        _lastLocalShieldPulseTicks = now;
    }

    internal void NotifyLocalWeaponInterruptFromKingWeaponHooks(Weapon self)
    {
        if(_netRole == NetRole.None || self == null || me == null)
            return;

        if(!ReferenceEquals(self.owner, me) || KingWeaponSupport.IsInKingContext || KingWeaponSupport.IsKingWeapon(self))
            return;

        var item = self.item;
        if(item == null || !TryGetWeaponKindId(item, out var kindId) || string.IsNullOrWhiteSpace(kindId))
            return;

        _lastLocalWeaponUse = Environment.TickCount64;
        if(KingWeaponSupport.RequiresVisualOnlyRemoteReplay(kindId, self, out var visualOnlyReason))
        {
            LogVisualOnlyLocalWeaponOnce(kindId!, self, visualOnlyReason);
            return;
        }

        var slot = ResolveWeaponSlotForSend(me.inventory, item, kindId!);
        if(slot < 0)
            return;

        var now = Stopwatch.GetTimestamp();
        var interruptKey = $"{kindId}|{slot}|{item.permanentId}";
        var minRepeatTicks = (long)(Stopwatch.Frequency * LocalInterruptRepeatBlockSeconds);
        if(_lastLocalInterruptSendTicks != 0 &&
           now - _lastLocalInterruptSendTicks < minRepeatTicks &&
           string.Equals(_lastLocalInterruptKey, interruptKey, StringComparison.Ordinal))
            return;

        _lastLocalInterruptSendTicks = now;
        _lastLocalInterruptKey = interruptKey;

        var ammo = GetWeaponAmmoForSync(item);
        _net?.SendAttack(kindId!, slot, item.permanentId, ammo, RemoteAttackAction.Interrupt);
    }

    internal void NotifyLocalBowShotFromKingWeaponHooks(BaseBow self)
    {
        if(_netRole == NetRole.None || self == null || me == null)
            return;
        if(!ReferenceEquals(self.owner, me) || KingWeaponSupport.IsInKingContext || KingWeaponSupport.IsKingWeapon(self))
            return;

        NotifyLocalAmmoChangedFromKingWeaponHooks(self.item);
    }

    internal void NotifyLocalAmmoChangedFromKingWeaponHooks(InventItem? item)
    {
        if(_netRole == NetRole.None || item == null || me == null || KingWeaponSupport.IsInKingContext || KingWeaponSupport.IsRetiredRemoteItem(item))
            return;

        if(!TryGetWeaponKindId(item, out var kindId) || string.IsNullOrWhiteSpace(kindId))
            return;

        var inv = me.inventory;
        if(inv == null)
            return;

        var slot = ResolveWeaponSlotForSend(inv, item, kindId!);
        if(slot < 0)
        {
            SendEquippedWeapons(inv);
            return;
        }

        var ammo = GetWeaponAmmoForSync(item);
        _net?.SendInventoryWeapon(kindId!, slot, item.permanentId, ammo);
    }

    private void LogVisualOnlyLocalWeaponOnce(string kindId, Weapon weapon, string reason)
    {
        var runtimeName = string.Empty;
        try
        {
            runtimeName = weapon?.GetType().FullName ?? weapon?.GetType().Name ?? string.Empty;
        }
        catch
        {
        }

        var key = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{kindId}|{runtimeName}|{reason}");

        if(!_visualOnlyLocalWeaponNotices.Add(key))
            return;

        Logger.Information(
            "[NetMod][KingWeapon] local vanilla weapon kept remote-visual-only kind={Kind} runtime={Runtime} reason={Reason}",
            kindId,
            runtimeName,
            reason);
    }

    private static int ResolveWeaponSlotForSend(Inventory? inv, InventItem item, string kindId)
    {
        if (inv == null) return -1;
        var left = inv.getEquippedWeaponOn(0);
        var right = inv.getEquippedWeaponOn(1);
        bool Exact(InventItem? other) => other != null && (ReferenceEquals(other, item) ||
            (item.HashlinkPointer != 0 && item.HashlinkPointer == other.HashlinkPointer));
        bool Matches(InventItem? other) => other != null && item.permanentId > 0 &&
            item.permanentId == other.permanentId && IsWeaponKindMatch(other, kindId);
        if (Exact(left)) return 0;
        if (Exact(right)) return 1;
        bool a = Matches(left), b = Matches(right);
        return a == b ? -1 : a ? 0 : 1;
    }
}
