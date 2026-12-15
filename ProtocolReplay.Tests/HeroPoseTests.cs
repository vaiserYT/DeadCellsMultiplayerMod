using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class HeroPoseTests
{
    [Fact]
    public void SwitchingOwnersOnRelayPreservesTheExactFrame()
    {
        var pose = new NetNode.HeroPose(128, "PrisonStart", 0, "headPopEnd", 8, -1);
        Assert.True(NetNode.HeroPose.TryRead(pose.Line(2), out var owner, out var value));
        Assert.Equal(2, owner);
        Assert.Equal(pose, value);
        Assert.True(NetNode.HeroPose.TryRead(value.Line(3), out owner, out value));
        Assert.Equal(3, owner);
        Assert.Equal(pose, value);
    }

    [Theory]
    [InlineData("POSE|2|1|PrisonStart|0|idle|-1|1|")]
    [InlineData("POSE|2|1|PrisonStart|0|idle|4096|1|")]
    [InlineData("POSE|2|1|PrisonStart|0|idle|2|0|")]
    [InlineData("POSE|2|1|PrisonStart|0|idle|2|1|3|")]
    [InlineData("POSE|2|1|PrisonStart|0|idle\n|2|1|")]
    public void InvalidFramesAreRejected(string line)
        => Assert.False(NetNode.HeroPose.TryRead(line, out _, out _));

    [Fact]
    public void WeaponColorsAndEffectsStayWithTheirSource()
    {
        var color = new NetNode.WeaponGlow(0xffff00, null, 1150);
        var pose = new NetNode.HeroPose(99, "PrisonStart", 0, "swing", 4, 1, color.Encode());
        Assert.True(NetNode.HeroPose.TryRead(pose.Line(1), out _, out var decoded));
        Assert.Equal(pose, decoded);
        var fx = new NetNode.WeaponFx(77, pose.Level, 0, "slash", 1200, null, 0x112233, -4, 3);
        Assert.True(NetNode.WeaponFx.TryRead(fx.Line, 2, out var relayed));
        Assert.Equal(fx with { Owner = 2 }, relayed);
        Assert.False(NetNode.WeaponFx.TryRead((fx with { OffsetX = 2000 }).Line, 2, out _));
        Assert.False(NetNode.WeaponFx.TryRead((fx with { Speed = -1 }).Line, 2, out _));
    }

    [Fact]
    public void ThrownSpriteTracksAreBoundedAndRelayUsesAuthenticatedOwner()
    {
        var fx = new NetNode.WeaponFx(1, "PrisonStart", 0, "boomerang", 115, 8, -3142,
            -100, 100, NetNode.EffectKind.Projectile, 103, 277, 4, Trail: 0x785AFF);
        Assert.True(NetNode.WeaponFx.TryRead(fx.Line, 2, out var received));
        Assert.Equal(fx with { Owner = 2 }, received);
        foreach (var invalid in new[] { fx with { Speed = 116 }, fx with { Speed = 99 },
            fx with { Trail = 0x1000000 }, fx with { Curve = 7 }, fx with { Inner = -1 }, fx with { Outer = 3143 } })
            Assert.False(NetNode.WeaponFx.TryRead(invalid.Line, 1, out _));
        var fire = fx with { Kind = NetNode.EffectKind.Fire, Hit = true };
        Assert.True(NetNode.WeaponFx.TryRead(fire.Line, 1, out var flame));
        Assert.Equal(fire, flame);
    }

    [Fact]
    public void InFlightSamplesAdvanceBetweenFramesAndStopOnLostUpdates()
    {
        var first = new NetNode.WeaponFx(1, "PrisonStart", 0, "arrow", 100, 0, 0, 100, 100,
            NetNode.EffectKind.Projectile, 100, 200, 4, Trail: 0xffffff, SampleAt: 7000);
        var next = first with { X = 132, Y = 216, SampleAt = 7032 };
        Assert.True(NetNode.WeaponFx.TryRead(next.Line, 2, out var incoming));
        Assert.Equal(next with { Owner = 2 }, incoming);
        var v = ProjectileMotion.From(first, incoming);
        Assert.Equal((148d, 224d), v.Position(132, 216, 16));
        Assert.Equal((168d, 234d), v.Position(132, 216, 120));
        Assert.Equal((132d, 216d), v.Position(132, 216, -1));
        Assert.Equal(default, ProjectileMotion.From(first, first));
        Assert.Equal(default, ProjectileMotion.From(first, next with { X = 900 }));
        Assert.Equal(default, ProjectileMotion.From(first, next with { SampleAt = 8000 }));
        Assert.False(NetNode.WeaponFx.TryRead((next with { SampleAt = -1 }).Line, 2, out _));
    }

    [Fact]
    public void StuckArrowsAreIndependentOfReusedFlightSlots()
    {
        var arrow = new NetNode.WeaponFx(1, "PrisonStart", 0, "arrow", NetNode.WeaponFx.ArrowBase,
            0, 0, -100, 100, NetNode.EffectKind.Projectile, 333, 88, 4, Trail: 100);
        Assert.True(NetNode.WeaponFx.TryRead(arrow.Line, 2, out var lodged));
        Assert.True(lodged.IsArrow);
        Assert.Equal(2, lodged.Owner);
        var end = arrow with { Kind = NetNode.EffectKind.ProjectileEnd, Trail = null };
        Assert.True(NetNode.WeaponFx.TryRead(end.Line, 2, out var gone));
        Assert.True(gone.IsArrow);
        Assert.False((arrow with { Speed = 100 }).IsArrow);
        Assert.False((arrow with { Kind = NetNode.EffectKind.Swing }).IsArrow);
        foreach (var bad in new[] { arrow with { Speed = 199 }, arrow with { Speed = 248 },
            arrow with { Hit = true }, arrow with { Trail = 101 }, arrow with { SampleAt = 200 } })
            Assert.False(NetNode.WeaponFx.TryRead(bad.Line, 1, out _));
    }

    [Fact]
    public void UnassignedIdsAndRecreatedGhostRetainBothSlots()
    {
        Assert.True(NetNode.RemoteLoadout.Valid("StartSword", 0, -1));
        Assert.False(NetNode.RemoteLoadout.Valid("Bow", 2, -1));
        Assert.False(NetNode.RemoteLoadout.Valid("Bow", 1, -2));
        var state = new NetNode.RemoteLoadout();
        var output = new List<NetNode.RemoteWeaponSnapshot>();
        state.Store(new(2, "StartSword", 0, -1, null));
        state.Store(new(2, "Bow", 1, -1, 8));
        state.Store(new(2, "Bow", 1, -1, 7));
        state.Drain(output);
        Assert.Equal(2, output.Count);
        Assert.Equal("StartSword", output[0].Kind);
        Assert.Equal(7, output[1].Ammo);
        output.Clear();
        state.Drain(output);
        Assert.Empty(output);
        state.Store(new(2, "__empty__", 0, 0, null));
        state.Drain(output);
        Assert.Equal("__empty__", Assert.Single(output).Kind);
        output.Clear();
        state.Replay();
        state.Drain(output);
        Assert.Equal(2, output.Count);
        Assert.Equal("__empty__", output[0].Kind);
        Assert.Equal("Bow", output[1].Kind);
    }

    [Fact]
    public void HeadSnapshotIncludesIndependentEyeAndFlame()
    {
        var pose = new NetNode.HeadPose(2040, "PrisonStart", 1, "BobbyFlame", 48, -32,
            new("BobbyFlammeIdle", 17), new("BobbyAngryEyeIdle", 3), new("", 0));
        Assert.True(NetNode.HeadPose.TryRead(pose.Line(2), out var id, out var parsed));
        Assert.Equal(2, id);
        Assert.Equal(pose, parsed);
        Assert.False(NetNode.HeadPose.TryRead((pose with { Main = new("idle", 4096) }).Line(2), out _, out _));
        Assert.False(NetNode.HeadPose.TryRead((pose with { Skin = "a|b" }).Line(2), out _, out _));
        Assert.False(NetNode.HeadPose.TryRead((pose with { Dy = -1025 }).Line(2), out _, out _));
        Assert.True(NetNode.IsDroppableTcpRealtimeLine(pose.Line(2)));
    }

    [Fact]
    public void RenderClockHoldsFramesAndNeverRewinds()
    {
        var history = new NetNode.PoseHistory<int>();
        Assert.True(history.Add(1000, 4));
        Assert.True(history.Add(1030, 5));
        Assert.False(history.Add(1010, 2));
        Assert.Equal(0, history.Read(995));
        Assert.Equal(4, history.Read(1029));
        Assert.Equal(5, history.Read(1030));
        Assert.Equal(5, history.Read(1015));
    }
}
