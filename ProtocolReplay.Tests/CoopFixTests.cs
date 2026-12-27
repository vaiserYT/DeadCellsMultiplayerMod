using System.Text.Json;
using CoopFixes;
using DeadCellsMultiplayerMod.Interaction;
using Xunit;
using Passage = CoopFixes.CoopRules.Passage;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class CoopFixTests
{
    [Theory]
    [InlineData(9, 126.0, true)]
    [InlineData(10, 124.0, true)]
    [InlineData(11, 128.1, false)]
    [InlineData(12, 126.0, false)]
    public void RiderMatchesNativeFloorTolerance(int x, double y, bool riding) =>
        Assert.Equal(riding, CoopRules.Riding(10, 4, 126, x, y));

    [Theory]
    [InlineData("s:52:52", false, true)]
    [InlineData("s:52:15", false, true)]
    [InlineData("s:51:15", false, false)]
    [InlineData("s:52:32", false, false)]
    [InlineData("m:52:32", true, true)]
    [InlineData("m:52:53", true, false)]
    [InlineData("m:52:32", false, false)]
    [InlineData("s:52:999999999999", false, false)]
    public void LiftTripUsesExistingFixtureChannel(string action, bool multi, bool accepted)
    {
        var line = NetNode.BuildInterFixtureLine(new InterFixtureEvent(2, "coopfix_lift", 8, 15, action, "Castle#0"));
        Assert.True(NetNode.TryParseInterFixturePayload(line["INTERFIX|".Length..].TrimEnd(), 2, true, out var ev));
        Assert.Equal("coopfix_lift", ev.Kind);
        Assert.Equal("Castle#0", ev.LevelId);
        Assert.Equal(accepted, CoopRules.TryTrip(ev.Action, 52, ev.Cy, multi, out _));
    }

    [Fact]
    public void FinaleRequiresDownedActorAndSurvivorInThrone()
    {
        Assert.True(CoopRules.CanStandUp("Throne", true, true, false));
        Assert.False(CoopRules.CanStandUp("Throne", true, false, false));
        Assert.False(CoopRules.CanStandUp("Throne", true, true, true));
        Assert.False(CoopRules.CanStandUp("Throne", false, true, false));
        Assert.False(CoopRules.CanStandUp("BR_Throne", true, true, false));
    }

    [Theory]
    [InlineData(false, true, false, false, 1, 25, true)]
    [InlineData(false, false, true, true, 1, 1, false)]
    [InlineData(true, false, true, true, 12, 1, false)]
    [InlineData(true, true, true, false, 1, 5, true)]
    [InlineData(true, true, false, false, 7, 2, true)]
    [InlineData(true, true, false, false, 3, 2, false)]
    [InlineData(true, true, false, true, 2, 3, true)]
    [InlineData(true, true, false, true, 2, 6, false)]
    [InlineData(false, true, true, true, 1, 100, false)]
    public void OnlyActiveGuestCanTakeFocus(bool host, bool guest, bool hit, bool focused,
        double hostDistance, double guestDistance, bool expected) =>
        Assert.Equal(expected, CoopRules.FocusGuest(host, guest, hit, focused, hostDistance, guestDistance));

    [Theory]
    [InlineData(false, false, 5, 5, true)]
    [InlineData(true, false, 5, 5, false)]
    [InlineData(false, true, 2, 8, true)]
    [InlineData(true, true, 2, 8, true)]
    [InlineData(true, false, 2, 8, false)]
    [InlineData(true, false, 8, 2, true)]
    public void LiveHostDoesNotOwnBossAggro(bool previous, bool hit, double host, double guest, bool expected)
    {
        Assert.Equal(expected, CoopRules.FocusGuest(true, true, hit, previous, host, guest, review: true));
    }

    [Fact]
    public void ReviewCannotBringBackADownedOrInvalidTarget()
    {
        Assert.True(CoopRules.FocusGuest(false, true, false, true, 1, 25, true));
        Assert.False(CoopRules.FocusGuest(true, false, true, true, 1, 1, true));
        Assert.False(CoopRules.FocusGuest(false, false, false, false, 2, 2, true));
        Assert.False(CoopRules.FocusGuest(true, true, true, false, 2, double.NaN, true));
    }

    [Fact]
    public void AimingAtGuestPreservesNativeAcceleration()
    {
        var aim = CoopRules.AimImpulse(3, 4, -20, 0);
        Assert.Equal((-5d, 0d), aim);
        Assert.Equal((3d, 4d), CoopRules.AimImpulse(3, 4, 0, 0));
        Assert.Equal((0d, 0d), CoopRules.AimImpulse(0, 0, 4, 2));
    }

    [Fact]
    public void WaitForHostRatherThanLockingReplicaDuringPredictedDamage()
    {
        Assert.True(CoopRules.DeferPredictedFinale("Throne", 1));
        Assert.False(CoopRules.DeferPredictedFinale("Throne", 0));
        Assert.False(CoopRules.DeferPredictedFinale("BR_Throne", 1));
    }

    [Fact]
    public void NormalRestartUsesGuestSlotEvenWhenTheNativeWorldFileIsAbsent()
    {
        var skin = new CoopRules.GuestProfile(2, "SecondSkin", "SecondHead", ["BIOME_REACHED_BRIDGE"]);
        var purchases = new CoopRules.Purchases(2, ["Flask2"]);
        int selected = 2;
        Assert.True(CoopRules.RestoreAtRestart(2, selected, true, false, false, false));
        Assert.Equal("SecondSkin", CoopRules.GuestProfile.Read(JsonSerializer.SerializeToUtf8Bytes(skin), selected).Skin);
        Assert.Contains("Flask2", CoopRules.Purchases.Read(JsonSerializer.SerializeToUtf8Bytes(purchases), selected));
    }

    [Theory]
    [InlineData(-1, -1, true, false, false, false)]
    [InlineData(2, 0, true, false, false, false)]
    [InlineData(2, 2, false, false, false, false)]
    [InlineData(2, 2, true, true, false, false)]
    [InlineData(2, 2, true, false, true, false)]
    [InlineData(2, 2, true, false, false, true)]
    public void SkipNestedRestoreOutsideFreshGuestRestart(int pinned, int selected, bool sameSession,
        bool liveWorld, bool committedRestart, bool bossRush) =>
        Assert.False(CoopRules.RestoreAtRestart(pinned, selected, sameSession, liveWorld, committedRestart, bossRush));

    [Fact]
    public void GuestChangesAppearanceAndKeepsLocalAwardsAcrossSeeds()
    {
        var old = new CoopRules.GuestProfile(3, "PrisonerDefault", "BaseFlame", ["BIOME_REACHED_COURTYARD"]);
        var latest = old.Merge("SecondSkin", "SecondHead", ["BIOME_REACHED_BRIDGE", "BIOME_REACHED_COURTYARD"]);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(latest);
        var loaded = CoopRules.GuestProfile.Read(bytes, 3).Merge(null, "", []);
        Assert.Equal("SecondSkin", loaded.Skin);
        Assert.Equal("SecondHead", loaded.Head);
        Assert.Equal(["BIOME_REACHED_BRIDGE", "BIOME_REACHED_COURTYARD"], loaded.Achievements);
        Assert.Throws<InvalidDataException>(() => CoopRules.GuestProfile.Read(bytes, 2));
        Assert.Throws<JsonException>(() => CoopRules.GuestProfile.Read([0], 3));
    }

    [Fact]
    public void ReturningToDefaultIsAnExplicitChoice()
    {
        var old = new CoopRules.GuestProfile(1, "SecondSkin", "SecondHead", []);
        var updated = old.Merge("PrisonerDefault", "BaseFlame", []);
        Assert.Equal("PrisonerDefault", updated.Skin);
        Assert.Equal("BaseFlame", updated.Head);
    }

    [Fact]
    public void NoRuneForLethalPredictionOrEarlierRun()
    {
        Assert.True(CoopRules.ConfirmRune(false, 1, true, 407, "hom:407"));
        Assert.False(CoopRules.ConfirmRune(false, 1, false, 407, "hom:407"));
        Assert.False(CoopRules.ConfirmRune(true, 2, true, 407, "hom:407"));
        Assert.False(CoopRules.ConfirmRune(false, 2, true, 407, "hom:407"));
        Assert.False(CoopRules.ConfirmRune(false, 1, true, 408, "hom:407"));
    }

    [Fact]
    public void BridgeHasASecondIndependentPair()
    {
        Passage[] links =
        [
            new("west", "entry", 3, null, null),
            new("entry", "west", 3, null, null),
            new("east", "return", 4, null, null),
            new("return", "east", 4, null, null)
        ];
        Assert.True(CoopRules.Paired(links));
        Assert.False(CoopRules.Paired(links[..3]));
        links[3] = links[3] with { To = "west" };
        Assert.False(CoopRules.Paired(links));
    }

    [Fact]
    public void GuestFlaskSurvivesNewSeedOnlyInItsOwnSlot()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new CoopRules.Purchases(2, ["Flask1", "Flask2", "Flask2"]));
        var read = CoopRules.Purchases.Read(bytes, 2);
        Assert.Contains("Flask2", read);
        Assert.Equal(2, read.Count);
        Assert.Throws<InvalidDataException>(() => CoopRules.Purchases.Read(bytes, 1));
        Assert.Throws<JsonException>(() => CoopRules.Purchases.Read([0], 2));
    }
}
