using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.libs.heaps.slib;
using dc.pr;
using dc.tool;
using dc.tool.skill;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod.Ghost;

// King weapons are created with Weapon.owner = the local Hero because engine APIs (Weapon.create, skills, areas)
// require a Hero. Logical attribution uses ConditionalWeakTable binds to KingSkin. WithKingContextCore temporarily
// copies KingSkin pose/level/team/sprite onto that Hero so vanilla weapon code reads the king; callers must not
// assume Hero global state matches KingSkin outside WithKingContext. Main-thread-only: context uses [ThreadStatic].
internal static class KingWeaponSupport
{
    private static readonly ConditionalWeakTable<Weapon, KingSkin> WeaponToSource = new();
    private static readonly ConditionalWeakTable<InventItem, KingSkin> ItemToSource = new();
    private static readonly ConditionalWeakTable<OldSkill, SkillHooks> WrappedSkills = new();
    private static readonly ConditionalWeakTable<Weapon, object> RetiredRemoteWeapons = new();
    private static readonly ConditionalWeakTable<InventItem, object> RetiredRemoteItems = new();
    // Projectiles (Bullet/Grenade/Ammo entities) spawned by a remote-weapon replay. They land
    // AFTER the king-context window closed and carry source/carrier = local Hero, so field checks
    // alone misread them as genuine local damage — the visual replay dealt a second hit on top of
    // the authoritative MobSync damage. AttackData itself is POOLED and must never be used as a
    // stamp key (a reused instance would suppress real hero damage); projectile entities are fresh
    // instances living until impact, so a weak stamp on the entity is exact and leak-free.
    private static readonly ConditionalWeakTable<Entity, object> ReplayedProjectiles = new();
    private static readonly object RetiredMarker = new();

    internal static void MarkReplayedProjectile(Entity? projectile)
    {
        if(projectile == null)
            return;
        try
        {
            ReplayedProjectiles.AddOrUpdate(projectile, RetiredMarker);
        }
        catch
        {
        }
    }

    internal static bool IsReplayedProjectile(Entity? entity)
    {
        if(entity == null)
            return false;
        try
        {
            return ReplayedProjectiles.TryGetValue(entity, out _);
        }
        catch
        {
            return false;
        }
    }

    [ThreadStatic]
    private static int _contextDepth;
    [ThreadStatic]
    private static int _allowLocalHeroDamageDepth;
    [ThreadStatic]
    private static KingSkin? _currentContextSource;

    internal static bool IsInKingContext => _contextDepth > 0;
    internal static bool IsLocalHeroDamageAllowedInKingContext => _allowLocalHeroDamageDepth > 0;

    // Bow controllers have private ammo and charge state (including lantern
    // souls). Running them on a ghost can lock its pose after release.
    // The owner sends body frames and projectile visuals. Only shields use
    // the native remote controller for their sustained defensive stance.
    internal static bool RequiresVisualOnlyRemoteReplay(string kindId) =>
        RuntimeVisualOnlyKinds.ContainsKey(kindId);

    internal static bool RequiresVisualOnlyRemoteReplay(string kindId, Weapon weapon, out string reason)
    {
        if (weapon is not dc.tool.weap.BaseShield)
        {
            reason = "body-frame";
            return true;
        }
        bool failed = RequiresVisualOnlyRemoteReplay(kindId);
        reason = failed ? "runtime-fault" : string.Empty;
        return failed;
    }

    /// <summary>
    /// Weapon kinds whose replica proved unable to run in this session, on this machine or a
    /// teammate's. Kept for the life of the process: a weapon that faulted once will fault again.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> RuntimeVisualOnlyKinds =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Demotes a weapon kind to presentation-only. From then on its owner stops requesting a
    /// replica and sends ordinary body animations instead (the route Flint already takes), and
    /// receivers stop building one - so the teammate still sees the swing, without the replica
    /// that could not run. Returns true only the first time a kind is marked.
    /// </summary>
    internal static bool MarkKindVisualOnly(string? kindId)
    {
        var kind = kindId?.Trim() ?? string.Empty;
        return kind.Length > 0 && kind.Length <= 128 && RuntimeVisualOnlyKinds.TryAdd(kind, 0);
    }

