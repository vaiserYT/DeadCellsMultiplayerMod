using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class WorldResumeTests
{
    [Theory]
    [InlineData("0||SewerShort,PrisonCourtyard")]
    [InlineData("1|PrisonCourtyard|")]
    [InlineData("1|SewerShort|Cliff")]
    [InlineData("0||")]
    public void BiomeChoiceRoundTripsIncludingClearedLists(string wire)
    {
        var fields = wire.Split('|');
        Assert.True(CursedBiomes.TryParse(fields[0], fields[1], fields[2], out var state));
        Assert.Equal(wire, state.Encode());
    }

    [Theory]
    [InlineData("-1", "", "")]
    [InlineData("1", "SewerShort|Cliff", "")]
    [InlineData("2", "", "SewerShort,,Cliff")]
    [InlineData("2", "", "\nGEN")]
    public void RejectsInvalidChoice(string count, string current, string next) =>
        Assert.False(CursedBiomes.TryParse(count, current, next, out _));

    [Fact]
    public void SnapshotBelongsOnlyToNewPeerJoiningLiveWorld()
    {
        Assert.False(new NetNode.LiveJoin(false).TryClaim("NewGame"));
        Assert.False(new NetNode.LiveJoin(true).TryClaim("BossRush"));
        var first = new NetNode.LiveJoin(true);
        Assert.True(first.TryClaim(null)); // Continue has no seed/launch descriptor.
        Assert.False(first.TryClaim(null));
        first.Retry();
        Assert.True(first.TryClaim(null));
        Assert.True(new NetNode.LiveJoin(true).TryClaim("NewGame"));
    }
}
