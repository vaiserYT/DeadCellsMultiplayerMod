using DeadCellsMultiplayerMod.PortableCore;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class MobCombatTests
{
    [Fact]
    public void ReliableHealthAfterNewerMovePreservesMotionAndPredictionClock()
    {
        var move = new ClientMobState(500, 90, -1, 90, 100, "run", "old",
            time: 107, dx: 2, dy: 3, receivedFrame: 615,
            forcePositionSnap: true, forceVerticalPositionSnap: true);
        var merged = move.WithHealth(50, 110, "new");
        Assert.Equal((50, 110, "new"), (merged.Life, merged.MaxLife, merged.StatePayload));
        Assert.Equal((500d, 90d, -1, "run"), (merged.X, merged.Y, merged.Dir, merged.AnimPayload));
        Assert.Equal((107d, 2d, 3d, 615d), (merged.Time, merged.Dx, merged.Dy, merged.ReceivedFrame));
        Assert.True(merged.ForcePositionSnap && merged.ForceVerticalPositionSnap);
        var hit = merged.WithHealth(0, 0);
        Assert.Equal((0, 110, "new"), (hit.Life, hit.MaxLife, hit.StatePayload));
        Assert.Empty(hit.WithHealth(0, 110, "").StatePayload);
    }

    [Theory]
    [InlineData(3752, 3751, true, 3752)]
    [InlineData(412163, 412162, true, 412163)]
    [InlineData(412163, 412162, false, 412162)]
    [InlineData(3752, 3751, false, 3751)]
    [InlineData(3753, 3751, true, 3751)]
    [InlineData(12, 3751, true, 12)]
    [InlineData(-120, 3751, true, 0)]
    [InlineData(int.MaxValue, int.MaxValue, true, int.MaxValue)]
    public void PreserveNativeRoundingOnlyFromHost(int hp, int max, bool fromHost, int result)
    {
        Assert.Equal(result, ClientMobState.ReplicaLife(hp, max, fromHost));
    }

    [Fact]
    public void DeathSurvivesRebuildButNotLevelChangeOrReconnectToSameSeed()
    {
        var ledger = new MobLifecycleLedger();
        ledger.BeginGeneration(35);
        ledger.MarkDead(35, 1);
        ledger.BeginGeneration(35);
        Assert.True(ledger.IsDead(35, 1));
        ledger.BeginGeneration(36);
        ledger.BeginGeneration(35);
        Assert.False(ledger.IsDead(35, 1));
        ledger.MarkDead(35, 1);
        ledger.Clear();
        ledger.BeginGeneration(35);
        Assert.False(ledger.IsDead(35, 1));
    }
}
