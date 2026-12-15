using System.Globalization;
using System.Text;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

/// <summary>
/// Transport rules that only matter over a real connection: which lines may be lost, and how
/// large a lossy line may be. Nothing here can fail on localhost TCP, which is exactly why these
/// are pinned down as tests.
/// </summary>
public sealed class MobWireTransportTests
{
    [Fact]
    public void RegistryRoundTripsBootstrapHealthAndEscapedTypes()
    {
        var line = MobWireCodec.BuildMobRegistryLine(9, new[]
        {
            new NetNode.MobRegistryEntry(1, 9, "Rat,rat;A", 12.25, -4, 23, 90),
            new NetNode.MobRegistryEntry(2, 9, "Zombie", 0, 0)
        });
        Assert.True(NetNode.TryParseMobRegistryPayload(line.TrimEnd()["MOBREG|".Length..], out var entries));
        Assert.Equal(2, entries.Count);
        Assert.Equal(("Rat,rat;A", 23, 90), (entries[0].Type, entries[0].Life, entries[0].MaxLife));
        Assert.True(entries[0].HasHealth);
        Assert.False(entries[1].HasHealth);
    }

    [Fact]
    public void RegistryPreservesOnePointHostRoundingOnContinue()
    {
        var line = MobWireCodec.BuildMobRegistryLine(1171725143, new[]
        {
            new NetNode.MobRegistryEntry(208, 1171725143, "Worm", 0, 0, 19214, 19213)
        });
        Assert.True(NetNode.TryParseMobRegistryPayload(line.TrimEnd()["MOBREG|".Length..], out var entries));
        var worm = Assert.Single(entries);
        Assert.True(worm.HasHealth);
        Assert.Equal(19213, worm.MaxLife);
        Assert.Equal(19214, ClientMobState.ReplicaLife(worm.Life, worm.MaxLife, fromHost: true));
    }

    [Theory]
    [InlineData("")]
    [InlineData(",10,8")]
    [InlineData(",1,0")]
    [InlineData(",10")]
    [InlineData(",20,10")]
    [InlineData(",0,10")]
    [InlineData(",12,invalid")]
    public void RegistryRejectsInvalidHealthWithoutLosingBinding(string suffix)
    {
        Assert.True(NetNode.TryParseMobRegistryPayload("4|3,Zombie,1,2" + suffix, out var entries));
        Assert.False(Assert.Single(entries).HasHealth);
    }

    /// <summary>Steam rejects an unreliable P2P send above this many bytes.</summary>
    private const int SteamUnreliableHardLimitBytes = 1200;

    private static NetNode.MobMoveSnapshot Move(int index) =>
        new(
            index,
            x: 1234.5678901234567 + index * 24.0,
            y: 2345.6789012345678 - index * 3.0,
            dir: index % 2 == 0 ? 1 : -1,
            animPayload: index % 3 == 0 ? "walk~0~1" : string.Empty,
            generation: 1729929198,
            time: 98765.432109876 + index,
            dx: -0.123456789,
            dy: 0.0987654321);

    [Fact]
    public void MoveEntryMeasurementMatchesTheEncoder()
    {
        var moves = new List<NetNode.MobMoveSnapshot>();
        var measured = "MOBMOVE|".Length + 1; // prefix + trailing newline
        for (var i = 0; i < 40; i++)
        {
            var move = Move(i);
            measured += MobWireCodec.MeasureMobMoveEntryBytes(move, moves.Count > 0);
            moves.Add(move);
        }

        var line = MobWireCodec.BuildMobMovesLine(moves);
        Assert.Equal(Encoding.UTF8.GetByteCount(line), measured);
    }

