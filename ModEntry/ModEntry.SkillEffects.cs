using dc.en;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using FxKind = NetNode.EffectKind;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private bool _inSkillTrigger;

    private bool NearSkill(double x, double y, bool turret = false)
    {
        if (_drawingEffect) return false;
        foreach (var actor in _skillActors.Values)
        {
            var e = actor.Source;
            if (e.destroyed || turret && e is not dc.en.active.Turret) continue;
            if (Math.Abs(x - (e.cx + e.xr) * 24) < 42 && Math.Abs(y - (e.cy + e.yr) * 24) < 60) return true;
        }
        return false;
    }

    private void SkillEffect(FxKind kind, double x, double y, double dx = 0, double dy = 0,
        int color = 0, int outer = 0, double angle = 0)
    {
        if (_drawingEffect || Math.Abs(dx) > 512 || Math.Abs(dy) > 512) return;
        SendImpact(kind, x, y, dx, dy, color & 0xffffff, outer & 0xffffff, Math.IEEERemainder(angle, Math.Tau) * 80);
    }

    private void HookSkillEffects()
    {
        HookActorEffects();
        // Native Grenade.onTrigger is a per-instance closure invoked from all four
        // paths. Scope the FX hooks to its actual carrier, including cluster children.
        bool Enter(dc.Entity grenade)
        {
            bool old = _inSkillTrigger;
            _inSkillTrigger = _net?.IsAlive == true && IsOwnedSkillSource(grenade);
            return old;
        }
        dc.en.mob.Hook_S_ProtectorMushroom.mushExplose += (orig, m, r) =>
        {
            bool old = Enter(m);
            try { orig(m, r); } finally { _inSkillTrigger = old; }
        };
        Hook_Active.onDie += (orig, m) =>
        {
            bool old = Enter(m);
            try { orig(m); } finally { _inSkillTrigger = old; }
        };
        dc.Hook_Fx.solidExplosion += (orig, fx, x, y, c1, c2, scale, alpha) =>
        {
            orig(fx, x, y, c1, c2, scale, alpha);
            if (_inSkillTrigger) SkillEffect(FxKind.DeployBreak, x, y, 0, 0, c1, c2);
        };
        dc.en.pet.Hook_Chicken.fixedUpdate += (orig, m) =>
        {
            bool old = Enter(m);
            try { orig(m); } finally { _inSkillTrigger = old; }
        };
        dc.en.gr.Hook_HolyFire.postUpdate += (orig, m) =>
        {
            bool old = Enter(m);
            try { orig(m); } finally { _inSkillTrigger = old; }
        };
        Hook_Grenade.fixedUpdate += (orig, g) =>
        {
            bool old = Enter(g);
            try { orig(g); } finally { _inSkillTrigger = old; }
        };
        Hook_Grenade.onTouchGround += (orig, g) =>
        {
            bool old = Enter(g);
            try { orig(g); } finally { _inSkillTrigger = old; }
        };
        Hook_Grenade.onTouchWall += (orig, g, dir) =>
        {
            bool old = Enter(g);
            try { orig(g, dir); } finally { _inSkillTrigger = old; }
        };
        Hook_Grenade.onTouch += (orig, g, other) =>
        {
            bool old = Enter(g);
            try { orig(g, other); } finally { _inSkillTrigger = old; }
        };
        void Blast(FxKind kind, double x, double y, double r, int inner = 0, int outer = 0)
        {
            if (_inSkillTrigger) SendImpact(kind, x, y, Math.Clamp(r, 1, 480), 0, inner & 0xffffff, outer & 0xffffff);
        }
        dc.Hook_Fx.deflagration += (orig, fx, x, y, r, inner, outer, dots, intensity) =>
        {
            orig(fx, x, y, r, inner, outer, dots, intensity);
            Blast(FxKind.Blast, x, y, r, inner, outer);
        };
        dc.Hook_Fx.minorDeflagration += (orig, fx, x, y, r, color, alpha) =>
        {
            orig(fx, x, y, r, color, alpha);
            Blast(FxKind.MinorBlast, x, y, r, color);
        };
        dc.Hook_Fx.frostNova += (orig, fx, x, y, r, alpha) =>
        {
            orig(fx, x, y, r, alpha);
            Blast(FxKind.FrostNova, x, y, r);
        };
        dc.Hook_Fx.oilNova += (orig, fx, x, y, r) =>
        {
            orig(fx, x, y, r);
            Blast(FxKind.OilNova, x, y, r);
        };
        dc.Hook_Fx.rootNova += (orig, fx, x, y, r, color) =>
        {
            orig(fx, x, y, r, color);
            Blast(FxKind.RootNova, x, y, r, color);
        };
        dc.Hook_Fx.elecNova += (orig, fx, x, y, r) =>
        {
            orig(fx, x, y, r);
            Blast(FxKind.ElectricNova, x, y, r);
        };
        dc.Hook_Fx.holyFire += (orig, fx, x, y, r) =>
        {
            orig(fx, x, y, r);
            Blast(FxKind.HolyFire, x, y, r);
        };
        dc.Hook_Fx.smokeBomb += (orig, fx, x, y, r, c, d, a) =>
        {
            orig(fx, x, y, r, c, d, a);
            Blast(FxKind.Smoke, x, y, r, c);
        };
        dc.Hook_Fx.smokeBombShort += (orig, fx, x, y, r, c, d, a) =>
        {
            orig(fx, x, y, r, c, d, a);
            Blast(FxKind.SmokeShort, x, y, r, c);
        };
        dc.Hook_Fx.dirtExplosion += (orig, fx, x, y, r, c, c2, top) =>
        {
            orig(fx, x, y, r, c, c2, top);
            Blast(FxKind.Dirt, x, y, r, c, c2);
        };
    }

    // Used only as a coordinate argument for native particle helpers. A null
    // level keeps this point out of registration, physics, saves and combat.
    private dc.Entity FxPoint(double x, double y)
    {
        var e = _fxPoint ??= new dc.Entity(null!, 0, 0);
        e.cx = (int)(x / 24);
        e.xr = x / 24 - e.cx;
        e.cy = (int)(y / 24);
        e.yr = y / 24 - e.cy;
        e.hei = 0;
        return e;
    }

    // The damage path is MobLifecycle. Do not construct a second grenade here.
    private void DrawSkillBlast(dc.Fx world, NetNode.WeaponFx fx)
    {
        int x = fx.X, y = fx.Y, r = fx.OffsetX, color = fx.Inner.GetValueOrDefault();
        int other = fx.Outer.GetValueOrDefault(), dy = fx.OffsetY;
        if (Tools.TestHarness.Enabled) _skillEffects[fx.Kind] = _skillEffects.GetValueOrDefault(fx.Kind) + 1;
        switch (fx.Kind)
        {
            case FxKind.Blast: world.deflagration(x, y, r, color, fx.Outer.GetValueOrDefault(), Ref<bool>.Null, Ref<double>.Null); break;
            case FxKind.MinorBlast: world.minorDeflagration(x, y, r, color, null); break;
            case FxKind.FrostNova: world.frostNova(x, y, r, null); break;
            case FxKind.OilNova: world.oilNova(x, y, r); break;
            case FxKind.RootNova: world.rootNova(x, y, r, color); break;
            case FxKind.ElectricNova: world.elecNova(x, y, r); break;
            case FxKind.Smoke: world.smokeBomb(x, y, r, color, null, null); break;
            case FxKind.SmokeShort: world.smokeBombShort(x, y, r, color, null, null); break;
            case FxKind.Dirt: world.dirtExplosion(x, y, r, color, other, Ref<bool>.Null); break;
            case FxKind.DeployBreak: world.solidExplosion(x, y, color, other, Ref<double>.Null, Ref<double>.Null); break;
            case FxKind.HolyFire: world.holyFire(x, y, r); break;
            case FxKind.IceBurst: world.frostExplosion(x, y, Math.Sign(r), Math.Clamp(dy, 1, 240), color); break;
            case FxKind.TurretFlash:
                world.shoot(x, y, fx.Curve / 80.0, color);
                world.playAnimOld("shot".AsHaxeString(), x, y, Math.Abs(fx.Curve) > 125 ? -1 : 1, null, null, null, Ref<bool>.Null);
                break;
            // Fire particles track their source's displacement for several frames.
            // A stationary anchor must not be reused for unrelated instantaneous FX.
            case FxKind.TurretFlame:
                world.fireThrow(x, y, r < 0 ? -1 : 1, Math.Clamp(dy, 1, 256),
                _fixedFxOrigin ??= new dc.Entity(null!, 0, 0)); break;
            case FxKind.WormTrail: world.slimeGroundWalk(x, y, color, other); break;
            case FxKind.ChickenDeath: world.chickenWormDeath(x, y, r < 0 ? -1 : 1, color); break;
            case FxKind.WormAttack:
                world.playEnmAnim("trackerAtkFx/fxTrackerAtk".AsHaxeString(),
                x, y, r < 0 ? -1 : 1, .35, null, null, Ref<double>.Null); break;
            case FxKind.TurretSpark: world.cannonSpark(x, y, r < 0 ? -1 : 1); break;
            case FxKind.TurretSnap: world.ceilTurretSnap(x, y); break;
            case FxKind.PowerLink: world.powerLink(x, y, x + r, y + dy, Math.Abs(fx.Curve) / 80.0, color, null); break;
            case FxKind.PowerLost: world.noPower(x, y); break;
            case FxKind.TeslaArc: world.lightningBolt(x, y, x + r, y + dy, .2, color, other, null, null, null); break;
            case FxKind.TeslaArea: world.teslaCoilElectricArea(FxPoint(x, y), Math.Clamp(r, 1, 240), color); break;
            case FxKind.PetSpawn: world.petSpawn(FxPoint(x, y), color); break;
            case FxKind.PetTrail: world.tailLineFree(x, y, x + r, y + dy, color, .75, 1.5, null); break;
            case FxKind.PetBuff: world.buffedOwl(FxPoint(x, y), color); break;
            case FxKind.PetAlert: world.attackAnnounceFree(x, y, null!); break;
            case FxKind.MushroomCharge:
                world.playEnmAnim("fxPetHardyCharge/fxPetHardyCharge".AsHaxeString(),
                x, y, r < 0 ? -1 : 1, .75, null, null, Ref<double>.Null); break;
            case FxKind.PetSwing:
            case FxKind.CatFury:
                var name = fx.Id.AsHaxeString();
                if (dc.Assets.Class.fxWeapon?.groups?.get(name) is not dc.libs.heaps.slib.LibGroup) break;
                var point = FxPoint(x, y);
                if (fx.Kind == FxKind.CatFury)
                {
                    point.dir = r < 0 ? -1 : 1;
                    point.hei = Math.Clamp(dy, 0, 128);
                    world.catSpecialFury(point, name);
                }
                else if (_thrownSprites.TryGetValue((fx.Owner, fx.Speed), out var part) && !part.Sprite.destroyed)
                {
                    point.spr = part.Sprite;
                    double speed = Math.Clamp(r / 100.0, .1, 5);
                    try { world.playWeaponFx(point, name, ref speed, null, color == 0 ? null : color, other == 0 ? null : other); }
                    finally { point.spr = null!; }
                }
                break;
        }
        if (fx.Kind <= FxKind.HolyFire) _receivedBlasts++;
    }
}
