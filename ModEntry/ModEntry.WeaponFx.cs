using dc.hl.types;
using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Tools;
using ModCore.Utilities;
using EffectKind = NetNode.EffectKind;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private string _weaponGlow = "";
    private nint _glowSprite;
    private bool _insideWeaponAnim;
    private bool _drawingEffect;
    private long _lastLocalWeaponUse;
    private (NetNode.WeaponFx Fx, nint Sprite, long At)? _preload;

    // The game creates a preparation sprite even on a tap. Check the live
    // weapon after the wind-up, when the game has processed key release.
    private void FlushPreload(NetNode net, string level, int branch, long now)
    {
        if (_preload is not { } pending) return;
        _preload = null;
        var fx = pending.Fx;
        if (fx.Owner != net.id || fx.Level != level || fx.Branch != branch ||
            _localFakeDead || now - pending.At > 350 || me?.weaponsManager?.mainWeapons is not { } slots) return;
        for (int slot = 0; slot < System.Math.Min(2, slots.length); slot++)
        {
            if (slots.getDyn(slot) is not dc.tool.weap.BehemothHammer { destroyed: false } hammer ||
                hammer.preloadFx is not { destroyed: false } sprite || sprite.HashlinkPointer != pending.Sprite ||
                LocalCoop.LocalSeat.Current?.WeaponHeld(slot) == false) continue;
            if (now - pending.At < 230) _preload = pending;
            else if (hammer.isCharging())
            {
                net.SendWeaponFx(fx);
                if (TestHarness.Enabled) Logger.Information("[WeaponVisual] held={Id}", fx.Id);
            }
            return;
        }
    }

    private static bool OwnsVisual(dc.Entity? actor) =>
        actor != null && me != null && ReferenceEquals(actor, me) && !KingWeaponSupport.IsInKingContext;

    private void HookWeaponVisuals()
    {
        HookSkillEffects();
        HookArrows();
        dc.Hook_Fx.aoeFire += (orig, fx, x, y, oil) =>
        {
            orig(fx, x, y, oil);
            SendImpact(EffectKind.Fire, x, y, hit: oil);
        };
        dc.Hook_Fx.groundFire += (orig, fx, x, y) =>
        {
            orig(fx, x, y);
            SendImpact(EffectKind.GroundFire, x, y);
        };
        dc.Hook_Fx.aoeOil += (orig, fx, x, y, a, b) =>
        {
            orig(fx, x, y, a, b);
            SendImpact(EffectKind.Oil, x, y);
        };
        dc.Hook_Fx.oilDeflagration += (orig, fx, x, y, r) =>
        {
            orig(fx, x, y, r);
            SendImpact(EffectKind.IgniteOil, x, y, r);
        };
        dc.Hook_Fx.fireNova += (orig, fx, x, y, r) =>
        {
            orig(fx, x, y, r);
            SendImpact(EffectKind.FireNova, x, y, r);
        };
        dc.en.Hook__CrossEntity.__constructor__ += (orig, self, from, weapon, item, x, y, dir) =>
        {
            orig(self, from, weapon, item, x, y, dir);
            TrackThrow(self, from);
        };
        dc.en.Hook__AnathemaProjectile.__constructor__ += (orig, self, from, weapon, angle) =>
        {
            orig(self, from, weapon, angle);
            TrackThrow(self, from);
        };
        dc.Hook_Fx.fireThrow += (orig, fx, x, y, dir, range, follow) =>
        {
            orig(fx, x, y, dir, range, follow);
            if (IsOwnedSkillSource(follow)) SkillEffect(EffectKind.TurretFlame,x,y,dir,range);
            if (OwnsVisual(follow)) SendImpact(EffectKind.FireStream, x, y, dir, range);
        };
        dc.Hook_Fx.shoot += (orig, fx, x, y, angle, color) =>
        {
            orig(fx, x, y, angle, color);
            if (NearSkill(x,y)) SkillEffect(EffectKind.TurretFlash,x,y,0,0,color,angle:angle);
            // Fx.shoot has no owner. Only relay flashes at the local player's hand.
            if (!_drawingEffect && me?.spr is { } body && Math.Abs(x - body.x) <= 48 && Math.Abs(y - body.y) <= 56)
                SendImpact(EffectKind.Shot, x, y, color: color, curve: Math.IEEERemainder(angle, Math.Tau) * 80);
        };
        dc.Hook_Fx.bulletHitWall += (orig, fx, x, y, color) =>
        {
            orig(fx, x, y, color);
            SendImpact(EffectKind.WallHit, x, y, color: color);
        };
        dc.en.Hook__Boomerang.__constructor__ += (orig, self, from, item, angle) =>
        {
            orig(self, from, item, angle);
            TrackThrow(self, from);
        };
        dc.en.Hook__ThrowingAxeEntity.__constructor__ += (orig, self, from, weapon, angle) =>
        {
            orig(self, from, weapon, angle);
            TrackThrow(self, from);
        };
        dc.Hook_Fx.minimothGroundSparks += (orig, fx, actor, color, count, dx) =>
        {
            orig(fx, actor, color, count, dx);
            if (OwnsVisual(actor) && actor.spr is { } spr) SendImpact(EffectKind.Sparks, spr.x, spr.y, dx, count, color);
        };
        dc.Hook_Fx.katanaLine += (orig, fx, x, y, tx, ty, c, to, bottom, angle) =>
        {
            orig(fx, x, y, tx, ty, c, to, bottom, angle);
            SendImpact(EffectKind.Dash, x, y, tx - x, ty - y, c, to);
        };
        dc.Hook_Fx.behemothAttack += (orig, fx, x, y, scale) =>
        {
            orig(fx, x, y, scale);
            SendImpact(EffectKind.Impact, x, y);
        };
        dc.Hook_Fx.lightningBoltWhip += (orig, fx, x, y, tx, ty, curve, color, core, hit) =>
        {
            orig(fx, x, y, tx, ty, curve, color, core, hit);
            SendImpact(EffectKind.Whip, x, y, tx - x, ty - y, color, core, curve, hit);
        };

        dc.Hook_Fx.playWeaponAnim += (orig, fx, actor, info, speed, custom, inner, outer) =>
        {
            bool nested = _insideWeaponAnim;
            _insideWeaponAnim = true;
            try
            {
                var result = orig(fx, actor, info, speed, custom, inner, outer);
                if (!nested && OwnsVisual(actor)) SendSwing(result, speed, inner, outer, null);
                if (!nested) SendPetSwing(actor,result?.groupName,inner,outer,speed);
                return result;
            }
            finally { _insideWeaponAnim = nested; }
        };

        dc.Hook_Fx.playWeaponFx += (orig, fx, actor, id, speed, offset, inner, outer) =>
        {
            var result = orig(fx, actor, id, speed, offset, inner, outer);
            if (!_insideWeaponAnim && OwnsVisual(actor)) SendSwing(result, 1, inner, outer, offset);
            if (!_insideWeaponAnim) SendPetSwing(actor,id,inner,outer,1);
            return result;
        };
    }

    private readonly HashSet<(EffectKind, int, int, bool)> _groundCells = new();
    private long _nextGround;

    private void SendImpact(EffectKind kind, double x, double y, double dx = 0, double dy = 0,
        int? color = null, int? endColor = null, double curve = 0, bool hit = false)
    {
        if (_drawingEffect || KingWeaponSupport.IsInKingContext || _net is not { IsAlive: true } net ||
            (kind < EffectKind.Blast && !_inSkillTrigger && (_lastLocalWeaponUse == 0 || Environment.TickCount64 - _lastLocalWeaponUse > 3500))) return;
        try
        {
            if (me?.spr is not { } body || (kind < EffectKind.Blast && !_inSkillTrigger && (System.Math.Abs(x - body.x) > 400 || System.Math.Abs(y - body.y) > 160)) ||
                !TryGetLocalLevelContext(out var level, out var branch)) return;
            if (kind >= EffectKind.Fire)
            {
                long now = Environment.TickCount64;
                if (now >= _nextGround) { _groundCells.Clear(); _nextGround = now + 100; }
                if (_groundCells.Count >= 16 || !_groundCells.Add((kind, (int)x / 12, (int)y / 12, hit))) return;
            }
            net.SendWeaponFx(new(net.id, level, branch, kind.ToString(), 1000, color, endColor,
                (int)dx, (int)dy, kind, (int)x, (int)y, Math.Clamp((int)curve, -256, 256), hit));
            if (TestHarness.Enabled) Logger.Information("[WeaponVisual] impact={Kind} x={X} y={Y}", kind, x, y);
        }
        catch (Exception ex) { LogVisualSyncFailureOnce("weapon impact", ex); }
    }

    private void SendSwing(HSprite? result, double speed, int? inner, int? outer, ArrayBytes_Int? offset)
    {
        try
        {
            if (_net is not { IsAlive: true } net || result?.groupName == null ||
                !TryGetLocalLevelContext(out var level, out var branch)) return;
            var id = result.groupName.ToString();
            int x = 0, y = 0;
            if (offset != null && offset.length >= 2)
            {
                x = (int)offset.getDyn(0);
                y = (int)offset.getDyn(1);
            }
            var fx = new NetNode.WeaponFx(net.id, level, branch, id, (int)(speed * 1000), inner, outer, x, y);
            if (id.Contains("HammerPreLoad", StringComparison.Ordinal))
            {
                _preload = (fx, result.HashlinkPointer, Environment.TickCount64);
                return;
            }
            net.SendWeaponFx(fx);
            if (TestHarness.Enabled) Logger.Information("[WeaponVisual] send={Id}", id);
        }
        catch (Exception ex) { LogVisualSyncFailureOnce("swing", ex); }
    }

    private void ReceiveSwings(NetNode net, string level, int branch)
    {
        for (int n = 0; n < 32 && net.TakeWeaponFx(out var fx, out var receivedAt); n++)
        {
            if (fx.Level != level || fx.Branch != branch || IsRemoteCombatGraceActive() ||
                !TryGetClientIndex(net.id, fx.Owner, out var i) || clientIds[i] != fx.Owner ||
                clientLastDownedOffsets[i] || clients[i] is not { destroyed: false } ghost) continue;
            if (fx.Kind != EffectKind.Swing)
            {
                bool projectile = fx.Kind == EffectKind.Projectile || fx.Kind >= EffectKind.Blast || fx.Kind == EffectKind.FireNova;
                if (ghost.spr == null || (!fx.IsSkill && fx.Kind != EffectKind.ProjectileEnd &&
                    (System.Math.Abs(fx.X - ghost.spr.x) > (projectile ? 1200 : 512) ||
                     System.Math.Abs(fx.Y - ghost.spr.y) > (projectile ? 720 : 256)))) continue;
                var world = ghost._level.fx;
                _drawingEffect = true;
                try
                {
                    if (TestHarness.Enabled && !fx.IsSkill && fx.Kind is (>= EffectKind.Fire and < EffectKind.Projectile) or >= EffectKind.Shot)
                        Logger.Information("[WeaponVisual] receive={Effect} oil={Oil}", fx.Kind, fx.Hit);
                    switch (fx.Kind)
                    {
                        case EffectKind.Projectile:
                        case EffectKind.ProjectileEnd:
                        case EffectKind.SkillPart:
                        case EffectKind.SkillEnd:
                            DrawThrow(fx, ghost.spr, receivedAt);
                            break;
                        case >= EffectKind.Blast:
                            DrawSkillBlast(world, fx);
                            break;
                        case EffectKind.ItemCharge:
                            world.majorItemCharge(fx.X + ghost.Actions.SceneOffset, fx.Y, fx.Inner ?? 0xffffff, Math.Min(2, fx.Speed/1000.0));
                            break;
                        case EffectKind.ItemShine:
                            world.majorItemShine(fx.X + ghost.Actions.SceneOffset, fx.Y, fx.Inner ?? 0xffffff);
                            break;
                        case EffectKind.ItemPick:
                            world.majorItemPick(fx.X + ghost.Actions.SceneOffset, fx.Y, fx.Inner ?? 0xffffff);
                            break;
                        case EffectKind.Shot:
                            world.shoot(fx.X, fx.Y, fx.Curve / 80.0, fx.Inner ?? 0xffffff);
                            break;
                        case EffectKind.Fire:
                            world.aoeFire(fx.X, fx.Y, fx.Hit);
                            break;
                        case EffectKind.GroundFire:
                            world.groundFire(fx.X, fx.Y);
                            break;
                        case EffectKind.Oil:
                            world.aoeOil(fx.X, fx.Y, HaxeProxy.Runtime.Ref<int>.Null, HaxeProxy.Runtime.Ref<int>.Null);
                            break;
                        case EffectKind.IgniteOil:
                            world.oilDeflagration(fx.X, fx.Y, Math.Clamp(fx.OffsetX, 1, 240));
                            break;
                        case EffectKind.FireStream:
                            world.fireThrow(fx.X, fx.Y, fx.OffsetX < 0 ? -1 : 1, Math.Clamp(fx.OffsetY, 1, 256), ghost);
                            break;
                        case EffectKind.WallHit:
                            world.bulletHitWall(fx.X, fx.Y, fx.Inner ?? 0xffffff);
                            break;
                        case EffectKind.FireNova:
                            world.fireNova(fx.X, fx.Y, Math.Clamp(fx.OffsetX, 1, 240));
                            if (TestHarness.Enabled) _skillEffects[fx.Kind] = _skillEffects.GetValueOrDefault(fx.Kind)+1;
                            break;
                        case EffectKind.Sparks:
                            world.minimothGroundSparks(ghost, fx.Inner ?? 0xffffff, Math.Clamp(fx.OffsetY, 1, 24), fx.OffsetX);
                            break;
                        case EffectKind.Dash:
                            world.katanaLine(fx.X, fx.Y, fx.X + fx.OffsetX, fx.Y + fx.OffsetY,
                                fx.Inner ?? 0xffffff, fx.Outer ?? 0xffffff, null, null);
                            break;
                        case EffectKind.Whip:
                            world.lightningBoltWhip(fx.X, fx.Y, fx.X + fx.OffsetX, fx.Y + fx.OffsetY,
                                fx.Curve, fx.Inner ?? 0xffffff, fx.Outer ?? 0xffffff, fx.Hit);
                            break;
                        case EffectKind.Impact:
                            double scale = 1;
                            world.behemothAttack(fx.X, fx.Y, ref scale);
                            break;
                    }
                }
                finally { _drawingEffect = false; }
                continue;
            }
            var name = fx.Id.AsHaxeString();
            if (dc.Assets.Class.fxWeapon?.groups?.get(name) is not LibGroup) continue;
            ArrayBytes_Int? offset = null;
            if (fx.OffsetX != 0 || fx.OffsetY != 0)
            {
                offset = new ArrayBytes_Int();
                offset.push(fx.OffsetX);
                offset.push(fx.OffsetY);
            }
            double speed = fx.Speed / 1000.0;
            ghost._level.fx.playWeaponFx(ghost, name, ref speed, offset, fx.Inner, fx.Outer);
            if (TestHarness.Enabled) Logger.Information("[WeaponVisual] replay={Id}", fx.Id);
        }
    }
}
