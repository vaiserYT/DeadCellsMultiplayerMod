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
