using DeadCellsMultiplayerMod.LocalCoop;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class LocalControlsTests
{
    [Fact]
    public void MenuRequiresTwoDistinctSlotsInTheSharedStore()
    {
        for (int host = -1; host <= 10; host++)
            for (int guest = -1; guest <= 10; guest++)
                Assert.Equal(host >= 0 && host < 10 && guest >= 0 && guest < 10 && host != guest,
                    LocalControls.ValidSlots(host, guest));
    }

    [Fact]
    public void HostWaitsForGuestRendererBeforeSplitting()
    {
        using var page = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(null, 32);
        using var view = page.CreateViewAccessor();
        var frame = new SharedWindow(view);
        view.Write(4, Environment.ProcessId);
        foreach (int stage in new[] { 0, 1, 101, 102, 103 })
        {
            view.Write(SharedWindow.GuestProgress, stage);
            Assert.False(frame.TryLayout(0, 0, 1000L * (stage + 1), out _));
            Assert.Equal(0, view.ReadInt32(SharedWindow.GuestWindowReady));
            Assert.Equal(0, view.ReadInt64(16));
        }
        Assert.False(frame.TryLayout(0, 1, 200000, out _));
        Assert.Equal(1, view.ReadInt32(SharedWindow.GuestWindowReady));
    }

    [Theory]
    [InlineData(1920, 1009)]
    [InlineData(1365, 768)]
    [InlineData(2, 1)]
    public void SharedFrameDoesNotDropOrOverlapPixels(int width, int height)
    {
        var left = SharedWindow.Area(0, width, height);
        var right = SharedWindow.Area(1, width, height);
        Assert.Equal(0, left.X);
        Assert.Equal(left.W, right.X);
        Assert.Equal(width, right.X + right.W);
        Assert.Equal(height, left.H);
        Assert.Equal(height, right.H);
    }

    [Fact]
    public void EachKeyboardActionHasASeparateKeyAndRelease()
    {
        var left = LocalControls.Left.ToArray();
        var right = LocalControls.Right.ToArray();
        var output = LocalControls.Output.ToArray();
        Assert.Equal(output.Length, left.Length);
        Assert.Equal(output.Length, right.Length);
        Assert.Equal(output.Length, output.Distinct().Count());
        Assert.Empty(left.Intersect(right));
        for (int digit = 0; digit <= 9; digit++)
        {
            Assert.Equal(0u, LocalControls.Keyboard(Device.KeyboardLeft, k => k == 48 + digit));
            Assert.Equal(LocalControls.Keyboard(Device.KeyboardRight, k => k == 96 + digit),
                         LocalControls.Keyboard(Device.KeyboardRight, k => k == 48 + digit));
        }
        for (var i = 0; i < output.Length; i++)
        {
            bool Down(int k) => k == left[i] || k == right[output.Length-1-i];
            Assert.Equal(1u << i, LocalControls.Keyboard(Device.KeyboardLeft, Down));
            Assert.Equal(1u << (output.Length-1-i), LocalControls.Keyboard(Device.KeyboardRight, Down));
        }
        Assert.Equal(0u, LocalControls.Keyboard(Device.KeyboardRight, _ => false));
    }

    [Fact]
    public void ControllerSupportsChordsTriggersAndIndependentSticks()
    {
        Assert.Equal(0u, LocalControls.Pad(0, 40, 40, -10000, 10000, 0, 0));
        Assert.Equal(2u | 16u | 64u | (1u << 10) | (1u << 18),
            LocalControls.Pad(0x5000, 0, 255, 25000, 0, 0, 25000));
        Assert.Equal(1u | 8u | (1u << 11), LocalControls.Pad(6, 255, 0, 0, 0, 0, 0));
        Assert.Equal(0u, LocalControls.Pad(0, 0, 0, 0, 0, 0, 0));
    }

    [Fact]
    public void ShrineGuardianScopeSurvivesRegistryEncodingAndClassNormalization()
    {
        const string type = "@room_885140_Archer|Archer";
        var line = MobWireCodec.BuildMobRegistryLine(18, new[]
        {
            new NetNode.MobRegistryEntry(117, 18, type, 1280, 790, 1140, 1140)
        });
        Assert.True(NetNode.TryParseMobRegistryPayload(line.TrimEnd()["MOBREG|".Length..], out var entries));
        var signature = Assert.Single(entries).Type;
        Assert.True(MobSyncPrimitives.IsRoomSpawn(signature));
        Assert.True(MobSyncPrimitives.TrySplitStateTypeSignature(signature, out var id, out _));
        Assert.Equal("@room_885140_Archer", id);
        Assert.False(MobSyncPrimitives.IsRoomSpawn("Archer|Archer"));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    public void ChargeFollowsPhysicalKeyEvenWhenRepeatedDownArrivesWithRelease(int bit)
    {
        uint attack = 1u << bit;
        var tap = LocalControls.KeyboardFrame(0, attack, 0, true);
        Assert.Equal(attack, tap);
        Assert.Equal(0u, LocalControls.KeyboardFrame(0, attack, tap, true));
        Assert.Equal(0u, LocalControls.KeyboardFrame(0, attack, 0, false));
        Assert.Equal(attack, LocalControls.KeyboardFrame(attack, 0, tap, true));
        Assert.Equal(0u, LocalControls.KeyboardFrame(0, 0, attack, true));
    }
}
