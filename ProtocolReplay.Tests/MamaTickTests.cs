using DeadCellsMultiplayerMod.Mobs.Bosses;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class MamaTickTests
{
    [Theory]
    [InlineData(1, 0, 0, 6100, 16440, 0, 0, 0)]
    [InlineData(-1, 1, 960, 240, 15930, 720, 15450, 240)]
    [InlineData(1, 1, -960, 240, 11633, 0, 12113, 240)]
    public void AnchorsRoundTripWithoutSplittingBossState(int dir, int side, int ox, int oy, int lx, int ly, int rx, int ry)
    {
        var pose = new MamaTickPose(dir, side, ox, oy, lx, ly, rx, ry);
        var encoded = pose.Encode();
        Assert.DoesNotContain('.', encoded);
        Assert.True(MamaTickPose.TryParse(encoded, out var result));
        Assert.Equal(pose, result);
    }

    [Theory]
    [InlineData("1:1:960:240:15930:720:15450")]
    [InlineData("0:1:960:240:15930:720:15450:240")]
    [InlineData("1:2:960:240:15930:720:15450:240")]
    [InlineData("1:1:960:240:NaN:720:15450:240")]
    [InlineData("1:1:960:240:15930:720:15450:2147483647")]
    public void MalformedAnchorsAreRejected(string value) =>
        Assert.False(MamaTickPose.TryParse(value, out _));

    [Theory]
    [InlineData(null)]
    [InlineData("mt:24:24:1:1:-1:1:960:240:15930:0:15450:240")]
    public void OptionalChargeKeepsExistingAttackFields(string? cue)
    {
        var packet = "attack|%40oldprep%3Aslash%203|0|0|0|0|2|-1|45" + (cue == null ? "" : "|" + cue);
        Assert.True(NetNode.TryParseMobAttackEvent(packet, 46, 1120, 936, 1, "MamaTick", 3, out var attack));
        Assert.Equal("@oldprep:slash 3", attack.SkillId);
        Assert.Equal(45, attack.AttackSeq);
        Assert.Equal(-1, attack.Dir);
        Assert.Equal(2, attack.TargetUserId);
        Assert.Equal(cue, attack.BossCue);
    }
}