    [Fact]
    public void MoveBatchHeldToTheBudgetFitsOneSteamDatagram()
    {
        // Mirrors FlushHostDirtyMobQueue: keep adding entries until the next one would cross the
        // move budget, then send.
        var moves = new List<NetNode.MobMoveSnapshot>();
        var bytes = "MOBMOVE|".Length + 1;
        for (var i = 0; i < 500; i++)
        {
            var move = Move(i);
            var entryBytes = MobWireCodec.MeasureMobMoveEntryBytes(move, moves.Count > 0);
            if (moves.Count > 0 && bytes + entryBytes > MobsSynchronization.MobMoveWirePacketByteBudget)
                break;

            moves.Add(move);
            bytes += entryBytes;
        }

        var line = MobWireCodec.BuildMobMovesLine(moves);
        var encoded = Encoding.UTF8.GetByteCount(line);

        Assert.True(moves.Count >= 10, $"only {moves.Count} moves fit in one datagram");
        Assert.True(encoded <= SteamUnreliableHardLimitBytes, $"{encoded} bytes exceeds one Steam datagram");
        Assert.True(NetNode.ShouldSendSteamUnreliable(line, encoded));
    }

    [Fact]
    public void CompactMoveLineRoundTripsWithinRenderPrecision()
    {
        var moves = new List<NetNode.MobMoveSnapshot>();
        for (var i = 0; i < 12; i++)
            moves.Add(Move(i));

        var line = MobWireCodec.BuildMobMovesLine(moves);
        var parsed = NetNode.ParseMobMovesPayload(line["MOBMOVE|".Length..].TrimEnd('\n'));

        Assert.Equal(moves.Count, parsed.Count);
        for (var i = 0; i < moves.Count; i++)
        {
            Assert.Equal(moves[i].Index, parsed[i].Index);
            Assert.Equal(moves[i].Dir, parsed[i].Dir);
            Assert.Equal(moves[i].Generation, parsed[i].Generation);
            Assert.Equal(moves[i].AnimPayload, parsed[i].AnimPayload);
            Assert.InRange(parsed[i].X - moves[i].X, -0.006, 0.006);
            Assert.InRange(parsed[i].Y - moves[i].Y, -0.006, 0.006);
            Assert.InRange(parsed[i].Time - moves[i].Time, -0.0006, 0.0006);
            Assert.InRange(parsed[i].Dx - moves[i].Dx, -0.00006, 0.00006);
            Assert.InRange(parsed[i].Dy - moves[i].Dy, -0.00006, 0.00006);
        }
    }

    [Fact]
    public void MoveLineDoesNotDependOnTheRegionalFormat()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            // Decimal comma, and (under ICU) a typographic minus sign.
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fi-FI");
            var line = MobWireCodec.BuildMobMovesLine(new[] { Move(1) });
            var parsed = NetNode.ParseMobMovesPayload(line["MOBMOVE|".Length..].TrimEnd('\n'));

