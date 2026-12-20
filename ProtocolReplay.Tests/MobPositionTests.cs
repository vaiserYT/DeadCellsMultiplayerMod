using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using DeadCellsMultiplayerMod.Mobs.Bosses;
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

    [Theory]
    [InlineData(true, 8, 0, 0, true)]
    [InlineData(true, 8, 2, 0, false)]
    [InlineData(true, 8, 0, 0.2, false)]
    [InlineData(false, 8, 12, 0.2, true)]
    [InlineData(false, 0.1, 0, 0, false)]
    [InlineData(false, 96, 0, 0, false)]
    [InlineData(false, double.NaN, 0, 0, false)]
    public void SleepingCorrectionsRespectFloorsAndLeaveLargeDriftToRecovery(
        bool gravity, double x, double y, double vy, bool allowed)
    {
        Assert.Equal(allowed, MobReplication.CanFollowSleepingSample(gravity, x, y, vy));
    }

    [Fact]
    public void LargeDriftNeedsMultipleFreshSamplesAndResetsAfterRecovery()
    {
        var window = new MobReplication.DriftWindow();
        Assert.False(window.Observe(100, 270, 0));
        Assert.False(window.Observe(100, 270, 0));
        Assert.False(window.Observe(90, 270, 0));
        Assert.False(window.Observe(124, 275, 0));
        Assert.True(window.Observe(126, 290, 0));
        Assert.False(window.Observe(127, 290, 0));
        Assert.False(window.Observe(129, 5, 0));
        Assert.False(window.Observe(175, 0, 120));
        Assert.False(window.Observe(300, 0, 140));
        Assert.False(window.Observe(305, 0, 150));
        Assert.False(window.Observe(307, double.NaN, 150));
        Assert.False(window.Observe(340, 0, 130));
    }

    [Theory]
    [InlineData("pt:0", 0)]
    [InlineData("27.11.pt:2.el:1", 2)]
    [InlineData("pt:1", 1)]
    [InlineData("el:1.bt:2", -1)]
    [InlineData("xpt:1", -1)]
    [InlineData("pt:-1", -1)]
    [InlineData("pt:9x", -1)]
    public void PlayerTargetIsAnExplicitStateToken(string payload, int expected)
    {
        Assert.Equal(expected >= 0, MobReplication.TryReadPlayerTarget(payload, out int player));
        if (expected >= 0) Assert.Equal(expected, player);
    }

    [Fact]
    public void BossTargetIncludingClearCanBeRecoveredFromRepeatedKeyframe()
    {
        Assert.True(MobReplication.TryReadPlayerTarget("bb:1.bt:2.bp:3", out var target, boss: true));
        Assert.Equal(2, target);
        Assert.True(MobReplication.TryReadPlayerTarget("bb:1.bt:0", out target, boss: true));
        Assert.Equal(0, target);
        Assert.False(MobReplication.TryReadPlayerTarget("pt:2", out _, boss: true));
    }

    [Fact]
    public void ReorderedMovementCannotEvictNewerSampleOrMixGenerations()
    {
        var queue = new NetNode.LatestValueQueue<(int, int), NetNode.MobMoveSnapshot>(8, NetNode.CanReplaceMove);
        void Add(int generation, double frame, int x) =>
            queue.Upsert((generation, 12), new NetNode.MobMoveSnapshot(12, x, 0, 1, "", generation, frame));
        Add(1, 50, 10);
        Add(1, 75, 25);
        Add(1, 65, 15);
        Add(1, double.NaN, 42);
        Add(1, 0, 43);
        Add(2, 0, 33);
        Add(2, 0, 35);
        Assert.True(queue.TryConsume(out var moves));
        Assert.Equal(2, moves.Count);
        Assert.Equal(25, moves[0].X);
        Assert.Equal(35, moves[1].X);
        NetNode.ReleaseConsumedList(moves);
    }

    [Theory]
    [InlineData(300, 10, false)]
    [InlineData(500, 370, false)]
    [InlineData(500, 40, true)]
    [InlineData(double.NaN, 10, false)]
    public void BossOnlyTransfersWhenCurrentPlayerIsDistantAndAnotherIsClearlyCloser(
        double current, double nearest, bool transfer)
        => Assert.Equal(transfer, MobAi.ShouldTransferBossAggro(current, nearest));

    [Theory]
    [InlineData("bb:1.gi:16", 16)]
    [InlineData("bb:1.gi:37.bp:3", 37)]
    [InlineData("bb:1.gi:64", 64)]
    [InlineData("bb:1.gi:128", 128)]
    [InlineData("bb:1.gi:40", -1)]
    [InlineData("bb:1.gi:65", -1)]
    [InlineData("bb:1.gi:-1", -1)]
    [InlineData("bb:1.gi:256", -1)]
    [InlineData("bb:1.notgi:32", -1)]
    public void GiantPoseRejectsMixedCinematicsAndInvalidEyes(string payload, int expected)
    {
        var valid = GiantArenaSync.TryParse(payload, out var pose);
        Assert.Equal(expected, valid ? (int)pose : -1);
    }

    [Fact]
    public void GiantAttackNeedsACompleteNativeGrid()
    {
        Assert.True(GiantArenaSync.ValidPattern(new string('1', 13 * 5)));
        Assert.True(GiantArenaSync.ValidPattern(new string('0', 14 * 5)));
        Assert.False(GiantArenaSync.ValidPattern(new string('0', 64)));
        Assert.False(GiantArenaSync.ValidPattern(new string('1', 69) + "x"));
        Assert.False(GiantArenaSync.ValidPattern(""));
    }
}
