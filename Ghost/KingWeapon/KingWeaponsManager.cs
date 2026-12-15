using dc.en;
using dc.tool;
using dc.tool.hero;
using dc.tool.weap;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.Tools;
using ModCore.Utilities;
using System.Collections.Generic;
using System.Diagnostics;

namespace DeadCellsMultiplayerMod.Ghost
{
    public class KingWeaponsManager : HeroWeaponsManager
    {
        // Vanilla affect ids used by shield block/hold/parry; remote clear must stay aligned with game data.
        private const int ShieldAffectClearBlockOrHold0 = 96;
        private const int ShieldAffectClearBlockOrHold1 = 98;
        private const int ShieldAffectClearBlockOrHold2 = 99;

        private const double ShieldReleaseAfterLastPulseSeconds = 0.22;
        private const double ShieldPulseIgnoreAfterReleaseSeconds = 0.25;

        private readonly GhostKing king;
        // Detached effect inputs. Inventory.equip may move an item into the other slot.
        private readonly InventItem?[] _slots = new InventItem?[2];
        private readonly Queue<(int Slot, InventItem Item, bool Interrupt, long Time)> _effects = new();
        private Weapon weapon = null!;
        private InventItem weaponItem = null!;
        private int pendingAttacks;
        private int pendingInterrupts;
        private int pendingSlot = -1;
        private long _shieldLastPulseTicks;
        private bool _shieldActive;
        private long _lastShieldReleaseTimestamp;
        private string _activeKindId = string.Empty;
        private readonly HashSet<string> _quarantinedKinds = new(StringComparer.OrdinalIgnoreCase);

        // Reuse the kind string while the bound item remains in this slot.
        private InventItem? _verdictItemRef;
        private string _verdictKindId = string.Empty;
        private bool _verdictVisualOnly;

        private bool TryGetCachedWeaponVerdict(InventItem item, out string kindId, out bool visualOnly)
        {
            if(ReferenceEquals(_verdictItemRef, item))
            {
                kindId = _verdictKindId;
                visualOnly = _verdictVisualOnly;
                return true;
            }

            kindId = GetWeaponKindId(item) ?? string.Empty;
            visualOnly = KingWeaponSupport.RequiresVisualOnlyRemoteReplay(kindId);
            _verdictItemRef = item;
            _verdictKindId = kindId;
            _verdictVisualOnly = visualOnly;
            return false;
        }
        private readonly HashSet<string> _visualOnlyNoticeKinds = new(StringComparer.OrdinalIgnoreCase);

        public bool IsShieldActive => _shieldActive;

        // Diagnostics surface for the local game-control API (gitignored GameControl/): proves a
        // remote attack actually bound a weapon runtime on this peer. Read-only.
        internal string DebugActiveWeaponName => weapon == null ? string.Empty : SafeRuntime(() => weapon.GetType().Name);
        internal string DebugActiveKindId => _activeKindId;
        internal int DebugPendingAttacks => pendingAttacks;

        private static string SafeRuntime(Func<string> fn)
        {
            try { return fn(); } catch { return "<error>"; }
        }

        public KingWeaponsManager(Hero hero, GhostKing king) : base(hero)
        {
            this.king = king;
        }

        public override void init() { }

        internal InventItem? SlotItem(int slot) => slot is 0 or 1 ? _slots[slot] : null;

        internal void BindSlot(int slot, InventItem? item)
        {
            if (ReferenceEquals(item, _slots[slot])) return;
            if (pendingSlot == slot) ResetActiveEffect();
            _slots[slot] = item;
        }

        internal bool QueueEffect(int slot, string? kind, int permanentId, bool interrupt)
        {
            var item = SlotItem(slot);
            if (item == null || permanentId != item.permanentId ||
                !string.Equals(kind, GetWeaponKindId(item), StringComparison.Ordinal)) return false;
            if (_effects.Count >= 8) _effects.Dequeue();
            _effects.Enqueue((slot, item, interrupt, Environment.TickCount64));
            return true;
        }

        private void AdvanceEffect()
        {
            while (_effects.TryDequeue(out var next))
            {
                if (!ReferenceEquals(next.Item, SlotItem(next.Slot)) || Environment.TickCount64 - next.Time > 350) continue;
                if (next.Interrupt)
                {
                    if (next.Slot != pendingSlot) continue;
                    pendingAttacks = 0;
                    pendingInterrupts = 1;
                }
                else
                {
                    if (next.Slot != pendingSlot) ResetActiveEffect();
                    pendingSlot = next.Slot;
                    pendingAttacks = 1;
                }
                break;
            }
        }

