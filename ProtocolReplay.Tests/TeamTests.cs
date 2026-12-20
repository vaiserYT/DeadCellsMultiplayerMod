using DeadCellsMultiplayerMod.LocalCoop;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class TeamTests
{
    private static readonly DropItemData Sword = new("StartSword", false, 3, 0, ["Bleed"], []);
    private static readonly TeamMessage Drop = new("drop", Guid.NewGuid(), 8, 0, "PrisonStart", 100, 8, 60, Sword);

    [Fact]
    public void TransportOverridesSenderAndRejectsMalformedOffers()
    {
        var received = TeamMessage.Decode(Drop.Encode(), 1)!;
        Assert.Equal(1, received.From);
        Assert.Equal(Drop.Token, received.Token);
        Assert.True(Sword.SameAs(received.Item!));
        Assert.False(Sword.SameAs(Sword with { Affixes = [] }));
        foreach (var m in new[] {
            Drop with { Token = Guid.Empty }, Drop with { To = 2 }, Drop with { Op = "deliver" },
            Drop with { X = -1 }, Drop with { Room = "" }, Drop with { Item = null },
            Drop with { Item = Sword with { Level = 100001 } },
            Drop with { Item = Sword with { Id = "../bad" } },
            Drop with { Item = Sword with { Inactive = new string[33] } } })
            Assert.Null(TeamMessage.Decode(m.Encode(), 1));
        Assert.Null(TeamMessage.Decode("TEAM|not.base64", 1));
        Assert.Null(TeamMessage.Decode("TEAM|" + new string('A', 8192), 1));
    }

    [Theory]
    [InlineData("claim", 2)]
    [InlineData("grant", 2)]
    [InlineData("taken", 2)]
    [InlineData("sync", 0)]
    [InlineData("ping", 0)]
    public void SignalsCarryNoInventory(string op, int to)
    {
        var frame = Drop with { Item = null, Op = op, To = to };
        Assert.Equal(frame, TeamMessage.Decode(frame.Encode(), null));
        Assert.Null(TeamMessage.Decode((frame with { Item = Sword }).Encode(), null));
    }

    [Theory]
    [InlineData(0x41, 22)]
    [InlineData(0x44, 23)]
    public void PadChordsDoNotAlsoMoveOrSwap(ushort input, int bit) =>
        Assert.Equal(1u << bit, LocalControls.Pad(input, 0, 0, 0, 0, 0, 0));

    [Fact]
    public void BothLocalSeatsHaveIndependentShortcuts()
    {
        foreach (var key in new[] { 116, 121 })
        {
            Assert.Equal(0u, LocalControls.Keyboard(Device.KeyboardRight, k => k == key));
            Assert.Equal(0u, LocalControls.Keyboard(Device.KeyboardLeft, k => k == key));
        }
        for (int i = 22; i <= 23; i++)
        {
            int left = LocalControls.Left[i], right = LocalControls.Right[i];
            Assert.Equal(1u << i, LocalControls.Keyboard(Device.KeyboardLeft, k => k == left));
            Assert.Equal(1u << i, LocalControls.Keyboard(Device.KeyboardRight, k => k == right));
            Assert.Equal(0u, LocalControls.Keyboard(Device.KeyboardRight, k => k == left));
            Assert.Equal(0u, LocalControls.Keyboard(Device.KeyboardLeft, k => k == right));
        }
    }

    [Fact]
    public void FreeHeadRequiresMatchingRoomAndNeverBecomesARevivePoint()
    {
        var key = new CharacterKey(Guid.NewGuid(), 2, 100);
        var head = new DeathCheckpoint(key, "StiltVillage", 42, true, 150, 200, 0);
        bool CanResume(DeathCheckpoint saved) => saved.CanResumeHead(key, "StiltVillage", 42, 0, 10, 10);
        Assert.True(CanResume(head));
        Assert.False(head.CanUseBody(key, "StiltVillage", 42, 10, 10));
        Assert.False(CanResume(head with { HeadBranch = null }));
        Assert.False(CanResume(head with { HeadBranch = 1 }));
        Assert.False(CanResume(head with { MapSeed = 43 }));
        Assert.False(CanResume(head with { X = 240 }));
        Assert.False(CanResume(head with { Y = double.NaN }));
        Assert.False(CanResume(head with { NeedsBody = false }));
    }

    [Fact]
    public void DeathSurvivesReconnectButBodyRequiresTheSameMap()
    {
        var dir = Directory.CreateTempSubdirectory("dcmm-down-");
        try
        {
            var key = new CharacterKey(Guid.NewGuid(), 2, 100);
            var state = new DeathCheckpoint(key, "Bridge", 42, false, 150, 200);
            state.Save(dir.FullName);
            var saved = DeathCheckpoint.Load(dir.FullName, key)!;
            Assert.Equal(state, saved);
            Assert.Null(DeathCheckpoint.Load(dir.FullName, key with { Slot = 3 }));
            Assert.True(saved.CanUseBody(key, "Bridge", 42, 10, 10));
            Assert.False(saved.CanUseBody(key, "Bridge", 43, 10, 10));
            Assert.False(saved.CanUseBody(key, "Bridge", 42, 5, 10));
            Assert.False((saved with { NeedsBody = true }).CanUseBody(key, "Bridge", 42, 10, 10));
        }
        finally { dir.Delete(true); }
    }
}
