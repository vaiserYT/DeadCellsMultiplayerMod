using dc.cine;
using dc.en;
using dc.libs.heaps.slib;
using dc.tool;
using dc.ui.icon;
using DeadCellsMultiplayerMod.Ghost;
using ActionKind = NetNode.ActionKind;
using Sample = NetNode.KingAction;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private dc.GameCinematic? _pickup;
    private dc.en.loot.BossCell? _cell;
    private string _pickupKind = "";
    private Sample _lastAction;
    private long _actionNextSample;
    private long _actionHeartbeat;

    private void RegisterPickupCinematics()
    {
        dc.Hook_Fx.majorItemCharge += (orig, fx, x, y, color, duration) =>
        {
            orig(fx, x, y, color, duration);
            SendPickupFx(NetNode.EffectKind.ItemCharge, x, y, color, duration);
        };
        dc.Hook_Fx.majorItemShine += (orig, fx, x, y, color) =>
        {
            orig(fx, x, y, color);
            SendPickupFx(NetNode.EffectKind.ItemShine, x, y, color);
        };
        dc.Hook_Fx.majorItemPick += (orig, fx, x, y, color) =>
        {
            orig(fx, x, y, color);
            SendPickupFx(NetNode.EffectKind.ItemPick, x, y, color);
        };
        Hook__BossCellFound.__constructor__ += (orig, cine, hero, cell, done) =>
        {
            orig(cine, hero, cell, done);
            if (_net?.IsAlive == true && me?.HashlinkPointer == hero.HashlinkPointer)
            {
                _pickup = cine;
                _cell = cell;
            }
        };
        Hook__TierItemFound.__constructor__ += (orig, cine, hero, source, item, x, y, done) =>
        {
            orig(cine, hero, source, item, x, y, done);
            TrackPickup(hero, cine, item);
        };
        Hook__MajorItemFound.__constructor__ += (orig, cine, hero, source, item, x, y, done) =>
        {
            orig(cine, hero, source, item, x, y, done);
            TrackPickup(hero, cine, item);
        };
        Hook__TierItemFoundScoring.__constructor__ += (orig, cine, hero, source, item, x, y, done) =>
        {
            orig(cine, hero, source, item, x, y, done);
            TrackPickup(hero, cine, item);
        };
        Hook__TwitchUpItemFound.__constructor__ += (orig, cine, hero, source, item, x, y, done) =>
        {
            orig(cine, hero, source, item, x, y, done);
            TrackPickup(hero, cine, item);
        };
    }

    private void SendPickupFx(NetNode.EffectKind kind, double x, double y, int color, double duration = 1)
    {
        if (_drawingEffect || _pickup == null || _net is not { IsAlive: true } net ||
            !TryGetLocalLevelContext(out var level, out var branch)) return;
        try
        {
            net.SendWeaponFx(new(net.id, level, branch, "pickup", Math.Clamp(Round(duration*1000), 50, 2000),
                color, null, 0, 0, kind, Round(x), Round(y)));
        }
        catch (Exception ex) { LogVisualSyncFailureOnce("pickup effect", ex); }
    }

    private void TrackPickup(Hero hero, dc.GameCinematic cine, InventItem item)
    {
        try
        {
            if (_net?.IsAlive != true || me?.HashlinkPointer != hero.HashlinkPointer ||
                KingWeaponSupport.IsInKingContext || cine.destroyed) return;
            _cell = null;
            _pickupKind = item.getItemKind()?.ToString() ?? "";
            _pickup = cine;
        }
        catch (Exception ex) { LogVisualSyncFailureOnce("pickup source", ex); }
    }

    private Icon? PickupIcon() => _pickup switch
    {
        TierItemFound c => c.icon,
        MajorItemFound c => c.icon,
        TierItemFoundScoring c => c.icon,
        TwitchUpItemFound c => c.icon,
        _ => null
    };

    internal static Homunculus? PlayerHomunculus(Hero hero, bool includeCinematic = false)
    {
        if (Instance?._localDeadCine?.Head is { } freeHead) return freeHead;
        // The level's native Homunculus bucket also holds scripted detachments
        // without a source skill. Only consider those during an active cinematic.
        if (hero._level?.entitiesByClass?.get(17969) is not dc.hl.types.ArrayObj list) return null;
        Homunculus? scripted = null;
        for (int i = 0; i < list.length; i++)
        {
            if (list.getDyn(i) is not Homunculus { destroyed: false, visible: true } hom) continue;
            if (hom.sourceSkill?.hero?.HashlinkPointer == hero.HashlinkPointer) return hom;
            if (includeCinematic && hom.forCinematic) scripted = hom;
        }
        return scripted;
    }

    private static int Round(double n) => (int)Math.Round(n);

    private Sample CaptureKingAction(Hero hero, HSprite body, string level, int branch, long now)
    {
        var clear = new Sample(now, level, branch, ActionKind.Clear);
        var cine = hero._level?.game?.curCine;
        if (_pickup != null && (_pickup.destroyed || cine?.HashlinkPointer != _pickup.HashlinkPointer))
        {
            _pickup = null;
            _cell = null;
        }
        if (hero.destroyed || (_localFakeDead && _localDeadCine?.Head == null)) return clear;
        dc.h2d.Object? prop = _localFakeDead ? null : _cell is { destroyed: false } ? _cell.c?.root : PickupIcon();
        if (prop is { parent: not null, visible: true })
        {
            return new(now, level, branch, _cell != null ? ActionKind.BossCell : ActionKind.Pickup,
                Round((prop.x - body.x)*4), Round((prop.y - body.y)*4),
                Round(prop.scaleX*100), Round(prop.scaleY*100), Round(prop.rotation*1000),
                Math.Clamp(Round(prop.alpha*255), 0, 255), _cell != null ? "BossCell" : _pickupKind);
        }
        var inScene = cine is { destroyed: false };
        var hom = PlayerHomunculus(hero, inScene);
        if (hom?.spr == null || hom.eye == null)
        {
            if (!inScene) return clear;
            // Every GameCinematic, including modded ones, can move, rotate, hide
            // or scale the player without running Hero.update or playing an anim.
            var opacity = hero.visible && body.visible ? Math.Clamp(Round(body.alpha*255), 0, 255) : 0;
            bool headless = opacity == 0 || hero.heroHead is { heroHasHead: false };
            return new(now, level, branch, ActionKind.Cinematic, Round(body.x), Round(body.y),
                Round(body.scaleX*100), Round(body.scaleY*100), Round(body.rotation*1000),
                opacity | (headless ? 256 : 0), QueenSceneStage(cine, level));
        }
        int x = Round(hom.spr.x), y = Round(hom.spr.y - hom.hei * .5);
        Span<byte> bytes = stackalloc byte[Sample.Parts * Sample.BytesPerPart];
        for (int i = 0; i < Sample.Parts; i++)
        {
            var parts = i < 9 ? hom.backParts : hom.parts;
            if (parts == null || parts.length <= i%9 || parts.getDyn(i%9) is not HSprite s) return clear;
            int j = i*Sample.BytesPerPart;
            bytes[j] = Pack(s.x - x, 2);
            bytes[j+1] = Pack(s.y - y, 2);
            bytes[j+2] = Pack(s.visible ? s.scaleX : 0, 48);
            bytes[j+3] = Pack(s.scaleY, 48);
        }
        return new(now, level, branch, ActionKind.Homunculus, x, y,
            Math.Clamp(Round(hom.eye.x)-x, -128, 128), Math.Clamp(Round(hom.eye.y)-y, -128, 128),
            hom.color & 0xffffff, (hom.eye.visible ? 1 : 0) | (hom.attachedToHero ? 2 : 0) |
                (hom.attachedToHero || hero.heroHead is { heroHasHead: false } ? 4 : 0), Convert.ToBase64String(bytes));

        static byte Pack(double value, int scale) => (byte)Math.Clamp(Round(value*scale)+128, 0, 255);
    }

    private void SyncKingActions(NetNode net, Hero hero, HSprite body, string level, int branch, long now)
    {
        if (now >= _actionNextSample)
        {
            _actionNextSample = now + 20;
            try
            {
                var sample = CaptureKingAction(hero, body, level, branch, now);
                if (sample.Kind != ActionKind.Clear || _lastAction.Kind != ActionKind.Clear)
                {
                    if (now >= _actionHeartbeat || sample != (_lastAction with { Sequence = now }))
                    {
                        net.SendKingAction(sample);
                        _lastAction = sample;
                        _actionHeartbeat = now + 120;
                    }
                }
            }
            catch (Exception ex) { LogVisualSyncFailureOnce("local King action", ex); }
        }

        for (int i = 0; i < clients.Length; i++)
        {
            var ghost = clients[i];
            if (ghost == null) continue;
            try
            {
                bool down = _remoteDowned.ContainsKey(clientIds[i]);
                var sample = ghost.destroyed || (!down && (clientLastDownedOffsets[i] || !ghost.visible))
                    ? default : net.GetKingAction(clientIds[i], level, branch, now);
                if (down && (sample.To.Kind != ActionKind.Homunculus || (sample.To.D & 2) != 0))
                    sample = default;
                ghost.Actions.Update(ghost, sample);
            }
            catch (Exception ex)
            {
                ghost.Actions.Clear();
                LogVisualSyncFailureOnce("remote King action", ex);
            }
        }
    }
}
