using DeadCellsMultiplayerMod.Ghost.Rendering;
using Xunit;
using Spot = DeadCellsMultiplayerMod.Ghost.Rendering.CinematicSpacing.Spot;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class CinematicSpacingTests
{
    [Theory]
    [InlineData(1, 2, 100, 148)]
    [InlineData(1, 2, 98, 148)]
    [InlineData(2, 1, 102, 52)]
    [InlineData(2, 1, 130, 148)]
    [InlineData(1, 2, 80, 52)]
    [InlineData(1, 2, 167, 167)]
    public void PreservesOrderAndIgnoresSmallJitter(int local, int remote, int x, int expected)
    {
        Assert.Equal(expected, CinematicSpacing.Place(new(remote, x, 99.8), [new(local, 100, 100)], 0, 200));
    }

    [Fact]
    public void AnotherFloorDoesNotMoveTheActor()
    {
        Assert.Equal(100, CinematicSpacing.Place(new(2, 100, 52), [new(1, 100, 100)], 0, 200));
    }

    [Theory]
    [InlineData(0, 111, 52)]
    [InlineData(90, 135, 132)]
    [InlineData(82, 120, 100)]
    public void TriesOtherSideThenSmallerGapsWithoutCrossingEdges(int min, int max, int expected)
    {
        Assert.Equal(expected, CinematicSpacing.Place(new(2, 100, 100), [new(1, 100, 100)], min, max));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void AllFourCanShareAScriptedMark(int local)
    {
        List<Spot> taken = [new(local, 240, 120)];
        for (int id = 1; id <= 4; id++)
        {
            if (id == local) continue;
            var actor = new Spot(id, 240, 120);
            var x = CinematicSpacing.Place(actor, taken.ToArray(), 96, 384);
            Assert.All(taken, other => Assert.True(Math.Abs(x - other.X) >= CinematicSpacing.Gap));
            taken.Add(actor with { X = x });
        }
        Assert.Equal(240, taken[0].X);
    }
}
