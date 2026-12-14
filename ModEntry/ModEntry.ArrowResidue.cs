using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod.Tools;
using EffectKind = NetNode.EffectKind;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // Vanilla replaces a flying bullet with either collectible Ammo or an
    // animated, short-lived wall sprite. Only mirror the visual on peers.
    private sealed class ArrowResidue(dc.en.loot.Ammo? ammo, HSprite? fake)
    {
        internal readonly dc.en.loot.Ammo? Ammo = ammo;
        internal readonly HSprite? Fake = fake;
        internal NetNode.WeaponFx Last;
        internal long Refresh;
    }

    private readonly ArrowResidue?[] _arrows = new ArrowResidue?[NetNode.WeaponFx.ArrowCount];

    internal object ArrowProbe() => new
    {
        local = _arrows.Where(a => a?.Refresh > 0).Select(a => new
        {
            track = a!.Last.Speed, id = a.Last.Id, x = a.Last.X, y = a.Last.Y,
            attached = a.Ammo?.snappedEnt != null, wall = a.Ammo?.stuckInWall ?? false
        }).ToArray(),
        remote = _thrownSprites.Values.Where(t => t.Sample.IsArrow).Select(t => new
        {
            track = t.Sample.Speed, id = t.Sample.Id, owner = t.Sample.Owner, x = t.X, y = t.Y,
            visible = !t.Sprite.destroyed && t.Sprite.parent != null && t.Sprite.visible && t.Sprite.alpha > .01
        }).ToArray()
    };

    private void HookArrows()
    {
        dc.en.loot.Hook_Ammo.stickInWall += (orig, ammo, bullet) =>
        {
            orig(ammo, bullet);
            FollowArrow(bullet, ammo, null, "wall");
        };
        dc.en.loot.Hook_Ammo.stickToEntity += (orig, ammo, bullet, target) =>
        {
            orig(ammo, bullet, target);
            FollowArrow(bullet, ammo, null, "target");
        };
        dc.en.Hook_Bullet.createFakeBulletSprite += (orig, bullet) =>
        {
            var sprite = orig(bullet);
            if (sprite != null) FollowArrow(bullet, null, sprite, "visual");
            return sprite;
        };
    }

    private void FollowArrow(dc.en.Bullet bullet, dc.en.loot.Ammo? ammo, HSprite? fake, string kind)
    {
        if (bullet == null || Array.IndexOf(_throws, bullet) < 0) return;
        int i = Array.IndexOf(_arrows, null);
        if (i < 0) return;
        _arrows[i] = new(ammo, fake);
        _nextThrowSample = 0;
        if (TestHarness.Enabled) Logger.Information("[WeaponVisual] attached={Type} slot={Slot}", kind, i);
    }

    private void TickArrows(NetNode net, string level, int branch, long now)
    {
        for (int i = 0; i < _arrows.Length; i++)
        {
            if (_arrows[i] is not { } arrow) continue;
            int track = NetNode.WeaponFx.ArrowBase + i;
            try
            {
                var spr = arrow.Ammo is { destroyed: false } ammo ? ammo.spr : arrow.Fake;
                if (spr is { destroyed: false, parent: not null, groupName: not null })
                {
                    int lib = LibraryIndex(spr);
                    if (lib >= 7) { EndArrow(net, level, branch, i, arrow); continue; }
                    // The peer draws around the centre, while vanilla can pivot
                    // around the tip. Resolve that offset before quantizing.
                    var pivot = spr.pivot;
                    double x = spr.x, y = spr.y;
                    if (!pivot.isUndefined && spr.frameData is { } frame)
                    {
                        double px = pivot.usingFactor ? pivot.centerFactorX * frame.realWid : pivot.coordX;
                        double py = pivot.usingFactor ? pivot.centerFactorY * frame.realHei : pivot.coordY;
                        double dx = (frame.realWid * .5 - px) * spr.scaleX;
                        double dy = (frame.realHei * .5 - py) * spr.scaleY;
                        var (sin, cos) = Math.SinCos(spr.rotation);
                        x += dx*cos - dy*sin;
                        y += dy*cos + dx*sin;
                    }
                    var fx = new NetNode.WeaponFx(net.id, level, branch, spr.groupName.ToString(), track,
                        spr.frame, (int)Math.Round(Math.IEEERemainder(spr.rotation, Math.Tau)*1000),
                        (int)(spr.scaleX*100), (int)(spr.scaleY*100), EffectKind.Projectile,
                        (int)Math.Round(x), (int)Math.Round(y), lib, Trail: spr.visible ? (int)Math.Clamp(spr.alpha*100, 0, 100) : 0);
                    if (fx == arrow.Last && now < arrow.Refresh) continue;
                    net.SendWeaponFx(fx);
                    arrow.Last = fx;
                    arrow.Refresh = now + 650;
                    continue;
                }
            }
            catch (Exception ex) { LogVisualSyncFailureOnce("arrow", ex); }
            EndArrow(net, level, branch, i, arrow);
        }
    }

    private void EndArrow(NetNode net, string level, int branch, int i, ArrowResidue arrow)
    {
        _arrows[i] = null;
        if (arrow.Refresh != 0)
            net.SendWeaponFx(new(net.id, level, branch, "end", NetNode.WeaponFx.ArrowBase + i, 0, 0, 0, 0, EffectKind.ProjectileEnd));
    }
}
