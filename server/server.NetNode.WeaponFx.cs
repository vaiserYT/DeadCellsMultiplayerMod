public sealed partial class NetNode
{
    // Timed visual only. No attacks, projectile spawns or damage are derived from these packets.
    internal enum EffectKind { Swing, Sparks, Dash, Whip, Impact, Fire, GroundFire, Oil, IgniteOil, FireNova, FireStream, WallHit, Projectile, ProjectileEnd, Shot, ItemCharge, ItemShine, ItemPick,
        SkillPart, SkillEnd, Blast, MinorBlast, FrostNova, OilNova, RootNova, ElectricNova,
        Smoke, SmokeShort, Dirt, HolyFire, IceBurst, TurretFlash, TurretFlame, TurretSpark, TurretSnap,
        PowerLink, PowerLost, TeslaArc, TeslaArea, PetSpawn, PetTrail, PetBuff, PetAlert, MushroomCharge,
        PetSwing, CatFury, DeployBreak, WormTrail, WormAttack, ChickenDeath }
    internal readonly record struct SkillStyle(int Tint, int Light, int Life, int Color, int BarY,
        WeaponGlow? Glow = null, int Fraction = 0, int? SawPhase = null)
    {
        internal double X => (Fraction & 255) / 256.0;
        internal double Y(double frames) => (Fraction >> 8) / 256.0 +
            (SawPhase is int phase ? .5 * Math.Cos(phase / 1000.0 + frames * .4) : 0);
    }
    internal readonly record struct WeaponFx(int Owner, string Level, int Branch, string Id, int Speed,
        int? Inner, int? Outer, int OffsetX, int OffsetY, EffectKind Kind = EffectKind.Swing, int X = 0, int Y = 0, int Curve = 0, bool Hit = false, int? Trail = null, long SampleAt = 0, SkillStyle? Style = null)
    {
        // Flight tracks use Trail for RGB. Once lodged, the sprite has no trail
        // and the same field carries opacity (0..100) during retrieval/fade.
        internal const int ArrowBase = 200;
        internal const int ArrowCount = 48;
        internal const int SkillBase = 300;
        internal const int SkillCount = 48;
        internal bool IsSkill => Kind is EffectKind.SkillPart or EffectKind.SkillEnd;
        internal bool IsArrow => Kind is EffectKind.Projectile or EffectKind.ProjectileEnd && Speed >= ArrowBase;

        public string Line => $"WFX|{Owner}|{Level}|{Branch}|{Id}|{Speed}|{Inner}|{Outer}|{OffsetX}|{OffsetY}|{(int)Kind}|{X}|{Y}|{Curve}|{(Hit ? 1 : 0)}|{Trail}"
            + (SampleAt == 0 ? "" : $"|{SampleAt}")
            + (Style is { } s ? $"|{s.Tint}|{s.Light}|{s.Life}|{s.Color}|{s.BarY}|{s.Glow?.Encode()}|{s.Fraction}|{s.SawPhase}" : "");
        private static bool Color(string s, out int? value)
        {
            value = null;
            if (s.Length == 0) return true;
            if (!int.TryParse(s, out int c)) return false;
            value = c;
            return true;
        }

        internal static bool TryRead(string line, int? forcedOwner, out WeaponFx fx)
        {
            fx = default;
            if (line.Length > 380) return false;
            var p = line.Split('|');
            long sampleAt = 0;
            if (p.Length is not (16 or 17 or 25) || p[0] != "WFX" || !Color(p[15], out var trail) || trail is < 0 or > 0xffffff || !int.TryParse(p[1], out var id) || (forcedOwner ?? id) <= 0 ||
                !int.TryParse(p[3], out var branch) || branch < 0 ||
                p[2].Length is 0 or > 128 || p[4].Length is 0 or > 128 ||
                p[2].Any(char.IsControl) || p[4].Any(char.IsControl) ||
                !int.TryParse(p[5], out var speed) || speed is < 50 or > 10000 ||
                !Color(p[6], out var inner) || !Color(p[7], out var outer) ||
                !int.TryParse(p[8], out var x) || x is < -512 or > 512 ||
                !int.TryParse(p[9], out var y) || y is < -512 or > 512 ||
                !int.TryParse(p[10], out int k) || k < 0 || k > (int)EffectKind.ChickenDeath ||
                (p.Length >= 17 && ((EffectKind)k is not (EffectKind.Projectile or EffectKind.SkillPart) || !long.TryParse(p[16], out sampleAt) || sampleAt <= 0)) ||
                !int.TryParse(p[11], out int px) || px is < -512 or > 100000 ||
                !int.TryParse(p[12], out int py) || py is < -512 or > 100000 ||
                !int.TryParse(p[13], out int curve) || curve is < -256 or > 256 ||
                p[14] is not ("0" or "1")) return false;
            SkillStyle? style = null;
            if (p.Length == 25)
            {
                if ((EffectKind)k != EffectKind.SkillPart ||
                    !int.TryParse(p[17],out int tint) || tint is < 0 or > 0xffffff ||
                    !int.TryParse(p[18],out int light) || light is < 0 or > 2 ||
                    !int.TryParse(p[19],out int hp) || hp is < -1 or > 1000 ||
                    !int.TryParse(p[20],out int bar) || bar is < 0 or > 0xffffff ||
                    !int.TryParse(p[21],out int dy) || dy is < -128 or > 128) return false;
                WeaponGlow? glow = null;
                if (p[22].Length > 0)
                {
                    if (!WeaponGlow.TryRead(p[22],out var key)) return false;
                    glow = key;
                }
                if (!int.TryParse(p[23],out int fraction) || fraction is < 0 or > 65535 ||
                    !Color(p[24],out var phase) || phase is < -3142 or > 3142 ||
                    phase.HasValue && p[4] != "flyingSaw") return false;
                style = new(tint,light,hp,bar,dy,glow,fraction,phase);
            }
            if ((EffectKind)k is EffectKind.SkillPart or EffectKind.SkillEnd)
            {
                if (speed is < SkillBase or >= SkillBase + SkillCount || curve is < 0 or > 11 ||
                    inner is not (>= 0 and <= 4095) || outer is not (>= -3142 and <= 3142)) return false;
                if ((EffectKind)k == EffectKind.SkillPart && (trail == null || sampleAt == 0 || x == 0 || y == 0)) return false;
            }
            else if ((EffectKind)k is >= EffectKind.Blast)
            {
                if ((EffectKind)k == EffectKind.PetSwing && speed is < SkillBase or >= SkillBase+SkillCount) return false;
                if (((EffectKind)k <= EffectKind.HolyFire && x is < 1 or > 480) || inner is not (>= 0 and <= 0xffffff) ||
                    outer is not (>= 0 and <= 0xffffff)) return false;
            }
            else if ((EffectKind)k is EffectKind.Projectile or EffectKind.ProjectileEnd)
            {
                bool lodged = speed is >= ArrowBase and < ArrowBase + ArrowCount;
                if (!lodged && speed is < 100 or > 115) return false;
                if (lodged && (trail > 100 || sampleAt != 0 || p[14] != "0")) return false;
                if (inner is not (>= 0 and <= 4095) || outer is not (>= -3142 and <= 3142) ||
                    curve is < 0 or > 6) return false;
            }
            fx = new(forcedOwner ?? id, p[2], branch, p[4], speed, inner, outer, x, y, (EffectKind)k, px, py, curve, p[14] == "1", trail, sampleAt, style);
            return true;
        }
    }

    private readonly Queue<(WeaponFx Effect, long At)> _weaponFx = new();

    internal void SendWeaponFx(WeaponFx fx)
    {
        if (ID > 0 && HasAnyConnection() && WeaponFx.TryRead(fx.Line, ID, out var checkedFx))
            SendRaw(checkedFx.Line);
    }

    internal bool TakeWeaponFx(out WeaponFx fx, out long receivedAt)
    {
        lock (_sync)
        {
            while (_weaponFx.TryDequeue(out var pending))
            {
                if (Environment.TickCount64 - pending.At > 350 || !_remotes.ContainsKey(pending.Effect.Owner))
                    continue;
                fx = pending.Effect;
                receivedAt = pending.At;
                return true;
            }
        }
        fx = default;
        receivedAt = 0;
        return false;
    }
}
