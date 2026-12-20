using System.Globalization;
using dc.en.mob.boss;

namespace DeadCellsMultiplayerMod.Mobs.Bosses;

// The eye is a Mob, but the two Spine arms keep their own world anchors. Moving
// the eye after goToSide() does not move either arm. The snapshot delimiter is a
// dot, so use fixed-point pixels, including for negative sprite offsets.
internal readonly record struct MamaTickPose(int Dir, int Side, int OffsetX, int OffsetY,
    int LeftX, int LeftY, int RightX, int RightY)
{
    private static int Pack(double v) => (int)Math.Round(v * 10);

    internal static MamaTickPose? Capture(MamaTick boss) =>
        boss.leftArm is { } left && boss.rightArm is { } right
            ? new(boss.dir, boss.isOnSide ? 1 : 0, Pack(boss.sprOffsetX), Pack(boss.sprOffsetY),
                  Pack(left.rx), Pack(left.ry), Pack(right.rx), Pack(right.ry))
            : null;

    internal string Encode() => FormattableString.Invariant(
        $"{Dir}:{Side}:{OffsetX}:{OffsetY}:{LeftX}:{LeftY}:{RightX}:{RightY}");

    internal static bool TryParse(string? value, out MamaTickPose pose)
    {
        pose = default;
        if (value is not { Length: > 0 and <= 96 }) return false;
        var fields = value.Split(':');
        if (fields.Length != 8) return false;
        Span<int> v = stackalloc int[8];
        for (int i = 0; i < v.Length; i++)
            if (!int.TryParse(fields[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v[i]) ||
                v[i] is < -1000000 or > 1000000) return false;
        if (v[0] is not (-1 or 1) || v[1] is not (0 or 1) ||
            Math.Abs(v[2]) > 10000 || Math.Abs(v[3]) > 10000 ||
            Math.Abs(v[5]) > 10000 || Math.Abs(v[7]) > 10000) return false;
        pose = new(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7]);
        return true;
    }

    internal void Apply(MamaTick boss)
    {
        if (boss.destroyed || boss.leftArm is not { } left || boss.rightArm is not { } right) return;
        boss.dir = Dir;
        boss.isOnSide = Side != 0;
        boss.sprOffsetX = OffsetX / 10d;
        boss.sprOffsetY = OffsetY / 10d;
        left.rx = LeftX / 10d;
        left.ry = LeftY / 10d;
        right.rx = RightX / 10d;
        right.ry = RightY / 10d;
    }
}
