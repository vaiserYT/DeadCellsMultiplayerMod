using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class RoomMobLedgerTests
{
    private static readonly RoomMobKey Key = new(1234, 4, "Archer", 52, 32, 0);
    private static readonly RoomMobFrame Wounded = new(Key, 417, 1126, 1342.5, 792, -1);

    [Fact]
    public void RestoresLatestStateOnlyForTheMatchingNativeSpawn()
    {
        var ledger = new RoomMobLedger();
        ledger.Receive((Wounded with { Life = 1100 }).Encode());
        ledger.Receive(Wounded.Encode());
        Assert.True(ledger.TryRead(Key, out var actual));
        Assert.Equal(Wounded, actual);
        Assert.False(ledger.TryRead(Key with { Branch = 3 }, out _));
        Assert.False(ledger.TryRead(Key with { Generation = 27 }, out _));
        Assert.False(ledger.TryRead(Key with { Kind = "Zombie" }, out _));
        Assert.False(ledger.TryRead(Key with { Cx = 53 }, out _));
        Assert.False(ledger.TryRead(Key with { Ordinal = 1 }, out _));
    }

    [Fact]
    public void DeathWinsOverDelayedLiveStateAndDoesNotCrossSessions()
    {
        var ledger = new RoomMobLedger();
        var dead = Wounded with { Life = 0 };
        ledger.Receive(dead.Encode());
        ledger.Receive(Wounded.Encode());
        Assert.True(ledger.TryRead(Key, out var actual));
        Assert.Equal(dead, actual);
        Assert.False(new RoomMobLedger().TryRead(Key, out _));
    }

    [Fact]
    public void RejectsWrongBranchAndHandsControlToHostOnlyOnce()
    {
        var ledger = new RoomMobLedger();
        ledger.Receive(Wounded.Encode(), senderBranch: 3);
        Assert.False(ledger.TryRead(Key, out _));
        ledger.Receive(Wounded.Encode(), senderBranch: 4);
        ledger.Claim(Key);
        ledger.Receive((Wounded with { Life = 0 }).Encode(), senderBranch: 4);
        Assert.True(ledger.TryRead(Key, out var actual));
        Assert.Equal(Wounded, actual);
    }

    [Fact]
    public void RejectsInvalidHealthCoordinatesAndUnscopedActors()
    {
        foreach (var invalid in new[] {
            Wounded with { X = double.NaN }, Wounded with { Y = double.PositiveInfinity },
            Wounded with { Life = -1 }, Wounded with { Life = 1127 },
            Wounded with { Key = Key with { Branch = 0 } },
            Wounded with { Key = Key with { Kind = "Zombie|Archer" } }
        })
            Assert.False(RoomMobFrame.TryDecode(invalid.Encode(), out _));
    }
}
