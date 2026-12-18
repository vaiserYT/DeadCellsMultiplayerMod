using dc;
using dc.en.active;
using FxKind = NetNode.EffectKind;
using Math = System.Math;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private bool _drawingTesla;

    private void SendPetSwing(Entity actor, dc.String? id, int? inner, int? outer, double speed)
    {
        if (_drawingEffect || id == null || !IsSkillActor(actor) ||
            !_skillActors.TryGetValue(actor.HashlinkPointer, out var pet) ||
            actor.spr == null || !pet.Tracks.TryGetValue(actor.spr.HashlinkPointer, out var slot) ||
            _net is not { IsAlive: true } net || !TryGetLocalLevelContext(out var level, out var branch)) return;
        net.SendWeaponFx(new(net.id, level, branch, id.ToString(), NetNode.WeaponFx.SkillBase + slot,
            inner.GetValueOrDefault() & 0xffffff, outer.GetValueOrDefault() & 0xffffff,
            Math.Clamp(Round(speed * 100), 10, 500), 0, FxKind.PetSwing, Round(actor.spr.x), Round(actor.spr.y)));
    }

    private void HookActorEffects()
    {
        bool InSwarm(double x, double y) => !_drawingEffect && _skillActors.Values.Any(a =>
            a.Source is (dc.en.mob.S_HeroWorm or dc.en.mob.S_HeroChicken) && !a.Source.destroyed &&
            Math.Abs(x - (a.Source.cx + a.Source.xr) * 24) < 44 && Math.Abs(y - (a.Source.cy + a.Source.yr) * 24) < 44);
        Hook_Fx.slimeGroundWalk += (orig, fx, x, y, c1, c2) =>
        {
            orig(fx, x, y, c1, c2);
            if (InSwarm(x, y)) SkillEffect(FxKind.WormTrail, x, y, 0, 0, c1, c2);
        };
        Hook_Fx.chickenWormDeath += (orig, fx, x, y, dir, c) =>
        {
            orig(fx, x, y, dir, c);
            if (InSwarm(x, y)) SkillEffect(FxKind.ChickenDeath, x, y, dir, 0, c);
        };
        Hook_Fx.catSpecialFury += (orig, fx, owner, id) =>
        {
            orig(fx, owner, id);
            if (_drawingEffect || id == null || owner?.HashlinkPointer != me?.HashlinkPointer || owner == null ||
                _net is not { IsAlive: true } net || !TryGetLocalLevelContext(out var level, out var branch)) return;
            net.SendWeaponFx(new(net.id, level, branch, id.ToString(), 1000, 0, 0, owner.dir, Round(owner.hei),
                FxKind.CatFury, Round((owner.cx + owner.xr) * 24), Round((owner.cy + owner.yr) * 24)));
        };
        // Capture actual native emissions. A nearby teammate must never become the
        // source of the power tether or keep a disabled turret looking active.
        Hook_Fx.powerLink += (orig, fx, x, y, tx, ty, curve, c, a) =>
        {
            orig(fx, x, y, tx, ty, curve, c, a);
            if (me is { } hero && NearSkill(tx, ty, true) && Math.Abs((hero.cx + hero.xr) * 24 - x) < 2 &&
                Math.Abs((hero.cy + hero.yr) * 24 - y - hero.hei * .5) < 2)
                SkillEffect(FxKind.PowerLink, x, y, tx - x, ty - y, c, angle: curve);
        };
        Hook_Fx.noPower += (orig, fx, x, y) =>
        {
            orig(fx, x, y);
            if (NearSkill(x, y, true)) SkillEffect(FxKind.PowerLost, x, y);
        };
        Hook_Fx.cannonSpark += (orig, fx, x, y, dir) =>
        {
            orig(fx, x, y, dir);
            if (NearSkill(x, y, true)) SkillEffect(FxKind.TurretSpark, x, y, dir);
        };
        Hook_Fx.ceilTurretSnap += (orig, fx, x, y) =>
        {
            orig(fx, x, y);
            if (NearSkill(x, y, true)) SkillEffect(FxKind.TurretSnap, x, y);
        };
        Hook_TeslaCoil.fixedUpdate += (orig, coil) =>
        {
            bool old = _drawingTesla;
            _drawingTesla = IsOwnedSkillSource(coil);
            try { orig(coil); } finally { _drawingTesla = old; }
        };
        Hook_TeslaCoil.postUpdate += (orig, coil) =>
        {
            bool old = _drawingTesla;
            _drawingTesla = IsOwnedSkillSource(coil);
            try { orig(coil); } finally { _drawingTesla = old; }
        };
        Hook_Fx.lightningBolt += (orig, fx, x, y, tx, ty, curve, c, fade, thickness, top, halo) =>
        {
            orig(fx, x, y, tx, ty, curve, c, fade, thickness, top, halo);
            if (_drawingTesla) SkillEffect(FxKind.TeslaArc, x, y, tx - x, ty - y, c, fade);
        };
        Hook_Fx.teslaCoilElectricArea += (orig, fx, e, r, c) =>
        {
            orig(fx, e, r, c);
            if (_drawingTesla) SkillEffect(FxKind.TeslaArea, e.get_headX(), e.get_headY(), r, 0, c);
        };
        Hook_Fx.petSpawn += (orig, fx, e, c) =>
        {
            orig(fx, e, c);
            if (IsOwnedSkillSource(e)) SkillEffect(FxKind.PetSpawn, (e.cx + e.xr) * 24, (e.cy + e.yr) * 24, 0, 0, c);
        };
        Hook_Fx.buffedOwl += (orig, fx, e, c) =>
        {
            orig(fx, e, c);
            if (IsOwnedSkillSource(e)) SkillEffect(FxKind.PetBuff, (e.cx + e.xr) * 24, (e.cy + e.yr) * 24, 0, 0, c);
        };
        Hook_Fx.attackAnnounce += (orig, fx, e) =>
        {
            orig(fx, e);
            if (IsOwnedSkillSource(e)) SkillEffect(FxKind.PetAlert, e.get_headX(), e.get_headY());
        };
        Hook_Fx.tailLine += (orig, fx, e, c, a, thick, duration, ox, oy) =>
        {
            orig(fx, e, c, a, thick, duration, ox, oy);
            if (e is (dc.en.Pet or dc.en.pet.PetMob) && IsOwnedSkillSource(e) && e.spr is { } spr &&
                (Math.Abs(e.lastSprX - spr.x) + Math.Abs(e.lastSprY - spr.y)) is > 1 and < 130)
                SkillEffect(FxKind.PetTrail, spr.x, spr.y, e.lastSprX - spr.x, e.lastSprY - spr.y, c);
        };
        Hook_Fx.playEnmAnim += (orig, fx, id, x, y, dir, scale, speed, add, alpha) =>
        {
            var result = orig(fx, id, x, y, dir, scale, speed, add, alpha);
            if (NearSkill(x, y) && id?.ToString() == "fxPetHardyCharge/fxPetHardyCharge")
                SkillEffect(FxKind.MushroomCharge, x, y, dir);
            else if (id?.ToString() == "trackerAtkFx/fxTrackerAtk" && InSwarm(x, y))
                SkillEffect(FxKind.WormAttack, x, y, dir);
            return result;
        };
        Hook_Fx.frostExplosion += (orig, fx, x, y, dir, r, c) =>
        {
            orig(fx, x, y, dir, r, c);
            if (NearSkill(x, y)) SkillEffect(FxKind.IceBurst, x, y, dir, r, c);
        };
    }
}
