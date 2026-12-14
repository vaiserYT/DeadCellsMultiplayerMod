namespace DeadCellsMultiplayerMod;

internal readonly record struct ProjectileMotion(double Vx, double Vy)
{
    internal static ProjectileMotion From(NetNode.WeaponFx last, NetNode.WeaponFx next)
    {
        long dt = next.SampleAt - last.SampleAt;
        if (last.SampleAt == 0 || dt is < 8 or > 90) return default;
        double vx = (next.X - last.X) / (double)dt, vy = (next.Y - last.Y) / (double)dt;
        return vx*vx + vy*vy > 16 ? default : new(vx, vy);
    }

    internal (double X, double Y) Position(int x, int y, long age)
    {
        // Stop after one missing update. Never keep flying through a wall on packet loss.
        double dt = Math.Clamp(age, 0, 36);
        return (x + Vx * dt, y + Vy * dt);
    }
}
