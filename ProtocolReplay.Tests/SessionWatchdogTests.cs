using DeadCellsMultiplayerMod.PortableCore;
using Xunit;
using static DeadCellsMultiplayerMod.PortableCore.SessionWatchdog.Action;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class SessionWatchdogTests
{
    private static readonly CoopSessionSnapshot Lobby = new(CoopSessionPhase.Lobby, 1, "open");
    private readonly SessionWatchdog _watch = new();

    [Fact]
    public void HostCanWaitAloneIndefinitely()
    {
        Assert.Equal(None, _watch.Observe(0, Lobby, true, true, false));
        Assert.Equal(None, _watch.Observe(3600000, Lobby, true, true, false));
        Assert.Equal(None, _watch.Observe(3610000, Lobby, true, true, true));
        Assert.Equal(None, _watch.Observe(3620000, Lobby, true, true, false));
    }

    [Fact]
    public void AnOpenSocketAloneDoesNotCompleteTheJoin()
    {
        Assert.Equal(None, _watch.Observe(100, Lobby, false, false, false));
        Assert.Equal(None, _watch.Observe(45099, Lobby, false, true, false));
        Assert.Equal(CancelJoin, _watch.Observe(45100, Lobby, false, true, false));
    }

    [Fact]
    public void LostHostUsesTheDisconnectPathAndCannotCancelTheNextJoin()
    {
        var playing = new CoopSessionSnapshot(CoopSessionPhase.Playing, 4, "hero_initialized");
        Assert.Equal(None, _watch.Observe(100, playing, false, true, true));
        Assert.Equal(None, _watch.Observe(500, playing, false, false, false));
        Assert.Equal(LostHost, _watch.Observe(5500, playing, false, false, false));
        _watch.Reset();
        Assert.Equal(None, _watch.Observe(90000, Lobby, false, false, false));
        Assert.Equal(None, _watch.Observe(96000, Lobby, false, false, false));
    }

    [Fact]
    public void DeadListenerRequiresContinuousFailure()
    {
        Assert.Equal(None, _watch.Observe(100, Lobby, true, false, false));
        Assert.Equal(None, _watch.Observe(5099, Lobby, true, true, false));
        Assert.Equal(None, _watch.Observe(5100, Lobby, true, false, false));
        Assert.Equal(DeadListener, _watch.Observe(10100, Lobby, true, false, false));
    }

    [Theory]
    [InlineData((int)CoopSessionPhase.LaunchCommitted)]
    [InlineData((int)CoopSessionPhase.TransitionCommitted)]
    [InlineData((int)CoopSessionPhase.LoadingLevel)]
    public void EachSlowLoadWarnsOnceWithoutStartingAnotherLoad(int phase)
    {
        var loading = new CoopSessionSnapshot((CoopSessionPhase)phase, 2, "load");
        Assert.Equal(None, _watch.Observe(0, loading, false, true, true));
        Assert.Equal(WarnStalled, _watch.Observe(45000, loading, false, true, true));
        Assert.Equal(None, _watch.Observe(90000, loading, false, true, true));
        var another = loading with { TransitionSequence = 5 };
        Assert.Equal(None, _watch.Observe(90001, another, false, true, true));
        Assert.Equal(WarnStalled, _watch.Observe(135001, another, false, true, true));
    }
}
