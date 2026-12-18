using Xunit;
using Kind = NetNode.ActionKind;
using ActionSample = NetNode.KingAction;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class KingActionTests
{
    private static ActionSample Scroll(long at, int x = 0) =>
        new(at, "PrisonStart", 0, Kind.Pickup, x, -200, 100, 100, 0, 255, "AnyUp");

    [Fact]
    public void FullSamplesCanDropButEndCannot()
    {
        var parts = Convert.ToBase64String(new byte[72]);
        foreach (var sample in new[] { Scroll(100),
            new ActionSample(101, "PrisonStart", 0, Kind.Homunculus, 12, 42, 0, 0, 0xffcc88, 1, parts),
            new ActionSample(102, "PrisonStart", 0, Kind.Clear) })
        {
            var line = sample.Line(2);
            Assert.True(ActionSample.TryRead(line, out int owner, out var parsed));
            Assert.Equal(2, owner);
            Assert.Equal(sample, parsed);
            Assert.Equal(sample.Kind != Kind.Clear, NetNode.ShouldSendSteamUnreliable(line, line.Length));
            Assert.Equal(sample.Kind != Kind.Clear, NetNode.IsDroppableTcpRealtimeLine(line));
        }
    }

    [Theory]
    [InlineData("KACT|2|10|PrisonStart|0|2|0|0|0|0|0|1|bad")]
    [InlineData("KACT|2|10|PrisonStart|0|1|0|0|0|0|0|255|../AnyUp")]
    [InlineData("KACT|2|10|PrisonStart|0|1|0|0|0|0|0|999|AnyUp")]
    [InlineData("KACT|2|10|PrisonStart|0|0|0|0|0|0|0|0|")]
    [InlineData("KEND|2|10|PrisonStart|0|1|0|0|0|0|0|255|AnyUp")]
    public void RejectsMalformedSamples(string line) =>
        Assert.False(ActionSample.TryRead(line, out _, out _));

    [Fact]
    public void DirectPlaybackHasNoExtraActionDelay()
    {
        var track = new NetNode.ActionTrack(buffered: false);
        track.Add(Scroll(1000), 2000);
        track.Add(Scroll(1020, 60), 2040);
        var frame = track.Read("PrisonStart", 0, 2040);
        Assert.Equal(60, frame.X);
        Assert.Equal(1020, frame.From.Sequence);
    }

    [Fact]
    public void MotionUsesSenderTimeEvenWhenPacketsArriveTogether()
    {
        var track = new NetNode.ActionTrack();
        track.Add(Scroll(1000), 2000);
        track.Add(Scroll(1020, 60), 2040);
        track.Add(Scroll(1040, 120), 2040);
        Assert.Equal(30, track.Read("PrisonStart", 0, 2050).X, 4);
        Assert.Equal(90, track.Read("PrisonStart", 0, 2070).X, 4);
        Assert.False(track.Add(Scroll(1010), 2071));
        Assert.Equal(Kind.Clear, track.Read("PrisonStart", 1, 2071).To.Kind);
        Assert.Equal(Kind.Clear, track.Read("PrisonRoof", 0, 2071).To.Kind);
        Assert.Equal(Kind.Clear, track.Read("PrisonStart", 0, 4000).To.Kind);
    }

    [Fact]
    public void QueenIntroOnlyWaitsForAFreshEarlierStepInTheSameArena()
    {
        var track = new NetNode.ActionTrack();
        var sample = new ActionSample(1000, "QueenArena", 3, Kind.Cinematic, Data: "Q1");
        Assert.True(ActionSample.TryRead(sample.Line(2), out _, out var parsed));
        Assert.Equal(sample, parsed);
        track.Add(parsed, 1300);
        Assert.True(track.BehindQueenScene(3, "Q2", 1450));
        Assert.False(track.BehindQueenScene(4, "Q2", 1450));
        Assert.False(track.BehindQueenScene(3, "Q1", 1450));
        Assert.False(track.BehindQueenScene(3, "Q0", 1450));
        Assert.False(track.BehindQueenScene(3, "Q2", 1301 + ActionSample.LifetimeMs));
        track.Add(sample with { Sequence = 1200, Data = "Q3" }, 1500);
        Assert.False(track.Add(sample, 1600));
        Assert.False(track.BehindQueenScene(3, "Q3", 1600));
        track.Add(sample with { Sequence = 1300, Kind = Kind.Clear, Data = "" }, 1700);
        Assert.False(track.BehindQueenScene(3, "Q3", 1700));
    }

    [Theory]
    [InlineData("QueenArena", "Q0", true)]
    [InlineData("QueenArena", "Q2", true)]
    [InlineData("QueenArena", "Q3", true)]
    [InlineData("QueenArena", "Q4", true)]
    [InlineData("QueenArena", "Q5", true)]
    [InlineData("QueenArena", "Q6", false)]
    [InlineData("QueenArena", "Q1x", false)]
    [InlineData("Bridge", "Q1", false)]
    [InlineData("Bridge", "", true)]
    public void QueenStepIsScopedToItsCinematic(string level, string data, bool valid)
    {
        var sample = new ActionSample(1000, level, 3, Kind.Cinematic, Data: data);
        Assert.Equal(valid, ActionSample.TryRead(sample.Line(2), out _, out _));
    }

    [Fact]
    public void QueenFinalBlowWaitsForPersonalBossCellButNotForAnotherIntro()
    {
        var track = new NetNode.ActionTrack();
        var sample = new ActionSample(10, "QueenArena", 1, Kind.Cinematic, Data: "Q1");
        track.Add(sample, 10);
        Assert.False(track.BehindQueenScene(1, "Q5", 20));
        track.Add(sample with { Sequence = 20, Data = "Q4" }, 20);
        Assert.True(track.BehindQueenScene(1, "Q5", 30));
        track.Add(sample with { Sequence = 30, Kind = Kind.BossCell, Data = "BossCell" }, 30);
        Assert.True(track.BehindQueenScene(1, "Q5", 40));
        Assert.False(track.BehindQueenScene(1, "Q5", 2000));
        track.Add(sample with { Sequence = 40, Data = "Q5" }, 2100);
        Assert.False(track.BehindQueenScene(1, "Q5", 2110));
    }

    [Fact]
    public void EndPreventsDelayedFramesFromRestoringAnOldAction()
    {
        var track = new NetNode.ActionTrack();
        track.Add(Scroll(1000), 1300);
        track.Add(new(1100, "PrisonStart", 0, Kind.Clear), 1400);
        Assert.False(track.Add(Scroll(1050), 1450));
        Assert.Equal(Kind.Clear, track.Read("PrisonStart", 0, 1450).To.Kind);
        track.Add(Scroll(1200, 123), 1500);
        Assert.Equal(123, track.Read("PrisonStart", 0, 1500).X);
    }
}
