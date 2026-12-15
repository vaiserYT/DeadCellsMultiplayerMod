public sealed partial class NetNode
{
    // Timed visual only. No attacks, projectile spawns or damage are derived from these packets.
    internal enum EffectKind { Swing, Sparks, Dash, Whip, Impact, Fire, GroundFire, Oil, IgniteOil, FireNova, FireStream, WallHit, Projectile, ProjectileEnd, Shot, ItemCharge, ItemShine, ItemPick }
    internal readonly record struct WeaponFx(int Owner, string Level, int Branch, string Id, int Speed,
        int? Inner, int? Outer, int OffsetX, int OffsetY, EffectKind Kind = EffectKind.Swing, int X = 0, int Y = 0, int Curve = 0, bool Hit = false, int? Trail = null, long SampleAt = 0)
    {
        // Flight tracks use Trail for RGB. Once lodged, the sprite has no trail
        // and the same field carries opacity (0..100) during retrieval/fade.
        internal const int ArrowBase = 200;
        internal const int ArrowCount = 48;
        internal bool IsArrow => Kind is EffectKind.Projectile or EffectKind.ProjectileEnd && Speed >= ArrowBase;

        public string Line => $"WFX|{Owner}|{Level}|{Branch}|{Id}|{Speed}|{Inner}|{Outer}|{OffsetX}|{OffsetY}|{(int)Kind}|{X}|{Y}|{Curve}|{(Hit ? 1 : 0)}|{Trail}"
            + (SampleAt == 0 ? "" : $"|{SampleAt}");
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
            if (p.Length is not (16 or 17) || p[0] != "WFX" || !Color(p[15], out var trail) || trail is < 0 or > 0xffffff || !int.TryParse(p[1], out var id) || (forcedOwner ?? id) <= 0 ||
                !int.TryParse(p[3], out var branch) || branch < 0 ||
                p[2].Length is 0 or > 128 || p[4].Length is 0 or > 128 ||
                p[2].Any(char.IsControl) || p[4].Any(char.IsControl) ||
                !int.TryParse(p[5], out var speed) || speed is < 50 or > 10000 ||
                !Color(p[6], out var inner) || !Color(p[7], out var outer) ||
                !int.TryParse(p[8], out var x) || x is < -512 or > 512 ||
                !int.TryParse(p[9], out var y) || y is < -512 or > 512 ||
                !int.TryParse(p[10], out int k) || k < 0 || k > (int)EffectKind.ItemPick ||
                (p.Length == 17 && (k != (int)EffectKind.Projectile || !long.TryParse(p[16], out sampleAt) || sampleAt <= 0)) ||
                !int.TryParse(p[11], out int px) || px is < -512 or > 100000 ||
                !int.TryParse(p[12], out int py) || py is < -512 or > 100000 ||
                !int.TryParse(p[13], out int curve) || curve is < -256 or > 256 ||
                p[14] is not ("0" or "1")) return false;
            if ((EffectKind)k is EffectKind.Projectile or EffectKind.ProjectileEnd)
            {
                bool lodged = speed is >= ArrowBase and < ArrowBase + ArrowCount;
                if (!lodged && speed is < 100 or > 115) return false;
                if (lodged && (trail > 100 || sampleAt != 0 || p[14] != "0")) return false;
                if (inner is not (>= 0 and <= 4095) || outer is not (>= -3142 and <= 3142) ||
                    curve is < 0 or > 6) return false;
            }
            fx = new(forcedOwner ?? id, p[2], branch, p[4], speed, inner, outer, x, y, (EffectKind)k, px, py, curve, p[14] == "1", trail, sampleAt);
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
