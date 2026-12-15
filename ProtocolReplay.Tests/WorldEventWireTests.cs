using System.Globalization;
using DeadCellsMultiplayerMod.Interaction;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

/// <summary>
/// Wire shape of the world events that decide whether a run can progress: the boss-room pull and
/// the door/wall fixture events. A field that shifts by one here strands a player outside a fight
/// or behind a door, so the shapes are pinned.
/// </summary>
public sealed class WorldEventWireTests
{
    private static string PayloadOf(string line, string tag)
    {
        Assert.StartsWith(tag, line, StringComparison.Ordinal);
        Assert.EndsWith("\n", line, StringComparison.Ordinal);
        return line[tag.Length..].TrimEnd('\n');
    }

    [Fact]
    public void NamedBossPullRoundTrips()
    {
        var sent = new BossHeroTeleportEvent(2, 1234.5, 678.25, -1, "BeholderPit", 41, 17, "roomBeholder");
        var line = NetNode.BuildBossHeroTeleportLine(sent);

        Assert.True(NetNode.TryParseBossHeroTeleportPayload(
            PayloadOf(line, "BOSSHEROTELE|"), senderId: null, forceSenderId: false, out var got));

        Assert.Equal(2, got.UserId);
        Assert.Equal(1234.5, got.X);
        Assert.Equal(678.25, got.Y);
        Assert.Equal(-1, got.Dir);
        Assert.Equal("BeholderPit", got.LevelId);
        Assert.Equal(41, got.TriggerCx);
        Assert.Equal(17, got.TriggerCy);
        Assert.Equal("roomBeholder", got.TriggerEventId);
        Assert.True(got.HasTrigger);
    }

    [Fact]
    public void PullWithoutATriggerIsRecognisedAsUnnamed()
    {
        // The pre-protocol-21 shape. The host refuses these from clients because there is no
        // trigger to check its own state against, so it must never be mistaken for a named one.
        Assert.True(NetNode.TryParseBossHeroTeleportPayload(
            "3|100|200|1", senderId: null, forceSenderId: false, out var got));

        Assert.False(got.HasTrigger);
        Assert.Equal(string.Empty, got.LevelId);
        Assert.Equal(-1, got.TriggerCx);
        Assert.Equal(-1, got.TriggerCy);

        var rebuilt = NetNode.BuildBossHeroTeleportLine(got);
        Assert.Equal("BOSSHEROTELE|3|100|200|1\n", rebuilt);
    }

    [Fact]
    public void PullWithAHalfWrittenTailIsUnnamedNotMisread()
    {
        Assert.True(NetNode.TryParseBossHeroTeleportPayload(
            "3|100|200|1|Throne|12", senderId: null, forceSenderId: false, out var got));
        Assert.False(got.HasTrigger);

        Assert.True(NetNode.TryParseBossHeroTeleportPayload(
            "3|100|200|1|Throne|x|9", senderId: null, forceSenderId: false, out got));
        Assert.False(got.HasTrigger);
    }

    [Fact]
    public void RelayedPullCarriesTheRealSender()
    {
        // The host stamps the connection's id over whatever the line claims.
        var claimed = NetNode.BuildBossHeroTeleportLine(
            new BossHeroTeleportEvent(1, 10, 20, 1, "Throne", 5, 6, "roomKingsHand"));

        Assert.True(NetNode.TryParseBossHeroTeleportPayload(
            PayloadOf(claimed, "BOSSHEROTELE|"), senderId: 3, forceSenderId: true, out var got));
        Assert.Equal(3, got.UserId);

        var relayed = NetNode.BuildBossHeroTeleportLine(got);
        Assert.StartsWith("BOSSHEROTELE|3|", relayed, StringComparison.Ordinal);
        Assert.EndsWith("|Throne|5|6|roomKingsHand\n", relayed, StringComparison.Ordinal);
    }

    [Fact]
    public void PullIsWrittenTheSameUnderACommaDecimalCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fi-FI");
            var line = NetNode.BuildBossHeroTeleportLine(
                new BossHeroTeleportEvent(2, 1234.5, -678.25, 1, "Giant", 3, 4, "roomGiant"));

            Assert.Equal("BOSSHEROTELE|2|1234.5|-678.25|1|Giant|3|4|roomGiant\n", line);
            Assert.True(NetNode.TryParseBossHeroTeleportPayload(
                PayloadOf(line, "BOSSHEROTELE|"), senderId: null, forceSenderId: false, out var got));
            Assert.Equal(1234.5, got.X);
            Assert.Equal(-678.25, got.Y);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void SeparatorInALevelIdCannotShiftThePullFields()
    {
        var line = NetNode.BuildBossHeroTeleportLine(
            new BossHeroTeleportEvent(2, 1, 2, 1, "Bad|Level\n", 7, 8, "room|Odd"));

        Assert.True(NetNode.TryParseBossHeroTeleportPayload(
            PayloadOf(line, "BOSSHEROTELE|"), senderId: null, forceSenderId: false, out var got));
        Assert.Equal("Bad/Level", got.LevelId);
        Assert.Equal(7, got.TriggerCx);
        Assert.Equal(8, got.TriggerCy);
        Assert.Equal("room/Odd", got.TriggerEventId);
    }

    [Fact]
    public void PullWithoutAnEventIdStillNamesItsTrigger()
    {
        Assert.True(NetNode.TryParseBossHeroTeleportPayload(
            "2|10|20|1|Throne|5|6", senderId: null, forceSenderId: false, out var got));

        Assert.True(got.HasTrigger);
        Assert.Equal(string.Empty, got.TriggerEventId);
    }

    [Theory]
    [InlineData("zdoor", "unlock")]
    [InlineData("zdoor", "open")]
    [InlineData("wall", "break")]
    public void FixtureEventRoundTrips(string kind, string action)
    {
        // The level key carries the sub-room token after '#': a cell in the main level and the
        // same cell in a sub-room must not be confused, so the key has to survive unchanged.
        var sent = new InterFixtureEvent(3, kind, 112, 47, action, "PrisonCourtyard#2");
        var line = NetNode.BuildInterFixtureLine(sent);

        Assert.True(NetNode.TryParseInterFixturePayload(
            PayloadOf(line, "INTERFIX|"), senderId: null, forceSenderId: false, out var got));

        Assert.Equal(3, got.UserId);
        Assert.Equal(kind, got.Kind);
        Assert.Equal(112, got.Cx);
        Assert.Equal(47, got.Cy);
        Assert.Equal(action, got.Action);
        Assert.Equal("PrisonCourtyard#2", got.LevelId);
    }

    [Fact]
    public void RelayedFixtureEventCarriesTheRealSender()
    {
        var claimed = NetNode.BuildInterFixtureLine(
            new InterFixtureEvent(1, "wall", 5, 6, "break", "Sewers#0"));

        Assert.True(NetNode.TryParseInterFixturePayload(
            PayloadOf(claimed, "INTERFIX|"), senderId: 4, forceSenderId: true, out var got));
        Assert.Equal(4, got.UserId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("3|zdoor|1|2")]
    [InlineData("3||1|2|open|Level")]
    [InlineData("3|zdoor|x|2|open|Level")]
    [InlineData("3|zdoor|1|2||Level")]
    public void MalformedFixtureEventIsRejected(string payload)
    {
        Assert.False(NetNode.TryParseInterFixturePayload(
            payload, senderId: null, forceSenderId: false, out _));
    }
}
