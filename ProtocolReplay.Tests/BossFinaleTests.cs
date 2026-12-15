using DeadCellsMultiplayerMod.Mobs.Bosses;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class BossFinaleTests
{
    [Theory]
    [InlineData("Queen", "QueenDefeated", 1, true)]
    [InlineData("Queen", "EndQueenPreSmash", 1, true)]
    [InlineData("Queen", "FakeHeroDeath", 1, false)]
    [InlineData("Queen", "QueenDefeated", 0, false)]
    [InlineData("Queen", "QueenDefeated", 42, false)]
    [InlineData("Beholder", "BeholderDeath", 1, true)]
    [InlineData("Collector", "EndCollectorPreSmash", 1, true)]
    [InlineData("TimeKeeper", "GameCinematic", 1, true)]
    [InlineData("KingsHand", "GameCinematic", 1, true)]
    [InlineData("Behemoth", "GameCinematic", 1, true)]
    [InlineData("GardenerBoss", "GameCinematic", 1, true)]
    [InlineData("MamaTick", "GameCinematic", 1, true)]
    [InlineData("Dooku", "FakeKillDooku", 1, false)]
    [InlineData("Giant", "GameCinematic", 1, false)]
    public void OnlyLethalScriptsStartAPreDeathReplay(string type, string scene, int hp, bool expected)
        => Assert.Equal(expected, BossFinaleSync.IsFinale(type, scene, hp));

    [Theory]
    [InlineData("bb:1.bf:1.bp:2", true)]
    [InlineData("bb:1.bf:1", true)]
    [InlineData("bb:1.bf:10", false)]
    [InlineData("bb:1.abf:1", false)]
    [InlineData("bb:1.bp:1", false)]
    public void AcceptOnlyExactFinaleToken(string payload, bool expected)
        => Assert.Equal(expected, BossFinaleSync.HasMarker(payload));
}