        public void update()
        {
            try
            {
                UpdateCore();
            }
            catch(Exception ex)
            {
                QuarantineCurrentWeapon("update", ex);
            }
        }

        private void UpdateCore()
        {
            var hitchStart = RuntimeHitchWatch.Start();
            var perfEnabled = RuntimeHitchWatch.Enabled;
            if(hero == null) return;
            AdvanceEffect();
            if (pendingAttacks == 0 && weapon == null) return;
            var item = SlotItem(pendingSlot);
            if(item == null || item.kind?.Index == InventItemKind.Indexes.Meta) return;

            TryGetCachedWeaponVerdict(item, out var kindId, out var visualOnly);
            if(visualOnly)
            {
                EnterVisualOnlyMode(item, kindId, "known-unsafe");
                return;
            }

            if(kindId.Length > 0 && _quarantinedKinds.Contains(kindId))
            {
                EnterVisualOnlyMode(item, kindId, "runtime-quarantine");
                return;
            }

            if(NeedsWeaponRebuild(item))
            {
                var rebuildStart = RuntimeHitchWatch.Start();
                DisposeCurrentWeaponSafely();

                weaponItem = item;
                _activeKindId = kindId;
                _shieldActive = false;
                _shieldLastPulseTicks = 0;
                _lastShieldReleaseTimestamp = 0;
                ClearShieldAffects();

                // Do not construct an idle detached weapon merely because the remote player equipped it.
                // A runtime is needed only when an actual remote attack arrives. Flint's sender never
                // requests that duplicated execution, so its powered-feedback runtime is never created.
                if(pendingAttacks <= 0)
                {
                    pendingInterrupts = 0;
                    return;
                }

                // Create only the raw vanilla runtime first. Flint/powered-feedback weapons must be
                // recognized before binding the detached ghost or patching/advancing any skill.
                var candidate = KingWeaponSupport.CreateWeaponCandidate(hero, item);
                weapon = candidate;
                if(KingWeaponSupport.RequiresVisualOnlyRemoteReplay(kindId, candidate, out var unsafeReason))
                {
                    if(kindId.Length > 0)
                        _quarantinedKinds.Add(kindId);

                    // Do not call dispose on this raw unsafe candidate: a Flint dispose/interrupt path
                    // can itself enter stopPoweredFeedback. It was never bound or advanced and is left
                    // for the Hashlink runtime to reclaim.
                    EnterVisualOnlyMode(item, kindId, unsafeReason, disposeCurrent: false);
                    return;
                }

                KingWeaponSupport.ActivateRemoteWeapon(candidate, king);
                pendingInterrupts = 0;
                if(perfEnabled)
                    LogKingWeaponsStepIfSlow(
                        "KingWeaponsManager.Rebuild",
                        rebuildStart,
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"pendingSlot={pendingSlot} permanentId={item.permanentId} kind={kindId} weapon={weapon?.GetType().Name ?? "null"}"));
            }

            var activeWeapon = weapon;
            if(activeWeapon == null)
                return;

            var game = dc.pr.Game.Class.ME;
            if(game != null) activeWeapon.cd.update(game.tmod);
            var now = Stopwatch.GetTimestamp();

