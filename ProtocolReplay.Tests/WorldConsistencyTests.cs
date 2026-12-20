using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class WorldConsistencyTests
{
    private static readonly WorldBaseline Host = new(504, 172, -1, 2, 3, -4, 5, 3, 15, 5, 3, 2, 0);
    private static readonly NetNode.MobRegistryEntry Rat = new(17, 42, "Rat|Rat", 96, 120, 4, 5);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RegistryPreservesFullAndEmptySnapshots(bool populated)
    {
        var expected = new WorldStamp(123, populated ? 1 : 0, Host);
        var line = MobWireCodec.BuildMobRegistryLine(42, populated ? [Rat] : [], expected);
        Assert.True(NetNode.TryParseMobRegistryPayload(line.TrimEnd()["MOBREG|".Length..],
            out var entries, out var generation, out var stamp));
        Assert.Equal(42, generation);
        Assert.Equal(expected, stamp);
        Assert.True(expected.Complete(entries, generation));
        if (populated) Assert.Equal("Rat|Rat", Assert.Single(entries).Type);
    }

    [Fact]
    public void MissingOrTruncatedTrailerDoesNotCertifyAbsence()
    {
        const string row = "42|17,Rat,1,2,4,5";
        var stamp = new WorldStamp(12, 2, Host);
        foreach (var end in new[] { "", ";~wc1:12:", ";" + stamp.Encode(), ";bad;" + stamp.Encode() })
        {
            Assert.True(NetNode.TryParseMobRegistryPayload(row + end, out var entries, out var gen, out var parsed));
            Assert.Single(entries);
            Assert.False(parsed?.Complete(entries, gen) == true);
        }
    }

    [Fact]
    public void UnsafeRowsCannotConfirmAnExtra()
    {
        var stamp = new WorldStamp(4, 1, Host);
        Assert.False(stamp.Complete([Rat], 41));
        Assert.False(stamp.Complete([new(17, 42, "Rat", 0, 0)], 42));
        Assert.False(stamp.Complete([new(17, 42, "Rat", double.NaN, 0, 1, 2)], 42));
        Assert.False(stamp.Complete([new(0, 42, "Rat", 0, 0, 1, 2)], 42));
        Assert.False((stamp with { Count = 2 }).Complete([Rat, Rat], 42));
        Assert.False(WorldStamp.TryRead((stamp with { Count = 8193 }).Encode(), out _));
        Assert.False(WorldStamp.TryRead((stamp with { Sequence = 0 }).Encode(), out _));
    }

    [Fact]
    public void ConfirmationRequiresConsecutiveReportsOfTheSameWorld()
    {
        var stamp = new WorldStamp(8, 35, Host);
        Assert.True(stamp.Confirms(new WorldStamp(7, 36, Host)));
        Assert.False(stamp.Confirms(null));
        Assert.False(stamp.Confirms(stamp));
        Assert.False(stamp.Confirms(stamp with { Sequence = 6 }));
        Assert.False(stamp.Confirms(stamp with { Sequence = 9 }));
        Assert.False(stamp.Confirms(new WorldStamp(7, 35, Host with { Rooms = 17 })));
    }

    [Fact]
    public void NeverPruneForProfileDifferencesOrIncompatibleWorlds()
    {
        var guest = Host with { Objects = 71, Enemies = 85 };
        Assert.True(guest.OnlyEnemiesAndObjectsDiffer(Host));
        Assert.Equal("enemies", guest.FirstDifference(Host));
        Assert.False(Host.OnlyEnemiesAndObjectsDiffer(Host with { Objects = 17 }));
        Assert.Equal("objects", Host.FirstDifference(Host with { Objects = 17 }));
        foreach (var other in new[] { Host with { Rooms = 7 }, Host with { Cells = 0 },
            Host with { Exits = 7 }, Host with { BossCells = 0 }, Host with { Dlc = 0 },
            Host with { LifeTier = 0 }, Host with { Infection = 1 } })
            Assert.False(guest.OnlyEnemiesAndObjectsDiffer(other));
    }

    [Theory]
    [InlineData(446030)]
    [InlineData(0)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void PlacementPassesAreIndependentOfPersonalRolls(int seed)
    {
        var passes = Enum.GetValues<PlacementPass>();
        var before = passes.Select(p => WorldPlacement.Seed(seed, p)).ToArray();
        Assert.All(before, n => Assert.InRange(n, 1, int.MaxValue - 1));
        Assert.Equal(passes.Length, before.Distinct().Count());
        Assert.Equal(before.Reverse(), passes.Reverse().Select(p => WorldPlacement.Seed(seed, p)));
    }

    [Fact]
    public void DigestIgnoresOrderButPreservesMultiplicityAndTerrain()
    {
        Assert.Equal(WorldBaseline.Digest(["a", "b"]), WorldBaseline.Digest(["b", "a"]));
        Assert.NotEqual(WorldBaseline.Digest(["a", "b"]), WorldBaseline.Digest(["b", "a", "a"]));
        Assert.NotEqual(WorldBaseline.Terrain([0, 1]), WorldBaseline.Terrain([1, 0]));
    }
}
