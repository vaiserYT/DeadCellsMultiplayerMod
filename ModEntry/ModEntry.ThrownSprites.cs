using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod.Tools;
using ModCore.Utilities;
using EffectKind = NetNode.EffectKind;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // No projectile entities on receivers. Mirror the source's actual trajectory,
    // including ricochet and return, using a bounded set of transient sprites.
    private readonly dc.Entity?[] _throws = new dc.Entity?[16];
    private sealed class RemoteThrow(HSprite sprite, NetNode.WeaponFx first)
    {
        public readonly HSprite Sprite = sprite;
        public NetNode.WeaponFx Sample = first;
        public long Received;
        public double SampleFrame;
        public double X = first.X, Y = first.Y;
        public ProjectileMotion Motion;
        public dc.ui.LifeBar? Bar;
        public void Remove()
        {
            Bar?.destroy();
            Bar = null;
            if (!Sprite.destroyed) Sprite.remove();
        }
    }

    private readonly Dictionary<(int Owner, int Track), RemoteThrow> _thrownSprites = new();
    private readonly List<(int, int)> _expired = new();
    private long _nextThrowSample;
    private nint _throwLevel;

    internal void TrackThrow(dc.Entity entity, dc.Entity from)
    {
        if (_net?.IsAlive != true || (!OwnsVisual(from) && !IsOwnedSkillSource(from))) return;
        int index = Array.IndexOf(_throws, null);
        if (index >= 0)
        {
            _throws[index] = entity;
            _nextThrowSample = 0;
        }
        if (TestHarness.Enabled) Logger.Information("[WeaponVisual] throw={Type} slot={Slot}", entity.GetType().Name, index);
    }

    private static SpriteLib? ThrowLibrary(int index) => index switch
    {
        0 => dc.Assets.Class.fxWeapon,
        1 => dc.Assets.Class.fx,
        2 => dc.Assets.Class.fxEnemy,
        3 => dc.Assets.Class.fxDisplace,
        4 => dc.Assets.Class.gameElements,
        5 => dc.Assets.Class.common,
        6 => me?._level?.slib,
        _ => null
    };

    private void ClearThrows()
    {
        Array.Clear(_throws);
        ClearSkillActors();
        Array.Clear(_arrows);
        foreach (var item in _thrownSprites.Values)
            try { item.Remove(); } catch { }
        _thrownSprites.Clear();
        _throwLevel = 0;
        _lastLocalWeaponUse = 0;
    }

    private void TickThrows(NetNode net, string level, int branch, long now)
    {
        if (now < _nextThrowSample) return;
        _nextThrowSample = now + 32;
        nint ptr = me?._level?.HashlinkPointer ?? 0;
        if (_throwLevel != 0 && _throwLevel != ptr) ClearThrows();
        _throwLevel = ptr;
        try { TickSkillActors(net, level, branch, now); }
        catch (Exception ex) { LogVisualSyncFailureOnce("skill actors", ex); }
        TickArrows(net, level, branch, now);

        for (int i = 0; i < _throws.Length; i++)
        {
            if (_throws[i] is not { } source) continue;
            try
            {
                if (source.destroyed || source._level?.HashlinkPointer != ptr)
                {
                    _throws[i] = null;
                    net.SendWeaponFx(new(net.id, level, branch, "end", 100+i, 0, 0, 0, 0, EffectKind.ProjectileEnd));
                    continue;
                }
                var spr = source.spr;
                bool visible = spr is { destroyed: false, visible: true } && spr.alpha > 0.05 &&
                    Math.Abs(spr.scaleX) >= .1 && Math.Abs(spr.scaleY) >= .1 && spr.groupName != null;
                int lib = visible ? LibraryIndex(spr!) : 0;
                bool fire = source is dc.en.bu.FireBall;
                bool point = fire || !visible || lib == 7 || source is dc.en.bu.LanternSoulBullet;
                int? trail = source switch
                {
                    dc.en.bu.LanternSoulBullet soul => soul.colorTail,
                    dc.en.bu.MagicSalve spell => spell.colorOut,
                    dc.en.bu.SonicBolt sonic => sonic.color,
                    dc.en.bu.FireBall => 0xff731c,
                    dc.en.Bullet bullet => bullet.getTailColor(),
                    _ => null
                };
                if (trail != null) trail &= 0xffffff;
                if (trail == 0) trail = 0xffcc77;
                int x = (int)((source.cx + source.xr) * 24);
                int y = (int)((source.cy + source.yr) * 24);
                var id = point ? "fxSmallStar" : spr!.groupName!.ToString();
                int angle = point ? 0 : (int)Math.Round(Math.IEEERemainder(spr!.rotation, 2*Math.PI)*1000);
                int scale = fire ? 165 : 125;
                net.SendWeaponFx(new(net.id, level, branch, id, 100+i, point ? 0 : spr!.frame, angle,
                    point ? scale : (int)(spr!.scaleX*100), point ? scale : (int)(spr!.scaleY*100),
                    EffectKind.Projectile, point ? x : (int)spr!.x, point ? y : (int)spr!.y,
                    point ? 1 : lib, fire, trail, now));
            }
            catch (Exception ex)
            {
                _throws[i] = null;
                LogVisualSyncFailureOnce("thrown sprite", ex);
            }
        }
    }

    private static int LibraryIndex(HSprite sprite)
    {
        var ptr = sprite.lib?.HashlinkPointer;
        for (int i = 0; i < 7; i++)
            if (ThrowLibrary(i)?.HashlinkPointer == ptr) return i;
        return 7;
    }

    private void DrawThrow(NetNode.WeaponFx fx, HSprite body, long received)
    {
        var key = (fx.Owner, fx.Speed);
        if (fx.Kind is EffectKind.ProjectileEnd or EffectKind.SkillEnd)
        {
            if (_thrownSprites.Remove(key, out var old)) old.Remove();
            return;
        }
        // The fireball entity carries a placeholder sprite. Vanilla draws
        // its visible core with particles rather than with that texture.
        if (!fx.IsSkill && fx.Hit && me?._level?.fx is { } world)
        {
            world.fireEmber(fx.X, fx.Y, fx.OffsetX < 0 ? -1 : 1, 8, 8);
        }
        var lib = fx.IsSkill ? SkillLibrary(fx.Curve) : ThrowLibrary(fx.Curve);
        var name = fx.Id.AsHaxeString();
        int frame = fx.Inner ?? -1;
        if (lib?.groups?.get(name) is not LibGroup group || group.frames == null ||
            frame < 0 || frame >= group.frames.length || body.parent == null) return;
        _thrownSprites.TryGetValue(key, out var previous);
        var sprite = previous?.Sprite;
        if (sprite == null || sprite.destroyed || (!fx.IsSkill && sprite.parent != body) ||
            sprite.lib != lib || (!fx.IsSkill && sprite.groupName?.ToString() != fx.Id) ||
            previous?.Sample.Style?.Light != fx.Style?.Light || previous?.Sample.Style?.Glow != fx.Style?.Glow)
        {
            previous?.Remove();
            // An ordinary child of the level's LightedLayers defaults to the
            // background. Attach to the visible actor, inverting its transform.
            sprite = new HSprite(lib, name, ref frame, fx.IsSkill ? null : body);
            // A stationary turret may be on screen while its owner is hidden.
            if (fx.IsSkill)
            {
                me!._level.scroller.addChildAt(sprite, dc.Const.Class.DP_ROOM_MAIN);
                LightSkill(sprite,fx);
                ApplySkillGlow(sprite,fx.Style?.Glow);
            }
            var pivot = sprite.pivot;
            pivot.centerFactorX = pivot.centerFactorY = 0.5;
            pivot.usingFactor = true;
            pivot.isUndefined = false;
            if (fx.Id == "fxSmallStar")
            {
                sprite.blendMode = new dc.h2d.BlendMode.Add();
                int color = fx.Trail ?? 0xffcc77;
                sprite.color.x = ((color >> 16) & 255) / 255.0;
                sprite.color.y = ((color >> 8) & 255) / 255.0;
                sprite.color.z = (color & 255) / 255.0;
            }
            previous = _thrownSprites[key] = new RemoteThrow(sprite, fx);
            if (TestHarness.Enabled && fx.IsArrow) Logger.Information("[WeaponVisual] lodged={Id} track={Track} pos={X},{Y}", fx.Id, fx.Speed, fx.X, fx.Y);
            if (TestHarness.Enabled) Logger.Information("[WeaponVisual] draw throw={Id} pos={X},{Y} scale={SX},{SY}", fx.Id, fx.X,fx.Y,fx.OffsetX,fx.OffsetY);
        }
        if (fx.IsSkill && sprite.groupName?.ToString() != fx.Id)
        {
            bool stop = true;
            sprite.set(lib,name,ref frame,ref stop);
        }
        else if (sprite.frame != frame) sprite.setFrame(frame);
        if (fx.IsSkill && fx.Trail is { } packed)
        {
            sprite.pivot.centerFactorX = ((packed & 255) - 64) / 100.0;
            sprite.pivot.centerFactorY = (((packed >> 8) & 255) - 64) / 100.0;
            sprite.alpha = (packed >> 16) / 255.0;
            if (fx.Style is { } style)
            {
                sprite.color.x = (style.Tint>>16)/255.0;
                sprite.color.y = ((style.Tint>>8)&255)/255.0;
                sprite.color.z = (style.Tint&255)/255.0;
            }
        }
        if (fx.IsArrow) sprite.alpha = (fx.Trail ?? 100) / 100.0;
        previous!.Motion = ProjectileMotion.From(previous.Sample, fx);
        previous.Sample = fx;
        if (fx.Style?.SawPhase != null) previous.SampleFrame = me!._level.game.ftime;
        previous.Received = received;
    }

    private void RenderThrows(long now)
    {
        _expired.Clear();
        foreach (var (key, entry) in _thrownSprites)
        {
            var fx = entry.Sample;
            var sprite = entry.Sprite;
            if (now - entry.Received > (fx.IsSkill ? 850 : fx.IsArrow ? 1800 : 160) || sprite.destroyed ||
                sprite.parent == null || (!fx.IsSkill && (sprite.parent is not HSprite owner || owner.destroyed)))
            {
                _expired.Add(key);
                continue;
            }
            // Only the two processes in a shared window have a common clock.
            long at = LocalCoop.LocalSeat.Current != null && fx.SampleAt > 0 ? fx.SampleAt : entry.Received;
            var (x, y) = entry.Motion.Position(fx.X, fx.Y, now - at);
            if (fx.Style is { } style)
            {
                x += style.X;
                y += style.Y(style.SawPhase == null ? 0 : me!._level.game.ftime - entry.SampleFrame);
            }
            double dx = x - entry.X, dy = y - entry.Y;
            if (!fx.IsSkill && !fx.IsArrow && fx.Trail is { } trail && dx*dx + dy*dy is > 1 and < 65536)
                me?._level?.fx?.tailLineFree(entry.X, entry.Y, x, y, trail, .95, 1.5, 1.0);
            entry.X = x;
            entry.Y = y;
            if (fx.IsSkill)
            {
                sprite.x = x;
                sprite.y = y;
                sprite.rotation = (fx.Outer ?? 0) / 1000.0;
                sprite.scaleX = fx.OffsetX / 100.0;
                sprite.scaleY = fx.OffsetY / 100.0;
                sprite.posChanged = true;
                UpdateSkillBar(entry,x,y);
            }
            else PositionThrow(sprite, (HSprite)sprite.parent, fx, x, y);
        }
        foreach (var key in _expired)
            if (_thrownSprites.Remove(key, out var old)) old.Remove();
    }

    private static void PositionThrow(HSprite sprite, HSprite body, NetNode.WeaponFx fx, double x, double y)
    {
        double sx = body.scaleX, sy = body.scaleY;
        if (Math.Abs(sx) < .001 || Math.Abs(sy) < .001) return;
        double dx = x - body.x, dy = y - body.y;
        var (sin, cos) = Math.SinCos(body.rotation);
        sprite.x = (dx*cos + dy*sin) / sx;
        sprite.y = (dy*cos - dx*sin) / sy;
        sprite.rotation = ((fx.Outer ?? 0) / 1000.0 - body.rotation) * Math.Sign(sx*sy);
        sprite.scaleX = fx.OffsetX / (100.0*sx);
        sprite.scaleY = fx.OffsetY / (100.0*sy);
        sprite.posChanged = true;
    }
}