            if(activeWeapon is BaseShield)
            {
                var shieldStart = RuntimeHitchWatch.Start();
                if(pendingInterrupts > 0)
                {
                    pendingInterrupts = 0;
                    pendingAttacks = 0;
                    if(_shieldActive || activeWeapon.isCharging())
                        ReleaseShield(now);
                }

                if(pendingAttacks > 0)
                {
                    // Treat incoming ATK as "button still held" pulses. Don't stack them.
                    pendingAttacks = 0;

                    // When the remote releases the shield, a few late ATK packets can arrive and would re-trigger hold,
                    // causing the animation/state to flicker (release -> hold -> release ...). Ignore pulses briefly after release.
                    var ignorePulses = _lastShieldReleaseTimestamp != 0 &&
                        Stopwatch.GetElapsedTime(_lastShieldReleaseTimestamp, now).TotalSeconds < ShieldPulseIgnoreAfterReleaseSeconds;
                    if(!ignorePulses)
                    {
                        _shieldLastPulseTicks = now;

                        if(!_shieldActive && activeWeapon.isReady())
                        {
                            ClearShieldAffects();
                            KingWeaponSupport.SyncSource(activeWeapon);
                            activeWeapon.prepare(getWeaponAttackSpeed(activeWeapon));
                            _shieldActive = true;
                        }
                    }
                }

                if(_shieldActive && !activeWeapon.destroyed)
                {
                    if(activeWeapon is BaseShield shield)
                    {
                        try { shield.onShieldHolding(1.0); } catch { }
                    }

                    activeWeapon.fixedUpdate();
                    activeWeapon.postUpdate();

                    var sincePulseS = _shieldLastPulseTicks != 0
                        ? Stopwatch.GetElapsedTime(_shieldLastPulseTicks, now).TotalSeconds
                        : 0.0;
                    if(_shieldLastPulseTicks != 0 && sincePulseS > ShieldReleaseAfterLastPulseSeconds)
                        ReleaseShield(now);
                }

                if(perfEnabled)
                    LogKingWeaponsStepIfSlow(
                        "KingWeaponsManager.ShieldUpdate",
                        shieldStart,
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"shieldActive={(_shieldActive ? 1 : 0)} pendingAttacks={pendingAttacks} pendingInterrupts={pendingInterrupts} weapon={activeWeapon.GetType().Name}"));

                var shieldTotalMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
                if(perfEnabled && shieldTotalMs >= RuntimeHitchWatch.GhostRuntimeSlowThresholdMs)
                {
                    RuntimeHitchWatch.LogSlow(
                        ModEntry.Instance?.Logger,
                        "KingWeaponsManager.Update",
                        shieldTotalMs,
                        string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"pendingAttacks={pendingAttacks} pendingInterrupts={pendingInterrupts} shieldActive={(_shieldActive ? 1 : 0)} weapon={activeWeapon.GetType().Name}"));
                }

