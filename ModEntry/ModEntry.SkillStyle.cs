using dc.libs.heaps.slib;
using dc.shader;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private static NetNode.WeaponGlow? ReadSkillGlow(HSprite spr)
    {
        if (spr.getShader(GlowKey.Class) is not GlowKey { colorsCount__: > 0 } shader) return null;
        var data = shader.getGlowData(0);
        if (data == null) return null;
        return new(data.inner, data.outer, data.power is double power ? Math.Clamp(Round(power * 1000), 0, 100000) : null, data.key);
    }

    private static void ApplySkillGlow(HSprite spr, NetNode.WeaponGlow? glow)
    {
        if (glow is not { } value) return;
        var shader = new GlowKey(null);
        spr.addShader(shader);
        var key = new Hashlink.Virtuals.virtual_animationIntensity_animationScale_animationSpeed_animationTextureMask_inner_key_outer_power_
        {
            inner = value.Inner,
            outer = value.Outer,
            power = value.Power / 1000.0,
            key = value.Key
        };
        shader.setGlowData(0, key);
    }

    private static void LightSkill(HSprite sprite, NetNode.WeaponFx fx)
    {
        if (fx.Style is not { Light: > 0 } style) return;
        sprite.addShader(new DirLighted());
        if (style.Light != 2) return;
        // Use the same normal texture as the native pet. Some atlases load
        // normals separately rather than filling SpriteLib.normalPages.
        var pages = sprite.lib.normalPages;
        var texture = pages != null && sprite.frameData.page < pages.length
            ? sprite.lib.getNormalMapFromSprite(sprite) : null;
        if (texture == null)
        {
            string? name = fx.Curve switch
            {
                4 => "gameElements",
                7 => "Hardypet0",
                8 => "staphy",
                9 => "Cat0",
                10 => "CatBig0",
                11 => "FlyingSword0",
                _ => null
            };
            if (name == null) return;
            var loader = dc.hxd.Res.Class.get_loader.Invoke();
            var img = (dc.hxd.res.Image)loader.loadCache(("atlas/" + name + "_n.png").AsHaxeString(), dc.hxd.res.Image.Class);
            texture = dc.libs.heaps.ImageExtender.Class.toNormalMap.Invoke(img);
        }
        if (texture != null) sprite.addShader(new NormalMap(texture));
    }

    private static void UpdateSkillBar(RemoteThrow part, double x, double y)
    {
        if (part.Sample.Style is not { Life: >= 0 } style)
        {
            part.Bar?.destroy();
            part.Bar = null;
            return;
        }
        if (part.Bar == null || part.Bar.col != style.Color)
        {
            part.Bar?.destroy();
            part.Bar = new dc.ui.LifeBar(style.Color, 15, 5, me!._level.sbUi);
            part.Bar.init(1000, null);
        }
        var b = part.Bar;
        b.x = b.outline.x = (int)(x - b.wid * .5);
        b.y = b.outline.y = (int)(y + style.BarY);
        b.bg.x = b.bar.x = b.lastMax.x = b.x + b.padding;
        b.bg.y = b.bar.y = b.lastMax.y = b.y + b.padding;
        if (b.lastV != style.Life)
        {
            b.lastPause = 12;
            b.lastMax.scaleX = Math.Max(b.lastMax.scaleX, b.bar.scaleX);
        }
        b.lastV = style.Life;
        b.bar.scaleX = style.Life * .001 * (b.wid - 2 * b.padding) / b.bar.t.width;
        b.bar.scaleY = b.lastMax.scaleY = (double)(b.hei - 2 * b.padding) / b.bar.t.height;
        b.update(me!.get_tmod());
    }
}
