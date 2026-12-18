using DeadCellsMultiplayerMod.PortableCore;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class InteractionRecoveryTests
{
    [Fact]
    public void PaymentCannotJumpToAnAdjacentDoor()
    {
        Assert.True(InteractionState.SameDoorAnchor(100, 200, 100.01, 200, 24));
        Assert.False(InteractionState.SameDoorAnchor(100, 200, 124, 200, 24));
        Assert.False(InteractionState.SameDoorAnchor(100, 200, 100, 176, 24));
        Assert.False(InteractionState.SameDoorAnchor(100, 200, double.NaN, 200, 24));
    }

    [Theory]
    [InlineData(true, false, true, -1, "state_open_locked:-1")]
    [InlineData(true, false, false, 1, "state_closed_locked")]
    [InlineData(true, true, true, 1, "state_closed_locked")]
    [InlineData(false, false, false, 1, "state_open:1")]
    [InlineData(false, true, false, -1, "state_closed")]
    public void PlateGateTracksPhysicalPositionIndependentlyOfManualLock(
        bool locked, bool closed, bool triggered, int dir, string expected)
        => Assert.Equal(expected, InteractionState.DoorState(locked, closed, triggered, dir));

    [Fact]
    public void HeartbeatsDoNotRepeatAnAlreadyLatchedNativeEffect()
    {
        var active = false;
        var activations = 0;
        for (var heartbeat = 0; heartbeat < 100; heartbeat++)
            InteractionState.ApplyLatched(() => active, () => { activations++; active = true; });
        Assert.Equal(1, activations);
    }

    [Fact]
    public void LocallyActivatedOrSaveRestoredMechanismDoesNotReplayOnFirstHeartbeat()
    {
        Assert.False(InteractionState.ApplyLatched(() => true,
            () => throw new InvalidOperationException("must not replay")));
    }

    [Fact]
    public void FailedActivationDoesNotConsumeTheNextRetry()
    {
        var active = false;
        Assert.Throws<InvalidOperationException>(() => InteractionState.ApplyLatched(
            () => active, () => throw new InvalidOperationException("temporarily unavailable")));
        Assert.True(InteractionState.ApplyLatched(() => active, () => active = true));
        Assert.True(active);
    }

    [Fact]
    public void NativeResetAllowsARealReactivation()
    {
        var active = true;
        Assert.False(InteractionState.ApplyLatched(() => active, () => active = true));
        active = false;
        Assert.True(InteractionState.ApplyLatched(() => active, () => active = true));
    }

    [Theory]
    [InlineData("PrisonStart#0", "PrisonStart#0", true)]
    [InlineData("PrisonStart#0", "PrisonStart#42", false)]
    [InlineData("PrisonStart#42", "PrisonStart#0", false)]
    [InlineData("PrisonStart#42", "PrisonStart#43", false)]
    [InlineData("PrisonStart#0", "PrisonDepths#0", false)]
    [InlineData("PrisonStart#0", "PrisonStart", false)]
    [InlineData("PrisonStart#0", "", false)]
    [InlineData("PrisonStart#0", null, false)]
    [InlineData("", "PrisonStart#0", false)]
    public void InteractionCannotTargetAnotherBranchOrAnUnknownRoom(
        string current, string? incoming, bool expected)
    {
        Assert.Equal(expected, InteractionState.MatchesContext(current, incoming));
    }

    [Fact]
    public void ContextKeyDoesNotGuessARoomWhenLevelIsUnknown()
    {
        Assert.Equal("PrisonStart#42", InteractionState.ContextKey("PrisonStart", 42));
        Assert.Equal("", InteractionState.ContextKey(null, 0));
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, true)]
    public void MalaiseHasOneProducerInSharedRoomsAndStillWorksOfflineOrApart(
        bool connected, bool host, bool absent, bool expected)
    {
        Assert.Equal(expected, MobSpawnAuthority.MaySpawnMalaiseLocally(connected, host, absent));
    }

    [Fact]
    public void InstalledProxyExposesTheRequiredMalaiseAndLatchContracts()
    {
        // Metadata inspection only: do not instantiate Haxe objects outside the game VM.
        Assert.NotNull(typeof(dc.pr.infection.MoreMobs).GetMethod("spawnMobAtPos", [typeof(dc.tool.CPoint)]));
        Assert.Equal(typeof(bool), typeof(dc.en.inter.VineLadder).GetProperty("used")!.PropertyType);
        Assert.Equal(typeof(bool), typeof(dc.en.inter.Teleport).GetProperty("opened")!.PropertyType);
        Assert.NotNull(typeof(dc.en.Mob).GetMethod("init", System.Type.EmptyTypes));
        Assert.NotNull(typeof(dc.en.Mob).GetMethod("set_level", [typeof(dc.pr.Level)]));
    }

    [Theory]
    [InlineData("BatKamikaze|BatKamikazeTemplate", "BatKamikaze")]
    [InlineData("S_Worm|S_Worm", "S_Worm")]
    [InlineData(" Bat |Bat", "Bat")]
    public void TemplateReplicaUsesTheHostKindInsteadOfNull(string signature, string expected)
    {
        Assert.Equal(expected, MobSpawnAuthority.RequireKind(signature));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bat")]
    [InlineData("|Bat")]
    [InlineData("  |Bat")]
    public void MissingTemplateKindIsRejectedBeforeEnteringNativeConstructor(string? signature)
    {
        Assert.Throws<ArgumentException>(() => MobSpawnAuthority.RequireKind(signature));
    }
}
