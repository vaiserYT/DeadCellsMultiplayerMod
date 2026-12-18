using System.Security.Cryptography;
using System.Text.Json;

namespace DeadCellsMultiplayerMod;

internal readonly record struct CharacterKey(Guid World, int Slot, int Seed)
{
    internal string FileName => $"{World:N}-{Slot}-{Seed}.character";
}

// A host save can predate the packet that announces a spent key. Keep the receipt
// in the same atomic checkpoint as the inventory, scoped by CharacterKey.
internal readonly record struct DoorReceipt(string Level, int MapSeed, int X, int Y, string Kind, string Key);

internal sealed record ClientCharacter(
    CharacterKey Key, int Life, int MaxLife, int Healings, int Cells, int Brutality, int Tactics,
    int Survival, int Curses, int Money, int Debt, int PerkResets, int ItemCounter, byte[] Inventory, DoorReceipt[]? OpenedDoors = null);

// Separate from user_N.dat and the host-world scratch file. No game objects or save paths
// are accepted over the network. Reject damaged or incompatible data before invoking hxbit.
internal static class ClientCharacterStore
{
    private const int MaxSize = 1024 * 1024;
    private const int DigestSize = SHA256.HashSizeInBytes;
    private static ReadOnlySpan<byte> Header => "DCMM-character-v1\n"u8;

    internal static byte[] Encode(ClientCharacter state)
    {
        Validate(state, state.Key);
        var json = JsonSerializer.SerializeToUtf8Bytes(state);
        var bytes = new byte[Header.Length + DigestSize + json.Length];
        if (bytes.Length > MaxSize) throw new InvalidDataException("Character too large");
        Header.CopyTo(bytes);
        SHA256.HashData(json, bytes.AsSpan(Header.Length, DigestSize));
        json.CopyTo(bytes.AsSpan(Header.Length + DigestSize));
        return bytes;
    }

    internal static void Save(string folder, CharacterKey key, byte[] bytes)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, key.FileName);
        // Keep a second complete snapshot. A stale backup after trading would
        // bring back an item the sender already handed off.
        WriteAtomic(path, bytes);
        WriteAtomic(path + ".bak", bytes);
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    internal static ClientCharacter? Load(string folder, CharacterKey key)
    {
        var path = Path.Combine(folder, key.FileName);
        return Read(path, key);
    }

    internal static ClientCharacter? Recover(string folder, CharacterKey key, out bool backup)
    {
        var path = Path.Combine(folder, key.FileName);
        backup = false;
        try
        {
            if (Read(path, key) is { } primary) return primary;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException)
        {
            if (!File.Exists(path + ".bak")) throw;
        }
        var other = Read(path + ".bak", key);
        backup = other != null;
        return other;
    }

    private static ClientCharacter? Read(string path, CharacterKey key)
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        if (stream.Length <= Header.Length + DigestSize || stream.Length > MaxSize)
            throw new InvalidDataException("Invalid character file size");
        Span<byte> bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        var json = bytes[(Header.Length + DigestSize)..];
        if (!bytes.StartsWith(Header) ||
            !bytes.Slice(Header.Length, DigestSize).SequenceEqual(SHA256.HashData(json)))
            throw new InvalidDataException("Incompatible or damaged character file");

        var state = JsonSerializer.Deserialize<ClientCharacter>(json)
            ?? throw new InvalidDataException("Empty character");
        Validate(state, key);
        return state;
    }

    private static void Validate(ClientCharacter state, CharacterKey key)
    {
        if (key.World == Guid.Empty || key.Slot < 0 || state.Key != key ||
            state.Life <= 0 || state.MaxLife <= 0 || state.Healings < 0 ||
            state.OpenedDoors is { Length: > 1024 } ||
            state.Inventory is not { Length: > 0 and < MaxSize })
            throw new InvalidDataException("Invalid character or wrong slot/run");
    }
}