            Assert.Single(parsed);
            Assert.Equal(-1, parsed[0].Dir);
            Assert.InRange(parsed[0].Dx, -0.1236, -0.1233);
            Assert.DoesNotContain('−', line);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("EXITREADY|2|708|45|1|1|0|1|PrisonRoof|Challenge", "EXITREADY|2|725|45|1|1|0|1|PrisonRoof|Challenge")]
    [InlineData("EXITCOMMIT|8|708|45|PrisonRoof|Challenge", "EXITCOMMIT|8|725|45|PrisonRoof|Challenge")]
    [InlineData("INTERFIX|1|btn|702|42|secret|PrisonRoof#0", "INTERFIX|1|btn|719|42|secret|PrisonRoof#0")]
    [InlineData("EXITCOMMIT|8|12|24|Challenge|PrisonRoof", null)]
    [InlineData("EXITREADY|2|10|20|1|1|0|1|PrisonRoof", null)]
    [InlineData("INTERFIX|1|btn|702|42|bridge|PrisonRoof#0", null)]
    public void RiftSimulationOnlyMovesRiftEntrances(string line, string? expected)
    {
        Assert.Equal(expected ?? line, Tools.NetConditionSimulator.ShiftRift(line, 17));
        Assert.Equal(line, Tools.NetConditionSimulator.ShiftRift(expected ?? line, -17));
    }

    [Theory]
    [InlineData("2|708|45|1|1|0|1|PrisonRoof", false)]
    [InlineData("2|708|45|1|1|0|1|PrisonRoof|Challenge", true)]
    public void ExitReadyPreservesRiftIdentityAcrossHostForwarding(string payload, bool rift)
    {
        Assert.True(NetNode.TryParseExitReadyPayload(payload, 2, true, out var state));
        Assert.Equal(rift, state.ChallengeRift);
        Assert.Equal("PrisonRoof", state.LevelId);
        Assert.Equal(708, state.DoorCx);
        Assert.Equal("EXITREADY|" + payload + "\n", NetNode.BuildExitReadyLine(state));
    }

    [Theory]
    [InlineData("ANIM|2|idle||")]
    [InlineData("HEADANIM|2|headIdle")]
    [InlineData("HP|2|100|100|100|0|0")]
    [InlineData("MOBDRAW|2|17|0|1|1729929198")]
    [InlineData("MOBSTATE2|AAAA")]
    [InlineData("MOBREG|1729929198|5,Zombie,10,20")]
    [InlineData("MOBDIE|1|5|10|20|1729929198|")]
    [InlineData("EXITREADY|2|10|20|1|1|0|1|PrisonStart")]
    [InlineData("EXITCOMMIT|3|10|20|PrisonStart|PrisonCourtyard")]
    [InlineData("INTERELEVSTATE|1|10|20|4|10|40|1|PrisonStart")]
    public void ChangeTriggeredAndControlLinesAreNeverLossy(string line)
    {
        Assert.False(NetNode.ShouldSendSteamUnreliable(line + "\n", line.Length + 1));
        Assert.False(NetNode.IsDroppableTcpRealtimeLine(line + "\n"));
    }

    [Theory]
    [InlineData("2|1234.5|678.25|-1|PrisonStart|77")]
    [InlineData("MOBMOVE|5,10.5,20.25,1,1729929198,,100.5,0,0")]
    public void ContinuousStreamsStayOnTheLossyChannel(string line)
    {
        Assert.True(NetNode.ShouldSendSteamUnreliable(line + "\n", line.Length + 1));
        Assert.True(NetNode.IsDroppableTcpRealtimeLine(line + "\n"));
    }

    [Fact]
    public void OversizedStreamLineIsUpgradedInsteadOfDropped()
    {
        var line = "MOBMOVE|" + new string('1', 2000) + "\n";
        Assert.False(NetNode.ShouldSendSteamUnreliable(line, Encoding.UTF8.GetByteCount(line)));
    }

    [Fact]
    public void HitEventCarriesKnockbackWhenPresent()
    {
        Assert.True(NetNode.TryParseMobHitEvent("hit|120|7|-0.035", 4, 0, 0, 2, "Zombie", 1, out var hit));
        Assert.Equal(120, hit.Hp);
        Assert.Equal(7.0, hit.DamageHint);
        Assert.Equal(-0.035, hit.KnockbackX);
        Assert.False(hit.KnockbackOnly);

        // Older senders: no knockback field.
        Assert.True(NetNode.TryParseMobHitEvent("hit|120|7", 4, 0, 0, 2, "Zombie", 1, out var old));
        Assert.Equal(0.0, old.KnockbackX);
    }

    [Theory]
    [InlineData("kb|0.1", 0.1)]
    [InlineData("kb|-0.25", -0.25)]
    public void KnockbackEventIsAPushWithoutDamage(string ev, double expected)
    {
        Assert.True(NetNode.TryParseMobKnockbackEvent(ev, 4, 0, 0, 2, "Zombie", 1, out var hit));
        Assert.True(hit.KnockbackOnly);
        Assert.Equal(expected, hit.KnockbackX);
        Assert.Equal(0.0, hit.DamageHint);
    }

    [Theory]
    [InlineData("kb|0")]          // no push
    [InlineData("kb|NaN")]
    [InlineData("kb|9")]          // beyond any real knockback: rejected, never applied
    [InlineData("kb|")]
    [InlineData("hit|5")]
    public void MalformedOrImplausibleKnockbackIsRejected(string ev)
    {
        Assert.False(NetNode.TryParseMobKnockbackEvent(ev, 4, 0, 0, 2, "Zombie", 1, out _));
    }
}