    internal static bool TryGetWeaponKindId(Weapon? weapon, out string kindId)
    {
        kindId = string.Empty;
        try
        {
            if(weapon?.item?.kind is InventItemKind.Weapon weaponKind)
                kindId = weaponKind.Param0?.ToString() ?? string.Empty;
        }
        catch
        {
        }

        return kindId.Length > 0;
    }

    internal static bool TryGetCurrentContextSource(out KingSkin source)
    {
        if(!IsInKingContext || _currentContextSource == null)
        {
            source = null!;
            return false;
        }

        source = _currentContextSource;
        return true;
    }

    /// <summary>Saved Hero fields for WithKingContextCore; keeps save/restore in one place when extending the swap.</summary>
    internal readonly struct KingWeaponRuntimeFrame
    {
        public readonly HSprite? spr;
        public readonly Level? _level;
        public readonly Team? _team;
        public readonly int cx;
        public readonly int cy;
        public readonly double xr;
        public readonly double yr;
        public readonly int dir;
        public readonly double dx;
        public readonly double dy;

        public KingWeaponRuntimeFrame(Hero hero)
        {
            spr = hero.spr;
            _level = hero._level;
            _team = hero._team;
            cx = hero.cx;
            cy = hero.cy;
            xr = hero.xr;
            yr = hero.yr;
            dir = hero.dir;
            dx = hero.dx;
            dy = hero.dy;
        }

        public void ApplyKingSkin(KingSkin? src, Hero hero)
        {
            if(src == null)
                return;
            if(src.spr != null)
                hero.spr = src.spr;
            if(src._level != null)
                hero._level = src._level;
            if(src._team != null)
                hero._team = src._team;
            hero.cx = src.cx;
            hero.cy = src.cy;
            hero.xr = src.xr;
            hero.yr = src.yr;
            hero.dir = src.dir;
            hero.dx = src.dx;
            hero.dy = src.dy;
        }

        public void Restore(Hero hero)
        {
            hero.spr = spr;
            hero._level = _level;
            hero._team = _team;
            hero.cx = cx;
            hero.cy = cy;
            hero.xr = xr;
            hero.yr = yr;
            hero.dir = dir;
            hero.dx = dx;
            hero.dy = dy;
        }
    }

    private sealed class SkillHooks
    {
        public HlAction? DynOnChargeStart;
        public HlAction<double>? DynOnCharging;
        public HlAction? DynOnChargeComplete;
        public HlAction<double>? DynOnExecute;
        public HlAction? DynOnAttackAnim;
        public HlAction? DynOnFxFrame;
        public HlAction<double>? DynOnInterrupt;
    }

    public static Weapon CreateWeaponCandidate(Hero owner, InventItem item)
    {
        Weapon weapon;
        try
        {
            weapon = Weapon.Class.create(owner, item);
        }
        catch
        {
            weapon = new Weapon(owner, item);
        }

        if(weapon == null)
            weapon = new Weapon(owner, item);

        return weapon;
    }

    public static void ActivateRemoteWeapon(Weapon weapon, KingSkin source)
    {
        if(weapon == null || source == null)
            return;

        Bind(weapon, source);
        SyncSource(weapon);
        PatchSkills(weapon);
    }

    public static Weapon CreateWeapon(Hero owner, InventItem item, KingSkin source)
    {
        var weapon = CreateWeaponCandidate(owner, item);
        ActivateRemoteWeapon(weapon, source);
        return weapon;
    }

    public static void Bind(Weapon weapon, KingSkin source)
    {
        if(weapon == null || source == null)
            return;

        WeaponToSource.Remove(weapon);
        WeaponToSource.Add(weapon, source);
        RetiredRemoteWeapons.Remove(weapon);

        var item = weapon.item;
        if(item != null)
        {
            ItemToSource.Remove(item);
            ItemToSource.Add(item, source);
            RetiredRemoteItems.Remove(item);
        }
    }

    public static void Unbind(Weapon weapon)
    {
        if(weapon == null)
            return;

        InventItem? item = null;
        try { item = weapon.item; } catch { }
        if(item != null)
        {
            try { ItemToSource.Remove(item); } catch { }
        }
        try { WeaponToSource.Remove(weapon); } catch { }
    }

