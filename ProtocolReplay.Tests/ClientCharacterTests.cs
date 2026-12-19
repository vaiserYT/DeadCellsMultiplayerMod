using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class ClientCharacterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("dcmm-character-").FullName;
    private readonly CharacterKey _key = new(Guid.NewGuid(), 1, 45678);

    private ClientCharacter Sample => new(_key, 37, 150, 1, 17, 3, 4, 2, 8, 543, 10, 2, 21, [1, 2, 3]);

    private void Save(ClientCharacter state) =>
        ClientCharacterStore.Save(_folder, state.Key, ClientCharacterStore.Encode(state));

    [Fact]
    public void LegacyResearchProvesOneRunOnlyForItsOwnSlot()
    {
        var bytes = """{"Slot":3,"Forge":[17,0,0],"Items":[{"Id":"Flask1","Cells":0,"Unlocked":true}]}"""u8.ToArray();
        var progress = Assert.IsType<LobbySession.SlotProgress>(LobbySession.SlotProgress.Read(bytes, 3));
        Assert.Equal(1, progress.StartedRuns);
        Assert.True(Assert.Single(progress.Items).Unlocked);
        Assert.Equal(17, progress.Forge[0]);
        Assert.Null(LobbySession.SlotProgress.Read(bytes, 2));
    }

    [Fact]
    public void ResearchKeepsPersonalTutorialsAndRunCountsAcrossRestarts()
    {
        var progress = new LobbySession.SlotProgress(3, [17, 0, 0], [], 12, 2, ["jump"], 1);
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(progress);
        var saved = Assert.IsType<LobbySession.SlotProgress>(LobbySession.SlotProgress.Read(bytes, 3));
        Assert.Equal(12, saved.StartedRuns);
        Assert.Equal(2, saved.Completed);
        Assert.Equal("jump", Assert.Single(saved.Tutorials!));
        Assert.Equal(1, saved.CollectorFlags);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(int.MaxValue, 0)]
    [InlineData(1, 2)]
    public void InvalidRunCountsCannotReplaceLocalProgress(int runs, int completed)
    {
        var progress = new LobbySession.SlotProgress(3, [0, 0, 0], [], runs, completed);
        Assert.Null(LobbySession.SlotProgress.Read(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(progress), 3));
    }

    [Fact]
    public void DeletingBeforeFirstClientCheckpointNeedsNoProfileDirectory()
    {
        var characters = Path.Combine(_folder, "characters");
        LobbySession.DeleteProfile(characters, 2);
        Assert.False(Directory.Exists(characters));
    }

    [Fact]
    public void DeletingSlotResearchIsIdempotentAndPreservesOtherSlots()
    {
        var target = Path.Combine(_folder, "slot-2.progress");
        var neighbor = Path.Combine(_folder, "slot-1.progress");
        File.WriteAllText(target, "old");
        File.WriteAllText(neighbor, "keep");

        LobbySession.DeleteProfile(_folder, 2);
        LobbySession.DeleteProfile(_folder, 2);

        Assert.False(File.Exists(target));
        Assert.Equal("keep", File.ReadAllText(neighbor));
    }

    [Fact]
    public void InaccessibleResearchFileDoesNotCrashSavePicker()
    {
        // A directory in place of the file causes an access error on Windows.
        var blocked = Directory.CreateDirectory(Path.Combine(_folder, "slot-2.progress"));
        LobbySession.DeleteProfile(_folder, 2);
        Assert.True(Directory.Exists(blocked.FullName));
    }

    [Fact]
    public void SpentKeysAndPurchasesRecoverWithOnlyTheirOwnInventoryAndMap()
    {
        Save(Sample);
        Assert.Null(ClientCharacterStore.Load(_folder, _key)!.OpenedDoors);
        var key = new DoorReceipt("PrisonStart#0", 120, 61, 125, "LockedDoor", "GenericKey");
        var gold = new DoorReceipt("PrisonStart#0", 120, 263, 134, "MoneyDoor", "");
        Save(Sample with { OpenedDoors = [key, gold], Money = 99, Inventory = [7] });
        File.Delete(Path.Combine(_folder, _key.FileName));
        var saved = ClientCharacterStore.Recover(_folder, _key, out var backup)!;
        Assert.True(backup);
        Assert.Equal(99, saved.Money);
        Assert.Equal(new byte[] { 7 }, saved.Inventory);
        Assert.Contains(key, saved.OpenedDoors!);
        Assert.Contains(gold, saved.OpenedDoors!);
        Assert.DoesNotContain(key with { MapSeed = 121 }, saved.OpenedDoors!);
        Assert.DoesNotContain(key with { Level = "PrisonStart#1" }, saved.OpenedDoors!);
        Assert.DoesNotContain(key with { Key = "OtherKey" }, saved.OpenedDoors!);
        Assert.DoesNotContain(key with { Kind = "BossDoor" }, saved.OpenedDoors!);
    }

    [Fact]
    public void LatestCompleteCharacterSurvivesAnInterruptedWrite()
    {
        Save(Sample);
        var updated = Sample with { Healings = 0, Life = 8, Inventory = [3, 5, 7] };
        Save(updated);
        File.WriteAllBytes(Path.Combine(_folder, _key.FileName + ".partial.tmp"), [1]);
        var loaded = ClientCharacterStore.Load(_folder, _key)!;
        Assert.Equal(updated.Inventory, loaded.Inventory);
        Assert.Equal(updated, loaded with { Inventory = updated.Inventory });
    }

    [Fact]
    public void NeverBorrowsFromOtherSlotsWorldsOrSeeds()
    {
        Save(Sample);
        foreach (var key in new[] { _key with { Slot = 2 }, _key with { World = Guid.NewGuid() }, _key with { Seed = 9 } })
        {
            Assert.Null(ClientCharacterStore.Load(_folder, key));
            File.Copy(Path.Combine(_folder, _key.FileName), Path.Combine(_folder, key.FileName));
            Assert.Throws<InvalidDataException>(() => ClientCharacterStore.Load(_folder, key));
        }
    }

    [Fact]
    public void DamagedOrTruncatedFilesCannotReachTheNativeReader()
    {
        Save(Sample);
        var path = Path.Combine(_folder, _key.FileName);
        var bytes = File.ReadAllBytes(path);
        bytes[^4] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => ClientCharacterStore.Load(_folder, _key));
        File.WriteAllBytes(path, bytes[..8]);
        Assert.Throws<InvalidDataException>(() => ClientCharacterStore.Load(_folder, _key));
    }

    [Fact]
    public void DeadOrIncompleteCharacterCannotReplaceLastValidState()
    {
        Save(Sample);
        Assert.Throws<InvalidDataException>(() => Save(Sample with { Life = 0 }));
        Assert.Throws<InvalidDataException>(() => Save(Sample with { Inventory = [] }));
        Assert.Equal(37, ClientCharacterStore.Load(_folder, _key)!.Life);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoversLatestEquipmentOnlyForThisCharacter(bool missing)
    {
        Save(Sample);
        var next = Sample with { Inventory = [7, 8], Healings = 0 };
        Save(next);
        var path = Path.Combine(_folder, _key.FileName);
        if (missing) File.Delete(path);
        else File.WriteAllBytes(path, [0]);
        var loaded = ClientCharacterStore.Recover(_folder, _key, out var backup);
        Assert.True(backup);
        Assert.Equal(next.Inventory, loaded!.Inventory);
        Assert.Equal(0, loaded.Healings);
        foreach (var other in new[] { _key with { Slot = 2 }, _key with { World = Guid.NewGuid() }, _key with { Seed = 9 } })
            Assert.Null(ClientCharacterStore.Recover(_folder, other, out _));
    }

    [Fact]
    public void CannotAdoptAnotherPlayersBackup()
    {
        Save(Sample);
        var other = _key with { Slot = 2 };
        File.Copy(Path.Combine(_folder, _key.FileName + ".bak"), Path.Combine(_folder, other.FileName + ".bak"));
        Assert.Throws<InvalidDataException>(() => ClientCharacterStore.Recover(_folder, other, out _));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
