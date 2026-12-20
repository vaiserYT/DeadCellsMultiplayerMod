using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class FusionTests
{
    [Theory]
    [InlineData(1, 59, 55)]
    [InlineData(58, 0, 4)]
    public void AltarIsOnTheExitWalkwayInEitherDirection(int start, int exit, int expected)
    {
        var cells = new int[60 * 5];
        Array.Fill(cells, 1, 60 * 4, 60);
        var site = FusionAltar.Find(cells, 60, 5, start, 3, exit, [(30, 15)]);
        Assert.Equal(new FusionAltar(expected, 3), site);
    }

    [Fact]
    public void AltarFitsBetweenPassageDoorAndExit()
    {
        var cells = new int[150 * 32];
        Array.Fill(cells, 1, 150 * 30, 150);
        Assert.Equal(new FusionAltar(136, 29), FusionAltar.Find(cells, 150, 32, 33, 29, 140,
            [(113, 15), (132, 4), (140, 4)], 29));
    }

    [Fact]
    public void ShortSewerEntranceUsesTheLowerCorridor()
    {
        var cells = new int[60 * 12];
        Array.Fill(cells, 1, 60 * 4, 8);
        Array.Fill(cells, 1, 60 * 11, 60);
        Assert.Equal(new FusionAltar(54, 10), FusionAltar.Find(cells, 60, 12, 4, 3, 58, [(4, 6), (37, 15)], 10));
    }

    [Fact]
    public void AltarAvoidsCorpsePileAndOtherInteractionsEvenOnShortPlatforms()
    {
        var cells = new int[60 * 5];
        Array.Fill(cells, 8, 60 * 4, 60);
        Assert.Equal(new FusionAltar(36, 3), FusionAltar.Find(cells, 60, 5, 1, 3, 59, [(12, 15), (51, 15)]));
        Array.Clear(cells, 60 * 4 + 25, 35);
        Assert.Null(FusionAltar.Find(cells, 60, 5, 1, 3, 59, [(12, 15)]));
    }

    private static readonly DropItemData Sword = new("QuickSword", false, 4, 0, ["Bleed"], []);
    private static readonly DropItemData Skill = new("FastGrenade", true, 2, 1, [], []);
    private static readonly DropItemData?[] Pool = [Sword, null, Skill, null, Sword, null, Skill, null];

    [Fact]
    public void SharedBuildUsesBothInventoriesWithoutDuplicatingItems()
    {
        var plan = FusionPlan.Default(Pool);
        Assert.Equal(new[] { 0, 4, 2, 6 }, plan.Slots);
        var swapped = plan.Cycle(0, 1, Pool);
        Assert.Equal(new[] { 4, 0, 2, 6 }, swapped.Slots);
        Assert.False(swapped.Same(plan));
        Assert.True(swapped.Cycle(4, 1, Pool).Swap);
        Assert.False(new FusionPlan(false, [0, 0, 2, 6]).Valid);
        Assert.False(new FusionPlan(false, [2, 0, -1, -1]).Valid);
        Assert.False(new FusionPlan(false, [0, 1, 2, 6]).Available(Pool));
    }

    [Fact]
    public void OffersAreDirectedAndHaveTypedSlots()
    {
        var msg = new TeamMessage("offer", Guid.NewGuid(), 99, 2, "T_Greenhouse", 1, 1, 1,
            Fusion: new(Gear: [Sword, null, Skill, null]));
        Assert.Equal(1, TeamMessage.Decode(msg.Encode(), 1)!.From);
        foreach (var bad in new[] {
            msg with { To=0 }, msg with { Fusion=new([Skill,null,null,null]) },
            msg with { Fusion=new([Sword]) }, msg with { Item=Sword },
            msg with { Op="bond",Fusion=new(Hp:200, Max:100) },
            msg with { Op="bond",Fusion=new(Hp:50, Max:100, Buttons:16) },
            msg with { Op="build",Fusion=new(Plan:new(false,[0,0,2,3])) }
        }) Assert.Null(TeamMessage.Decode(bad.Encode(), 1));
    }

    [Theory]
    [InlineData(150, 300, 100, 50)]
    [InlineData(150, 300, 200, 100)]
    [InlineData(1, 300, 100, 1)]
    public void BothPlayersKeepTheRemainingFraction(int hp, int total, int own, int result) =>
        Assert.Equal(result, FusionPlan.SplitLife(hp, total, own));
}