                return;
            }

            if(pendingAttacks > 0 && activeWeapon.isReady())
            {
                KingWeaponSupport.SyncSource(activeWeapon);
                activeWeapon.prepare(getWeaponAttackSpeed(activeWeapon));
                pendingAttacks--;
                Tools.GameTrace.Event("weapon", "remote weapon prepare() kind={Kind} runtime={Runtime}", _activeKindId, activeWeapon.GetType().Name);
            }

            if(pendingAttacks > 1)
                pendingAttacks = 1;

            if(!activeWeapon.destroyed)
            {
                if(activeWeapon is BaseBow)
                {
                    // Keep ranged recoveries (mini-arrows/boomerangs) bound to KingSkin context
                    // without re-triggering full bow fixed logic each tick.
                    activeWeapon.postUpdate();
                }
                else
                {
                    activeWeapon.fixedUpdate();
                    activeWeapon.postUpdate();
                }
            }

            if(pendingInterrupts > 0)
            {
                pendingInterrupts = 0;
                if(!activeWeapon.destroyed && activeWeapon.isCharging())
                {
                    try { activeWeapon.interrupt(); } catch { }
                    try { activeWeapon.fixedUpdate(); } catch { }
                    try { activeWeapon.postUpdate(); } catch { }
                }

            }
            var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
            if(hitchMs >= RuntimeHitchWatch.GhostRuntimeSlowThresholdMs)
            {
                RuntimeHitchWatch.LogSlow(
                    ModEntry.Instance?.Logger,
                    "KingWeaponsManager.Update",
                    hitchMs,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"pendingAttacks={pendingAttacks} pendingInterrupts={pendingInterrupts} shieldActive={(_shieldActive ? 1 : 0)} weapon={activeWeapon.GetType().Name}"));
            }
        }

        internal void DisposeManagedWeapon()
        {
            ResetActiveEffect();
            Array.Clear(_slots);
            _effects.Clear();
            _quarantinedKinds.Clear();
            _visualOnlyNoticeKinds.Clear();
        }

        private void ResetActiveEffect()
        {
            _verdictItemRef = null;
            ClearShieldAffects();
            DisposeCurrentWeaponSafely();
            weaponItem = null!;
            _activeKindId = string.Empty;
            pendingAttacks = 0;
            pendingInterrupts = 0;
            pendingSlot = -1;
            _shieldActive = false;
            _shieldLastPulseTicks = 0;
            _lastShieldReleaseTimestamp = 0;

        }

        private void EnterVisualOnlyMode(InventItem item, string kindId, string reason, bool disposeCurrent = true)
        {
            if(disposeCurrent)
            {
                DisposeCurrentWeaponSafely();
            }
            else
            {
                var unsafeCandidate = weapon;
                weapon = null!;
                try
                {
                    if(unsafeCandidate != null)
                        KingWeaponSupport.Unbind(unsafeCandidate);
                }
                catch
                {
                }
            }

            weaponItem = item;
            _activeKindId = kindId;
            pendingAttacks = 0;
            pendingInterrupts = 0;
            _shieldActive = false;
            _shieldLastPulseTicks = 0;
            _lastShieldReleaseTimestamp = 0;
            ClearShieldAffects();

            var logKey = string.IsNullOrWhiteSpace(kindId) ? "<unknown>" : kindId;
            if(_visualOnlyNoticeKinds.Add(logKey))
            {
                ModEntry.Instance?.Logger.Information(
                    "[NetMod][RemoteWeaponGuard] visual-only remote replay kind={Kind} reason={Reason}; MobSync still carries authoritative damage",
                    logKey,
                    reason);
            }
        }

        private void QuarantineCurrentWeapon(string step, Exception ex)
        {
            var kindId = !string.IsNullOrWhiteSpace(_activeKindId)
                ? _activeKindId
                : GetWeaponKindId(weaponItem) ?? "<unknown>";

            if(!string.Equals(kindId, "<unknown>", StringComparison.Ordinal))
                _quarantinedKinds.Add(kindId);

            DisposeCurrentWeaponSafely();
            pendingAttacks = 0;
            pendingInterrupts = 0;
            pendingSlot = -1;
            _shieldActive = false;
            _shieldLastPulseTicks = 0;
            _lastShieldReleaseTimestamp = 0;
            ClearShieldAffects();

            var logger = ModEntry.Instance?.Logger;
            if(logger != null)
            {
                logger.Warning(
                    ex,
                    "[NetMod][RemoteWeaponGuard] quarantined unsafe remote weapon kind={Kind} step={Step}; continuing with visual-only replay",
                    kindId,
                    step);
            }
        }

        private void DisposeCurrentWeaponSafely()
        {
            var current = weapon;
            weapon = null!;
            if(current == null)
                return;

            try { KingWeaponSupport.RetireRemoteWeapon(current); } catch { }
        }

        private bool NeedsWeaponRebuild(InventItem item) =>
            weapon == null || weapon.destroyed || !ReferenceEquals(weaponItem, item);

        private static string? GetWeaponKindId(InventItem? item)
        {
            if(item?.kind is InventItemKind.Weapon w)
                return w.Param0?.ToString();
            return null;
        }

        private void ClearShieldAffects()
        {
            try { king.removeAllAffects(ShieldAffectClearBlockOrHold0); } catch { }
            try { king.removeAllAffects(ShieldAffectClearBlockOrHold1); } catch { }
            try { king.removeAllAffects(ShieldAffectClearBlockOrHold2); } catch { }
        }

        private void ReleaseShield(long now)
        {
            var hitchStart = RuntimeHitchWatch.Start();
            if(weapon is BaseShield shieldToRelease)
            {
                try { shieldToRelease.tryToCancel(false); } catch { }
                try { shieldToRelease.onShieldReleased(); } catch { }
            }

            try { weapon.interrupt(); } catch { }
            try { weapon.fixedUpdate(); } catch { }
            try { weapon.postUpdate(); } catch { }
            _shieldActive = false;
            _shieldLastPulseTicks = 0;
            _lastShieldReleaseTimestamp = now;
            ClearShieldAffects();
            if(RuntimeHitchWatch.Enabled)
                LogKingWeaponsStepIfSlow(
                    "KingWeaponsManager.ReleaseShield",
                    hitchStart,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"weapon={weapon?.GetType().Name ?? "null"}"));
        }

        private static void LogKingWeaponsStepIfSlow(string key, long stepStart, string? details)
        {
            var stepMs = RuntimeHitchWatch.GetElapsedMilliseconds(stepStart);
            if(stepMs < RuntimeHitchWatch.GhostRuntimeStepSlowThresholdMs)
                return;

            RuntimeHitchWatch.LogSlow(ModEntry.Instance?.Logger, key, stepMs, details);
        }

    }
}