    /// <summary>
    /// Retires a detached remote weapon while its owner is still bound to the GhostKing.
    /// Native weapon disposal can touch the owner's cooldowns and schedule delayed skill callbacks;
    /// running it after Unbind would make those paths operate on the real local Hero instead.
    /// </summary>
    public static void RetireRemoteWeapon(Weapon weapon)
    {
        if(weapon == null)
            return;

        InventItem? item = null;
        try { item = weapon.item; } catch { }
        try
        {
            RetiredRemoteWeapons.Remove(weapon);
            RetiredRemoteWeapons.Add(weapon, RetiredMarker);
        }
        catch { }
        if(item != null)
        {
            try
            {
                RetiredRemoteItems.Remove(item);
                RetiredRemoteItems.Add(item, RetiredMarker);
            }
            catch { }
        }

        // Disarm while the generated proxy is still valid. Disposal may invalidate skill access.
        try { DisarmSkillCallbacks(weapon); } catch { }

        Hero? owner = null;
        try { owner = weapon.owner; } catch { }
        if(owner != null && TryGetSource(weapon, out var source) && source != null)
        {
            try
            {
                WithKingContextCore(owner, source, () =>
                {
                    try
                    {
                        if(!weapon.destroyed)
                            weapon.dispose();
                    }
                    catch
                    {
                    }
                });
            }
            catch
            {
            }
        }

        // A Haxe Timer may still hold one of our wrapper delegates after the weapon has been
        // disposed. Removing the binding makes an already-captured wrapper a no-op instead of
        // falling back to the local Hero.
        Unbind(weapon);
    }

    public static bool TryGetSource(Weapon weapon, out KingSkin source)
    {
        if(weapon == null)
        {
            source = null!;
            return false;
        }
        return WeaponToSource.TryGetValue(weapon, out source!);
    }

    public static bool TryGetSourceByItem(InventItem? item, out KingSkin source)
    {
        if(item == null)
        {
            source = null!;
            return false;
        }
        return ItemToSource.TryGetValue(item, out source!);
    }

    public static bool IsKingWeapon(Weapon weapon)
    {
        return weapon != null &&
            (WeaponToSource.TryGetValue(weapon, out _) || RetiredRemoteWeapons.TryGetValue(weapon, out _));
    }

    public static bool IsRetiredRemoteWeapon(Weapon weapon)
    {
        return weapon != null && RetiredRemoteWeapons.TryGetValue(weapon, out _);
    }

    public static bool IsRetiredRemoteItem(InventItem? item)
    {
        return item != null && RetiredRemoteItems.TryGetValue(item, out _);
    }

    public static void WithKingContext(Weapon weapon, Action action)
    {
        if(action == null)
            return;

        if(!TryGetSource(weapon, out var src))
        {
            // This overload exists only for detached remote weapons. Once a weapon is unbound it
            // is retired; delayed Haxe Timer callbacks must not execute against the local Hero.
            return;
        }

        if(_contextDepth > 0)
        {
            action();
            return;
        }

        WithKingContextCore(weapon?.owner, src, action);
    }

    public static void WithKingContext(Hero hero, KingSkin source, Action action)
    {
        if(action == null)
            return;

        if(_contextDepth > 0)
        {
            action();
            return;
        }

        WithKingContextCore(hero, source, action);
    }

    public static T WithKingContext<T>(Hero hero, KingSkin source, Func<T> func)
    {
        T result = default!;
        WithKingContext(hero, source, () => { result = func(); });
        return result;
    }

    public static void WithLocalHeroDamageAllowed(Action action)
    {
        if(action == null)
            return;

        _allowLocalHeroDamageDepth++;
        try
        {
            action();
        }
        finally
        {
            _allowLocalHeroDamageDepth--;
        }
    }

    private static void WithKingContextCore(Hero? hero, KingSkin? src, Action action)
    {
        if(hero == null || src == null)
        {
            action();
            return;
        }

        _contextDepth++;
        var previousSource = _currentContextSource;
        _currentContextSource = src;

        var frame = new KingWeaponRuntimeFrame(hero);
        try
        {
            frame.ApplyKingSkin(src, hero);
            action();
        }
        finally
        {
            frame.Restore(hero);
            _currentContextSource = previousSource;
            _contextDepth--;
        }
    }

    public static T WithKingContext<T>(Weapon weapon, Func<T> func)
    {
        T result = default!;
        WithKingContext(weapon, () => { result = func(); });
        return result;
    }

