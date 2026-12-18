using dc;
using dc.en;
using dc.en.active;
using dc.en.pet;
using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Tools;
using ModCore.Utilities;
using Math = System.Math;
using FxKind = NetNode.EffectKind;
using Sample = NetNode.WeaponFx;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // createSideKick also produces two hero summons derived directly from Mob.
    // Ordinary S_Worm / S_WallEggWorm are enemies and stay in the mob registry.
    internal static bool IsSkillActor(Entity entity) =>
        entity is Active or Pet or PetMob or dc.en.mob.S_HeroWorm or dc.en.mob.S_HeroChicken;

    // Only a native entity owned by this hero may attack. Remote views consist solely
    // of sprites. In particular, a turret's native Entity.parent is never reassigned.
    internal static bool IsOwnedSkillSource(Entity? source)
    {
        if (source == null || me == null || KingWeaponSupport.IsInKingContext) return false;
        bool skill = false;
        for (int depth = 0; depth < 5 && source != null; depth++)
        {
            if (source.HashlinkPointer == me.HashlinkPointer) return skill;
            if (IsSkillActor(source) || source is Grenade or dc.en.gr.HolyFire or dc.en.gr.HolyRain) skill = true;
            else if (source is not Bullet) return false;
            source = source.parent;
        }
        return false;
    }

    // Closed list: never pass a network-supplied path to AssetsLibManager.
    private static readonly string[] PetAtlases =
        ["Hardypet", "staphy", "Cat", "CatBig", "FlyingSword"];

    private static SpriteLib? SkillLibrary(int index) => index < 7 ? ThrowLibrary(index) :
        index < 7 + PetAtlases.Length ? Assets.Class.lib.get(("atlas/" + PetAtlases[index - 7] + ".atlas").AsHaxeString()) : null;

    private static int SkillLibraryId(Entity entity, HSprite sprite) => entity switch
    {
        dc.en.mob.S_ProtectorMushroom => 7,
        dc.en.mob.S_LilStaphy => 8,
        dc.en.mob.S_Cat cat => cat.item.hasAffix("MaineCoon".AsHaxeString()) ? 10 : 9,
        FlyingSword => 11,
        _ => LibraryIndex(sprite)
    };

    private sealed class SkillActor(Entity source)
    {
        internal readonly Entity Source = source;
        internal readonly Dictionary<nint, int> Tracks = new();
        internal bool Powered => Source is not Active || !Source.hasAffect(37);
    }

    private readonly Dictionary<nint, SkillActor> _skillActors = new();
    private readonly Sample[] _skillSent = new Sample[Sample.SkillCount];
    private readonly bool[] _skillVisible = new bool[Sample.SkillCount];
    private readonly List<nint> _endedActors = new();
    private long _scanSkillsAt, _sampleSkillsAt;
    private int _receivedBlasts;
    private readonly Dictionary<FxKind, int> _skillEffects = new();
    private dc.Entity? _fxPoint;
    private dc.Entity? _fixedFxOrigin;

    private void ClearSkillActors()
    {
        _skillActors.Clear();
        Array.Clear(_skillSent);
        Array.Clear(_skillVisible);
        _scanSkillsAt = _sampleSkillsAt = 0;
        _skillEffects.Clear();
        _receivedBlasts = 0;
        _fxPoint = null;
        _fixedFxOrigin = null;
    }

    internal void NoticeSkill(Entity entity)
    {
        if (!IsSkillActor(entity) || _net?.IsAlive != true) return;
        // A skill can be registered before its constructor assigns the parent.
        _scanSkillsAt = 0;
    }

    private void FindSkills(dc.hl.types.ArrayObj? list)
    {
        if (list == null) return;
        for (int i = 0; i < list.length; i++)
        {
            if (list.getDyn(i) is not Entity e || !IsSkillActor(e) || e.destroyed ||
                _skillActors.ContainsKey(e.HashlinkPointer) || !IsOwnedSkillSource(e)) continue;
            _skillActors.Add(e.HashlinkPointer, new SkillActor(e));
        }
    }

    private void TickSkillActors(NetNode net, string level, int branch, long now)
    {
        if (now < _sampleSkillsAt || me?._level is not { } here) return;
        _sampleSkillsAt = now + 30;
        if (now >= _scanSkillsAt)
        {
            _scanSkillsAt = now + 2500;
            FindSkills(here.entities);
            FindSkills(here.qTreeEntities);
        }
        Array.Clear(_skillVisible);
        _endedActors.Clear();
        foreach (var (ptr, actor) in _skillActors)
        {
            var e = actor.Source;
            if (e.destroyed || e._level?.HashlinkPointer != here.HashlinkPointer || !IsOwnedSkillSource(e))
            {
                _endedActors.Add(ptr);
                continue;
            }
            bool powered = actor.Powered;
            void Part(HSprite? spr, bool main = false, int saw = -1)
            {
                if (spr == null || spr.destroyed || !spr.visible || spr.parent == null ||
                    spr.groupName == null || spr.alpha < .02 || Math.Abs(spr.scaleX) < .01 || Math.Abs(spr.scaleY) < .01) return;
                int atlas = SkillLibraryId(e, spr);
                if (atlas == 7 && e is not dc.en.mob.S_ProtectorMushroom) return;
                if (!actor.Tracks.TryGetValue(spr.HashlinkPointer, out int slot))
                {
                    slot = Array.FindIndex(_skillSent, s => s.Speed == 0);
                    if (slot < 0) return;
                    actor.Tracks[spr.HashlinkPointer] = slot;
                }
                _skillVisible[slot] = true;
                static int Byte(double value) => Math.Clamp(Round(value), 0, 255);
                int pivot = Byte(spr.pivot.centerFactorX * 100 + 64) |
                    (Byte(spr.pivot.centerFactorY * 100 + 64) << 8) | (Byte(spr.alpha * 255) << 16);
                int light = main && e.nrmShader != null ? 2 : spr.getShader(dc.shader.DirLighted.Class) != null ? 1 : 0;
                var color = spr.color;
                int rgb = Byte(color.x * 255) << 16 | Byte(color.y * 255) << 8 | Byte(color.z * 255);
                var bar = main ? e.lifeBar : null;
                int hp = bar?.visible == true && bar.max > 0 ? Math.Clamp(Round(bar.lastV * 1000 / bar.max), 0, 1000) : -1;
                // The idle saws oscillate by only half a pixel. Send their base
                // height and native phase so motion continues between samples.
                double x = spr.x, y = spr.y;
                int? phase = null;
                if (saw >= 0 && e is StandardTurret turret && spr.groupName.ToString() == "flyingSaw")
                {
                    y = turret.get_shootY();
                    phase = Round(1000 * Math.IEEERemainder(here.game.ftime * .4 + saw * 3, Math.Tau));
                }
                int sx = Round(x * 256), sy = Round(y * 256);
                var style = new NetNode.SkillStyle(rgb, light, hp, (bar?.col ?? 0) & 0xffffff,
                    hp < 0 ? 0 : Math.Clamp(Round(bar!.y - spr.y), -128, 128), ReadSkillGlow(spr),
                    (sx & 255) | ((sy & 255) << 8), phase);
                var sample = new Sample(net.id, level, branch, spr.groupName.ToString(), Sample.SkillBase + slot,
                    spr.frame, Round(Math.IEEERemainder(spr.rotation, Math.Tau) * 1000),
                    Round(spr.scaleX * 100), Round(spr.scaleY * 100), FxKind.SkillPart,
                    sx >> 8, sy >> 8, atlas, powered, pivot, now, style);
                var prev = _skillSent[slot];
                if (now - prev.SampleAt < 240 && prev == (sample with
                {
                    SampleAt = prev.SampleAt,
                    Style = style with { SawPhase = prev.Style?.SawPhase }
                })) return;
                _skillSent[slot] = sample;
                net.SendWeaponFx(sample);
            }
            Part(e.spr, true);
            switch (e)
            {
                case StandardTurret t:
                    Part(t.bow);
                    if (t.saws != null)
                        for (int i = 0; i < t.saws.length; i++) Part(t.saws.getDyn(i) as HSprite, saw: i);
                    break;
                case HorizontalTurret t: Part(t.bow0); Part(t.bow1); break;
                case HeavyTurret t: Part(t.bow0); Part(t.bow1); break;
                case Cannon t: Part(t.leftCannon); Part(t.rightCannon); break;
                case CeilTurret t:
                    if (t.links != null)
                        for (int i = 0; i < t.links.length; i++) Part(t.links.getDyn(i) as HSprite);
                    break;
            }
        }
        foreach (var ptr in _endedActors) _skillActors.Remove(ptr);
        for (int i = 0; i < _skillSent.Length; i++)
        {
            if (_skillVisible[i] || _skillSent[i].Speed == 0) continue;
            net.SendWeaponFx(new(net.id, level, branch, "end", Sample.SkillBase + i, 0, 0, 0, 0, FxKind.SkillEnd));
            _skillSent[i] = default;
            foreach (var actor in _skillActors.Values)
                foreach (var pair in actor.Tracks)
                    if (pair.Value == i) { actor.Tracks.Remove(pair.Key); break; }
        }
    }

    internal object SkillProbe() => new
    {
        local = _skillActors.Values.Where(a => !a.Source.destroyed).Select(a => new
        {
            kind = a.Source.GetType().Name,
            a.Source.cx,
            a.Source.cy,
            owner = _net?.id,
            powered = a.Powered,
            parts = a.Tracks.Count,
            sawY = a.Source is StandardTurret t && t.saws != null ? Enumerable.Range(0, t.saws.length)
                .Select(i => (t.saws.getDyn(i) as HSprite)?.y).ToArray() : null,
            frames = a.Tracks.Values.Select(i => new
            {
                track = Sample.SkillBase + i,
                _skillSent[i].Id,
                frame = _skillSent[i].Inner,
                scale = _skillSent[i].OffsetY
            }).ToArray()
        }).ToArray(),
        remote = _thrownSprites.Values.Where(s => s.Sample.IsSkill).Select(s => new
        {
            s.Sample.Owner,
            track = s.Sample.Speed,
            s.Sample.Id,
            s.X,
            s.Y,
            powered = s.Sample.Hit,
            s.Sprite.frame,
            s.Sprite.visible,
            scale = s.Sprite.scaleY,
            light = s.Sample.Style?.Light,
            normals = s.Sprite.getShader(dc.shader.NormalMap.Class) != null,
            bar = s.Bar?.lastV,
            glow = ReadSkillGlow(s.Sprite),
            expected = s.Sample.Style?.Glow
        }).ToArray(),
        blasts = _receivedBlasts,
        effects = _skillEffects.ToDictionary(k => k.Key.ToString(), v => v.Value)
    };
}
