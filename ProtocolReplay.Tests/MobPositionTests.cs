using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class MobPositionTests
{
    // A stream of unlabelled host samples must work without reading a game proxy.
    private static bool Snap(double dx, double dy, string? animation, bool pending = false, double frame = 11)
    {
        var previous = new ClientMobState(2056, 1104, 1, 10, 10, "blink", "",
            receivedFrame: 10, forcePositionSnap: pending);
        return MobReplication.ShouldForceClientMobPositionSnap(null!, true, previous,
            frame, previous.X + dx, previous.Y + dy, animation);
    }

    [Theory]
    [InlineData(4, 0, "atkA~0~1", false)]
    [InlineData(-3, 15, "fall~0~1", false)]
    [InlineData(-95, 0, "atkB~0~1", false)]
    [InlineData(0, 120, null, false)]
    [InlineData(-96, 0, null, true)]
    [InlineData(150, 35, "run", true)]
    [InlineData(160, 160, null, true)]
    public void UnlabelledMotionUsesOnlyTheHostPath(double dx, double dy, string? animation, bool expected)
    {
        Assert.Equal(expected, Snap(dx, dy, animation));
    }

    [Fact]
    public void OnlyTheSameReceiveFrameCanCarryAnUnconsumedBlink()
    {
        Assert.True(Snap(2, 0, null, pending: true, frame: 10));
        Assert.False(Snap(2, 0, null, pending: true, frame: 11));
        Assert.False(Snap(double.NaN, 0, null, pending: true, frame: 10));
    }

    [Fact]
    public void DashCannotOutrunTheCorrectionOrReversePastItsTarget()
    {
        Assert.Equal(110, MobReplication.LimitDivergingDash(100, 81, 91, 181));
        Assert.Equal(90, MobReplication.LimitDivergingDash(100, 119, 109, 19));
        Assert.Equal(181, MobReplication.LimitDivergingDash(100, 81, 178, 181));
        Assert.Equal(91, MobReplication.LimitDivergingDash(100, 81, 91, 97));
        Assert.Equal(129, MobReplication.LimitDivergingDash(100, 119, 129, 181));
        Assert.Equal(91, MobReplication.LimitDivergingDash(400, 81, 91, 181));
    }

    [Fact]
    public void AStationaryHostStillCorrectsALocalDashGradually()
    {
        var gap = 104.08;
        for (int i = 0; i < 10; i++)
        {
            double step = MobReplication.GroundedCorrectionLimit(gap, 0, true);
            Assert.InRange(step, 2.25, 10);
            gap -= step;
        }
        Assert.InRange(gap, 0, 24);
        Assert.Equal(2.25, MobReplication.GroundedCorrectionLimit(6, 0, true));
        Assert.Equal(2.25, MobReplication.GroundedCorrectionLimit(100, 0, false));
    }
}
