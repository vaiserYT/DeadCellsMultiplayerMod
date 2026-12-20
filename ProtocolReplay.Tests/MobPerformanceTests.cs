using System.Text.Json;
using DeadCellsMultiplayerMod.PortableCore;
using DeadCellsMultiplayerMod.Tools;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class MobPerformanceTests
{
    [Fact]
    public void EveryDormantIdGetsAReviewAndTheWorkIsSpreadAcrossFrames()
    {
        var schedule = new MobActivitySchedule();
        var ids = Enumerable.Range(1, 96).ToArray();
        var seen = new HashSet<int>();
        for (int frame = 0; frame < MobActivitySchedule.ReviewInterval; frame++)
        {
            schedule.NextFrame();
            Assert.True(schedule.ReviewDue(0));
            Assert.True(schedule.ReviewDue(-1));
            var due = ids.Where(schedule.ReviewDue).ToArray();
            Assert.Equal(12, due.Length);
            foreach (int id in due) Assert.True(seen.Add(id));
        }
        Assert.Equal(ids.Length, seen.Count);
    }

    [Fact]
    public void FullSweepDoesNotRepeatedlyWakeMobsInLargeBiomes()
    {
        var schedule = new MobActivitySchedule();
        Assert.True(schedule.BeginWake(201, 3));
        for (int i = 0; i < 24; i++)
        {
            schedule.NextFrame();
            if (i % 3 == 2) Assert.False(schedule.BeginWake(201, 3));
        }
        for (int i = 0; i < 4; i++) schedule.NextFrame();
        Assert.True(schedule.BeginWake(201, 3));
    }

    [Fact]
    public void ContinuousWakeOnlyForcesFirstSnapshotAndARealGapForcesAnother()
    {
        var schedule = new MobActivitySchedule();
        Assert.False(schedule.BeginWake(0));
        Assert.True(schedule.BeginWake(5));
        Assert.False(schedule.BeginWake(5));
        for (int i = 0; i < 120; i++)
        {
            schedule.NextFrame();
            Assert.False(schedule.BeginWake(5));
        }
        Assert.True(schedule.BeginWake(6));
        schedule.NextFrame();
        schedule.NextFrame();
        Assert.True(schedule.BeginWake(5));
        Assert.True(schedule.BeginWake(6));
        schedule.Forget(5);
        Assert.True(schedule.BeginWake(5));
        Assert.False(schedule.BeginWake(6));
        schedule.Clear();
        Assert.True(schedule.BeginWake(6));
    }

    [Theory]
    [InlineData("run", false, 1.0001, "run~0~1")]
    [InlineData("boss / 2", true, 0.1236, "boss%20%2F%202~1~0.124")]
    [InlineData("spin", false, 1.25, "spin~0~1.25")]
    public void AnimationUsesExistingWireFormatAndSharesRoundedKeys(
        string group, bool reverse, double speed, string wire)
    {
        var cache = new MobAnimationPayloadCache();
        string first = cache.Encode(group, reverse, speed);
        Assert.Equal(wire, first);
        Assert.Same(first, cache.Encode(new string(group.ToCharArray()), reverse, Math.Round(speed, 3)));
        Assert.NotEqual(first, cache.Encode(group, !reverse, speed));
        Assert.NotEqual(first, cache.Encode(group, reverse, speed + 1));
    }

    [Fact]
    public void RepeatedAnimationCacheHitsDoNotAllocateKeys()
    {
        var cache = new MobAnimationPayloadCache();
        for (int i = 0; i < 100; i++) cache.Encode("walk", false, 1);
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) cache.Encode("walk", false, 1);
        Assert.Equal(bytes, GC.GetAllocatedBytesForCurrentThread());
    }

    [Fact]
    public void ProbeOnlyCountsCompleteFramesAndDoesNotAccumulateAcrossReports()
    {
        Assert.StartsWith("ERR", MobFrameProbe.Start(0));
        Assert.StartsWith("ERR", MobFrameProbe.Start(3601));
        Assert.StartsWith("OK", MobFrameProbe.Start(2));
        using (MobFrameProbe.Measure(MobFrameProbe.Stage.Activation)) { }
        MobFrameProbe.NextFrame();
        Assert.StartsWith("ERR", MobFrameProbe.Start(10));
        using (MobFrameProbe.Measure(MobFrameProbe.Stage.Pre)) { }
        using (MobFrameProbe.Measure(MobFrameProbe.Stage.Pre)) { }
        MobFrameProbe.NextFrame();
        Assert.Equal("sampling", MobFrameProbe.Report());
        using (MobFrameProbe.Measure(MobFrameProbe.Stage.Post)) { }
        MobFrameProbe.NextFrame();
        using (MobFrameProbe.Measure(MobFrameProbe.Stage.Fixed)) { }
        var report = MobFrameProbe.Report();
        Assert.Equal(report, MobFrameProbe.Report());
        using var parsed = JsonDocument.Parse(report);
        var stages = parsed.RootElement.GetProperty("stages");
        Assert.False(stages.TryGetProperty("Activation", out _));
        Assert.False(stages.TryGetProperty("Fixed", out _));
        Assert.Equal(2, stages.GetProperty("Pre").GetProperty("calls").GetInt32());
        Assert.Equal(3, stages.GetProperty("Total").GetProperty("calls").GetInt32());
    }
}
