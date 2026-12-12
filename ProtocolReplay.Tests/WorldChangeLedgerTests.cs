using DeadCellsMultiplayerMod.PortableCore;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class WorldChangeLedgerTests
{
    private static WorldChangeLedger New(int limit = 256)
    {
        var ledger = new WorldChangeLedger(limit);
        ledger.EnsureRun(1, 1);
        return ledger;
    }

    [Fact]
    public void ArrivingPlayerGetsEveryChangeOfThatLevelOnly()
    {
        var ledger = New();
        ledger.Record("A#0", "wall", 1, 2, "break");
        ledger.Record("A#0", "btn", 3, 4, "secret");
        ledger.Record("A#7", "wall", 1, 2, "break");
        Assert.Equal(2, ledger.ForLevel("A#0").Count);
        Assert.Single(ledger.ForLevel("A#7"));
        Assert.Empty(ledger.ForLevel("B#0"));
    }

    [Fact]
    public void RepeatedAnswersDoNotGrowTheLedgerAndTheLatestStateWins()
    {
        var ledger = New();
        for (var i = 0; i < 50; i++)
            ledger.Record("A#0", "trap", 1, 2, i % 2 == 0 ? "open" : "closed");
        Assert.Equal("closed", Assert.Single(ledger.ForLevel("A#0")).Action);
    }

    [Fact]
    public void LateUnlockDoesNotWeakenAnOpenDoor()
    {
        var ledger = New();
        ledger.Record("A#0", "zdoor", 1, 2, "open");
        ledger.Record("A#0", "zdoor", 1, 2, "unlock");
        Assert.Equal("open", Assert.Single(ledger.ForLevel("A#0")).Action);
    }

    [Theory]
    [InlineData(2, 1)] // new seed
    [InlineData(1, 2)] // restart on the same seed
    public void ANewRunForgetsTheOldWorld(int seed, int start)
    {
        var ledger = New();
        ledger.Record("A#0", "wall", 1, 2, "break");
        ledger.EnsureRun(1, 1);
        Assert.Single(ledger.ForLevel("A#0"));
        ledger.EnsureRun(seed, start);
        Assert.Empty(ledger.ForLevel("A#0"));
    }

    [Fact]
    public void LedgerIsBoundedPerLevel()
    {
        var ledger = New(10);
        for (var i = 0; i < 100; i++)
            ledger.Record("A#0", "wall", i, 0, "break");
        Assert.Equal(10, ledger.ForLevel("A#0").Count);
    }

    [Fact]
    public void ReconnectedPlayerNumbersAboveEverythingSentBefore()
    {
        var first = SequenceClock.Start();
        Thread.Sleep(1000);
        var sentInOneSecond = first + 240; // faster than any stream that uses it
        Assert.True(SequenceClock.Start() > sentInOneSecond);
    }
}
