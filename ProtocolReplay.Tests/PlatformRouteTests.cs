using Xunit;
using DeadCellsMultiplayerMod.Tools;
using static DeadCellsMultiplayerMod.Tools.PlatformRoute;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class PlatformRouteTests
{
    private static PlatformRoute Map(params string[] rows) => new(rows[0].Length,rows.Length,
        string.Concat(rows).Select(c => c switch { '#' => 3, '=' => 11, 'H' => 16, _ => 0 }).ToArray());

    [Fact]
    public void UnnamedPlateFavorsDoorOneFloorBelowOverCloserDoorAlongHall()
    {
        var plate = new Cell(205, 151);
        Assert.True(PlateDistance(plate, new(206, 163)) < PlateDistance(plate, new(208, 151)));
    }

    [Fact]
    public void WalksOnLevelGroundAndCannotWalkThroughSealedWall()
    {
        var map = Map("....#..","....#..","#######");
        Assert.All(map.Plan(new(0,1),new(3,1))!,s => Assert.Equal(Move.Walk,s.Action));
        Assert.Null(map.Plan(new(0,1),new(6,1)));
        Assert.Null(map.Snap(new(-1,1),2));
    }

    [Fact]
    public void DropsThroughOneWayAndClimbsBackByChain()
    {
        var map = Map(".....",".....","##=##","..H..","..H..","..H..","..H..","..H..","#####");
        Assert.Equal(Move.Drop,Assert.Single(map.Plan(new(2,1),new(2,7))!).Action);
        var up = map.Plan(new(2,7),new(2,1));
        Assert.NotEmpty(up!);
        Assert.All(up!,s => Assert.Equal(Move.Climb,s.Action));
    }

    [Fact]
    public void UsesIntermediateStepToClearOverhang()
    {
        var map = Map("........","........",".....###","........","........","........","........","..##....","..##....","########");
        var path = map.Plan(new(0,8),new(6,1))!;
        Assert.Contains(path,s => s.To.Y==6);
        var jump = path.Single(s => s.To.Y==1 && s.Action==Move.Jump);
        Assert.Equal(Move.Jump,jump.Action);
        map.Blocked.Add((jump.From,jump.To));
        Assert.DoesNotContain(jump,map.Plan(new(0,8),new(6,1))!);
    }
}