    public static void SyncSource(Weapon weapon)
    {
        if(weapon == null || IsRetiredRemoteWeapon(weapon))
            return;

        if(!TryGetSource(weapon, out var source))
            return;

        var arr = weapon.areas;
        if(source == null || arr == null)
            return;

        for(int i = 0; i < arr.length; i++)
        {
            var a = arr.array[i] as Area;
            if(a != null)
                a.setRelativePos(source, a.x, a.y);
        }
    }

    public static void PatchSkills(Weapon weapon)
    {
        if(weapon == null || IsRetiredRemoteWeapon(weapon))
            return;

        var arr = weapon.skills;
        if(arr == null)
            return;

        for(int i = 0; i < arr.length; i++)
        {
            var s = arr.array[i] as WeaponSkill;
            if(s == null)
                continue;

            WrapSkillCallbacks(weapon, s);

            s.lockControlsAfterUseS = 0.0;
            s.canMoveDuringCharge = true;
        }
    }

    public static void PatchCurrentSkill(Weapon weapon)
    {
        if(weapon == null || IsRetiredRemoteWeapon(weapon))
            return;

        WeaponSkill s;
        try
        {
            s = weapon.get_curSkill();
        }
        catch
        {
            return;
        }

        if(s == null)
            return;

        WrapSkillCallbacks(weapon, s);

        s.lockControlsAfterUseS = 0.0;
        s.canMoveDuringCharge = true;
    }

    private static void WrapSkillCallbacks(Weapon weapon, OldSkill skill)
    {
        if(weapon == null || skill == null)
            return;

        if(WrappedSkills.TryGetValue(skill, out _))
            return;

        var hooks = new SkillHooks
        {
            DynOnChargeStart = skill.dynOnChargeStart,
            DynOnCharging = skill.dynOnCharging,
            DynOnChargeComplete = skill.dynOnChargeComplete,
            DynOnExecute = skill.dynOnExecute,
            DynOnAttackAnim = skill.dynOnAttackAnim,
            DynOnFxFrame = skill.dynOnFxFrame,
            DynOnInterrupt = skill.dynOnInterrupt
        };
        WrappedSkills.Add(skill, hooks);

        if(hooks.DynOnChargeStart != null)
            skill.dynOnChargeStart = () => WithKingContext(weapon, () => hooks.DynOnChargeStart?.Invoke());

        if(hooks.DynOnCharging != null)
            skill.dynOnCharging = r => WithKingContext(weapon, () => hooks.DynOnCharging?.Invoke(r));

        if(hooks.DynOnChargeComplete != null)
            skill.dynOnChargeComplete = () => WithKingContext(weapon, () => hooks.DynOnChargeComplete?.Invoke());

        if(hooks.DynOnExecute != null)
            skill.dynOnExecute = ratio => WithKingContext(weapon, () => hooks.DynOnExecute?.Invoke(ratio));

        if(hooks.DynOnAttackAnim != null)
            skill.dynOnAttackAnim = () => WithKingContext(weapon, () => hooks.DynOnAttackAnim?.Invoke());

        if(hooks.DynOnFxFrame != null)
            skill.dynOnFxFrame = () => WithKingContext(weapon, () => hooks.DynOnFxFrame?.Invoke());

        if(hooks.DynOnInterrupt != null)
            skill.dynOnInterrupt = r => WithKingContext(weapon, () => hooks.DynOnInterrupt?.Invoke(r));
    }

    private static void DisarmSkillCallbacks(Weapon weapon)
    {
        if(weapon == null)
            return;

        var arr = weapon.skills;
        if(arr != null)
        {
            for(int i = 0; i < arr.length; i++)
            {
                if(arr.array[i] is OldSkill skill)
                    DisarmSkillCallbacks(skill);
            }
        }

        try
        {
            var current = weapon.get_curSkill();
            if(current != null)
                DisarmSkillCallbacks(current);
        }
        catch
        {
        }
    }

    private static void DisarmSkillCallbacks(OldSkill skill)
    {
        if(skill == null)
            return;

        try { skill.dynOnChargeStart = () => { }; } catch { }
        try { skill.dynOnCharging = _ => { }; } catch { }
        try { skill.dynOnChargeComplete = () => { }; } catch { }
        try { skill.dynOnExecute = _ => { }; } catch { }
        try { skill.dynOnAttackAnim = () => { }; } catch { }
        try { skill.dynOnFxFrame = () => { }; } catch { }
        try { skill.dynOnInterrupt = _ => { }; } catch { }
        WrappedSkills.Remove(skill);
    }
}
