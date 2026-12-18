using DeadCellsMultiplayerMod.Network;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

/// <summary>
/// The teammate's motion must stay smooth over a real connection: packets arrive late, in
/// bursts and sometimes not at all. These replay such a link deterministically.
/// </summary>
public sealed class RemoteMotionSmootherTests
{
    [Fact]
    public void StableBuildNeverSimulatesPacketDelay()
    {
        if (BuildInfo.Channel == "stable")
            Assert.False(Tools.NetConditionSimulator.Enabled);
    }

    [Theory]
    [InlineData("127.0.0.1", 19374, false)]
    [InlineData("127.0.0.1", null, true)]
    [InlineData("127.0.0.1", 19375, true)]
    [InlineData("0.0.0.0", null, true)]
    [InlineData("192.168.1.2", 19374, true)]
    public void OnlyTheLocalCoopSessionSkipsSmoothing(string address, int? seatPort, bool expected)
    {
        var endpoint = new System.Net.IPEndPoint(System.Net.IPAddress.Parse(address), 19374);
        Assert.Equal(expected, NetNode.ShouldSmoothTcpMotion(endpoint, seatPort));
    }

    [Fact]
    public void DirectPlaybackUsesTheLatestFrameWithoutPredictionEvenAfterChangingBiome()
    {
        var motion = new RemoteMotionSmoother(buffered: false);
        for (int pass = 0; pass < 2; pass++)
        {
            motion.Add(100, 102, 12, 25);
            motion.Add(116, 130, 24, 27);
            motion.Add(111, 131, 17, 25);
            Assert.Equal(0, motion.DelayMs);
            Assert.Equal(1, motion.Count);
            Assert.True(motion.TryGet(165, out var x, out var y));
            Assert.Equal(24, x);
            Assert.Equal(27, y);
            motion.Reset();
        }
    }

    [Theory]
    [InlineData("Prison", "Prison", 1234.5)]
    [InlineData("Prison|A\r\n", "Prison/A", 1234.5)]
    [InlineData(null, null, double.NaN)]
    public void PositionWirePreservesSequenceAndOptionalSenderClock(string? level, string? expected, double clock)
    {
        var line = NetNode.BuildPosLine(2, 123.25, -7.5, -1, level, 42, clock);
        Assert.EndsWith("\n", line);
        Assert.DoesNotContain('\n', line[..^1]);
        Assert.DoesNotContain('\r', line);
        Assert.Equal(double.IsNaN(clock) ? 6 : 7, line.Split('|').Length);
        Assert.True(NetNode.TryParsePositionLine(line[..^1], null, out var id, out var x, out var y,
            out var dir, out var hasDir, out var map, out var sequence, out var senderMs));
        Assert.Equal(2, id);
        Assert.Equal(123.25, x);
        Assert.Equal(-7.5, y);
        Assert.True(hasDir);
        Assert.Equal(-1, dir);
        Assert.Equal(expected, map);
        Assert.Equal(42L, sequence);
        Assert.Equal(clock, senderMs);
    }

    private const double SendIntervalMs = 1000.0 / 144; // sender renders at 144 fps
    private const double SpeedPxPerMs = 0.25;           // a walking hero

    /// <summary>Feeds a hero walking right over a link with the given delay/jitter/loss, then
    /// samples the output at 240 fps and returns the per-frame steps.</summary>
    private static List<double> Replay(double delayMs, double jitterMs, double loss, int seed, double seconds = 4)
    {
        var rng = new Random(seed);
        var arrivals = new List<(double local, double sender, double x)>();
        for (double t = 0; t < seconds * 1000; t += SendIntervalMs)
        {
            if (rng.NextDouble() < loss)
                continue;
            var arrive = t + delayMs + (rng.NextDouble() * 2 - 1) * jitterMs;
            // Bursty delivery: the receive loop wakes on a ~15.6 ms timer.
            arrive = Math.Ceiling(arrive / 15.6) * 15.6;
            arrivals.Add((arrive + 5000, t + 100000, t * SpeedPxPerMs)); // clocks differ
        }
        arrivals.Sort((a, b) => a.local.CompareTo(b.local));

        var smoother = new RemoteMotionSmoother();
        var steps = new List<double>();
        var next = 0;
        double? lastX = null;
        for (double now = 5000; now < 5000 + seconds * 1000; now += 1000.0 / 240)
        {
            while (next < arrivals.Count && arrivals[next].local <= now)
            {
                smoother.Add(arrivals[next].sender, arrivals[next].local, arrivals[next].x, 0);
                next++;
            }
            if (!smoother.TryGet(now, out var x, out _))
                continue;
            if (now > 6000 && lastX.HasValue) // skip warm-up
                steps.Add(x - lastX.Value);
            lastX = x;
        }
        return steps;
    }

    [Theory]
    [InlineData(20, 2, 0.0)]
    [InlineData(70, 30, 0.03)]
    [InlineData(120, 50, 0.05)]
    public void WalkingTeammateNeverFreezesOrJumps(double delay, double jitter, double loss)
    {
        var expected = SpeedPxPerMs * 1000.0 / 240; // px per output frame
        var steps = Replay(delay, jitter, loss, seed: 7);

        Assert.NotEmpty(steps);
        // No frozen frames and no frame moving more than twice the true speed.
        Assert.All(steps, s => Assert.InRange(s, expected * 0.25, expected * 2.0));
        // Never moves backwards.
        Assert.DoesNotContain(steps, s => s < 0);
    }

    [Fact]
    public void CleanLinkCostsOnlyAFewFrames()
    {
        var smoother = new RemoteMotionSmoother();
        for (var i = 0; i < 400; i++)
            smoother.Add(i * 7.0, 1000 + i * 7.0 + 20, i, 0);
        Assert.InRange(smoother.DelayMs, RemoteMotionSmoother.MinDelayMs, 20);
    }

    [Fact]
    public void TeleportIsAJumpNotASweep()
    {
        var smoother = new RemoteMotionSmoother();
        for (var i = 0; i < 50; i++)
            smoother.Add(i * 10.0, i * 10.0, i, 0);
        for (var i = 50; i < 100; i++)
            smoother.Add(i * 10.0, i * 10.0, 5000 + i, 0); // door / revive

        for (double now = 0; now < 1100; now += 2)
        {
            Assert.True(smoother.TryGet(now, out var x, out _));
            Assert.False(x > 100 && x < 5000, $"drawn mid-air at x={x} (t={now})");
        }
    }

    [Fact]
    public void OldPeerWithoutClockStillWorks()
    {
        var smoother = new RemoteMotionSmoother();
        for (var i = 0; i < 100; i++)
            smoother.Add(double.NaN, i * 16.0, i * 4.0, 0);
        Assert.True(smoother.TryGet(100 * 16.0, out var x, out _));
        Assert.InRange(x, 300, 400);
    }
}
