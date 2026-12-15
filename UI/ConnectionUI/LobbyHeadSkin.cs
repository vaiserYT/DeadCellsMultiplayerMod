using dc;
using dc.en;
using dc.hl.types;
using dc.libs.heaps.slib;
using dc.tool;
using DeadCellsMultiplayerMod.KingHead;
using ModCore.Utilities;
using HeadPart = Hashlink.Virtuals.virtual_alwaysShow_anims_baseSpr_colorDark_colorLight_offsetX_offsetY_part_scale_showBack_;

namespace DeadCellsMultiplayerMod.MultiplayerModUI.Connection;

internal static class LobbyHeadSkin
{
    internal static HeroHead Create(string id, HSprite body, dc.h2d.Object root)
    {
        var info = Kinghead.ResolveHead(id) ?? throw new InvalidOperationException($"Unknown head {id}");
        if (!string.IsNullOrEmpty(info.atlas?.ToString()))
        {
            var atlas = Assets.Class.getDynamicLoadAtlasEnumFromString(info.atlas);
            if (atlas is not DynamicLoadAtlas.Unknow) Assets.Class.loadAtlas(atlas);
        }

        // init() requires a live level and its fog. initHead() can build the
        // native sprites, shaders and particle batches under an explicit parent.
        // The empty proxy only supplies the body blend mode to initCustomHead.
        var head = new HeroHead
        {
            parent = root,
            hero = new Hero { spr = body },
            fromUI = true,
            forcedCustomHead = info,
            _customHeadInfoCache = info,
            headParts = (ArrayObj)ArrayUtils.CreateDyn().array,
            headBlack = 0x020c1a
        };
        try
        {
            // initHead checks Main.user.heroHeadSkin before forcedCustomHead.
            // The title screen owns the user until a run starts.
            var main = Main.Class.ME;
            var previous = main.user;
            try
            {
                if (previous == null) main.user = LobbySession.GetTitleScreen()?.user ?? new User();
                head.initHead(null!, 0);
            }
            finally
            {
                if (previous == null) main.user = null!;
            }
            Place(head.customHeadSpr, head.customHeadInf);
            Place(head.eye, head.customEyeInf);
            if (head.customBackSpr != null) head.customBackSpr.set_visible(false);
            if (!head.customHead && head.eye != null)
            {
                // updateHeadFx switches the initial additive eye to the body's
                // blend mode on the first idle frame. The glow batch stays additive.
                head.eye.blendMode = body.blendMode;
                head.eye.color.x = 1;
                head.eye.color.y = 191 / 255.0;
                head.eye.color.z = 0;
            }
            return head;
        }
        catch
        {
            if (head.pool != null) head.dispose();
            throw;
        }
    }

    // Idle eyeDir is 0.5. HeroHead uses int(1 + 5 * eyeDir) and y - 1.
    // Mirror and scale once at the root, including the per-part CDB offsets.
    private static void Place(HSprite? sprite, HeadPart? part)
    {
        if (sprite == null) return;
        sprite.x = 3 + (part?.offsetX ?? 0);
        sprite.y = -1 + (part?.offsetY ?? 0);
        sprite.scaleX = sprite.scaleY = part?.scale ?? 1;
        sprite.set_visible(true);
        sprite.posChanged = true;
    }
}
