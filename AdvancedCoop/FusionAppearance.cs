using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.tool._AnimationTrack;
using DeadCellsMultiplayerMod.KingHead;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private HSprite? _fusionSprite;
    private Bitmap? _fusionLegs, _fusionTorso;
    private Kinghead? _fusionHead;
    private nint _upperLib, _lowerLib, _fusionGroup;
    private int _fusionFrame;
    private double _fusionAlpha;
    private Kinghead? _frontHead;
    private Mask? _faceMask, _backMask;
    private readonly List<dc.h2d.Object> _hiddenParts = new();

    // Keep the native layers alive so their particle timers advance. Save only
    // the visible ones. The next update or split restores exactly those layers.
    private void ShowOriginalHead()
    {
        foreach (var part in _hiddenParts)
            if (part.parent != null) part.set_visible(true);
        _hiddenParts.Clear();
    }

    private void HideOriginalHead(dc.tool.HeroHead? h)
    {
        void Hide(dc.h2d.Object? part)
        {
            if (part is not { visible: true }) return;
            _hiddenParts.Add(part);
            part.set_visible(false);
        }
        Hide(h?.headNormalSb);
        Hide(h?.headAddSb);
        Hide(h?.customHeadSpr);
        Hide(h?.customBackSpr);
        Hide(h?.eye);
    }

    private static (double x, double y) HeadAnchor(HSprite spr, dc.hl.types.ArrayBytes_Int? bone)
    {
        if (bone == null || spr.frameData == null || spr.pivot == null) return (0, -43);
        return (AnimationTrack_Impl_.Class.x(bone, spr.frame) - spr.frameData.realWid * spr.pivot.centerFactorX,
            AnimationTrack_Impl_.Class.y(bone, spr.frame) - spr.frameData.realHei * spr.pivot.centerFactorY - 3);
    }

    private static dc.hl.types.ArrayBytes_Int? HeroBone(Hero hero) =>
        (hero.animationTracks?.get(hero.spr.groupName) as dc.haxe.ds.StringMap)?.get("headBone".AsHaxeString()) as dc.hl.types.ArrayBytes_Int;

    private static void AnchorHalf(Mask mask, double x, double y)
    {
        // Only move the clipping rectangle. Both particle systems still see
        // the same body-local origin, including when the sprite is mirrored.
        mask.x = x;
        mask.y = y;
        mask.posChanged = true;
        var origin = (dc.h2d.Object)mask.children.getDyn(0);
        origin.x = -x;
        origin.y = -y;
        origin.posChanged = true;
    }

    private void ClearFusionAppearance()
    {
        var front = _frontHead;
        _frontHead = null;
        var head = _fusionHead;
        _fusionHead = null;
        // A departing level can have disposed the children already. Visual
        // cleanup must never prevent restoring the original inventories.
        try
        {
            RestoreBody();
            _faceMask?.remove();
            _backMask?.remove();
            _fusionLegs?.remove();
            _fusionTorso?.remove();
        }
        catch (Exception ex) { LogVisualSyncFailureOnce("fusion costume cleanup", ex); }
        _fusionSprite = null;
        _faceMask = _backMask = null;
        _fusionLegs = _fusionTorso = null;
        _fusionGroup = 0;
        try { front?.DisposeRemote(); head?.DisposeRemote(); }
        catch (Exception ex) { LogVisualSyncFailureOnce("fusion head cleanup", ex); }
    }

    private void RestoreBody()
    {
        if (_fusionSprite is { destroyed: false } spr && spr.color.w == 0) spr.color.w = _fusionAlpha;
        ShowOriginalHead();
        _fusionLegs?.set_visible(false);
        _fusionTorso?.set_visible(false);
    }

    // Read both atlases at the driver's group, frame and pivot. Cropping at a
    // shared local Y avoids two silhouettes and keeps each outfit's own palette.
    private static Tile? CostumeTile(SpriteLib lib, HSprite driver, int frame, int waist, bool upper)
    {
        if (lib.groups?.get(driver.groupName) is not LibGroup group || frame < 0 || frame >= group.frames.length) return null;
        double px = driver.pivot.centerFactorX, py = driver.pivot.centerFactorY;
        var tile = lib.getTile(driver.groupName, ref frame, ref px, ref py, null);
        if (tile == null || tile.width <= 0 || tile.height <= 1) return null;
        int cut = waist - tile.dy;
        if (cut <= 0 || cut >= tile.height) return null;
        int offset = upper ? 0 : cut;
        int dx = tile.dx, dy = tile.dy + offset;
        return tile.sub(0, offset, tile.width, upper ? cut : tile.height - cut, ref dx, ref dy);
    }

    private void UpdateFusionAppearance(Hero hero, Bond bond)
    {
        int slot = Array.IndexOf(clientIds, bond.Peer);
        if (slot < 0 || clients[slot] is not { destroyed: false } king ||
            king._level?.HashlinkPointer != hero._level.HashlinkPointer)
        {
            ClearFusionAppearance();
            return;
        }
        if (bond.Driving) king.visible = false;
        dc.Entity driver = bond.Driving ? hero : king;
        var spr = driver.spr;
        var donor = bond.Driving ? king.spr : hero.spr;
        if (spr is not { destroyed: false, lib: not null, groupName: not null, frameData: not null, pivot: not null } ||
            donor is not { destroyed: false, lib: not null })
        {
            RestoreBody();
            return;
        }
        var headId = (bond.Driving ? king.RemoteHeadSkinId :
            hero.heroHead?.forcedCustomHead?.item?.ToString() ?? hero._level.game.user.heroHeadSkin?.ToString()) ?? "BaseFlame";
        var faceId = (bond.Driving ? hero.heroHead?.forcedCustomHead?.item?.ToString() ??
            hero._level.game.user.heroHeadSkin?.ToString() : king.RemoteHeadSkinId) ?? "BaseFlame";
        if (_fusionSprite?.HashlinkPointer != spr.HashlinkPointer || _fusionHead?.FusionSkin != headId ||
            _frontHead?.FusionSkin != faceId)
        {
            ClearFusionAppearance();
            _fusionSprite = spr;
            _fusionAlpha = spr.color.w;
            _fusionLegs = new Bitmap(null, spr);
            _fusionTorso = new Bitmap(null, spr);
            _backMask = new Mask(64, 96, spr);
            _faceMask = new Mask(64, 96, spr);
            _fusionHead = new Kinghead(hero, king, hero._level) { FusionSkin = headId };
            _frontHead = new Kinghead(hero, king, hero._level) { FusionSkin = faceId };
            bool ui = false;
            _fusionHead.init(hero._level, new dc.h2d.Object(_backMask), ref ui);
            _frontHead.init(hero._level, new dc.h2d.Object(_faceMask), ref ui);
        }
        var (x, y) = HeadAnchor(spr, bond.Driving ? HeroBone(hero) : king.ResolveHeadSkeleton());
        double seam = Math.Round(x), top = Math.Round(y) - 64;
        AnchorHalf(_backMask!, seam - 64, top);
        AnchorHalf(_faceMask!, seam, top);
        ShowOriginalHead();
        HideOriginalHead(bond.Driving ? hero.heroHead : clientHeads[slot]);
        bool visible = driver.visible && !king.Actions.HideHead;
        _fusionHead.MotionX = _frontHead!.MotionX = bond.Driving ? hero.dx : clientHeads[slot]?.MotionX ?? 0;
        _fusionHead.MotionY = _frontHead.MotionY = bond.Driving ? hero.dy : clientHeads[slot]?.MotionY ?? 0;
        _fusionHead.UpdateFusion(hero._level.game.ftime, driver, x, y + 1, visible);
        _frontHead.UpdateFusion(hero._level.game.ftime, driver, x, y + 1, visible);

        if (_fusionGroup != spr.groupName.HashlinkPointer || _fusionFrame != spr.frame ||
            _upperLib != donor.lib.HashlinkPointer || _lowerLib != spr.lib.HashlinkPointer)
        {
            _fusionGroup = spr.groupName.HashlinkPointer;
            _fusionFrame = spr.frame;
            _upperLib = donor.lib.HashlinkPointer;
            _lowerLib = spr.lib.HashlinkPointer;
            int waist = (int)Math.Round(y) + 22;
            _fusionLegs!.tile = CostumeTile(spr.lib, spr, spr.frame, waist, false);
            _fusionTorso!.tile = CostumeTile(donor.lib, spr, spr.frame, waist, true);
        }
        if (_fusionTorso!.tile == null || _fusionLegs!.tile == null)
        {
            RestoreBody();
            return;
        }
        _fusionLegs.shaders = spr.shaders;
        _fusionTorso.shaders = donor.shaders;
        _fusionLegs.set_visible(true);
        _fusionTorso.set_visible(true);
        if (spr.color.w != 0) _fusionAlpha = spr.color.w;
        spr.color.w = 0;
    }
}
