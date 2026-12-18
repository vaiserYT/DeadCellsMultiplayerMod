using System.Text.Json;
using dc.en;

namespace DeadCellsMultiplayerMod;

// Local only. No entity references or native serialization. A host world can be
// resumed by several local saves, so neither seed nor peer id alone is a key.
internal sealed record DeathCheckpoint(CharacterKey Key, string Level, int MapSeed,
    bool NeedsBody, double X, double Y)
{
    internal bool CanUseBody(CharacterKey key, string level, int seed, int width, int height) =>
        Key == key && !NeedsBody && Level == level && MapSeed == seed &&
        X >= 0 && Y >= 0 && X < width * 24.0 && Y < height * 24.0;

    internal static string PathFor(string folder, CharacterKey key) =>
        Path.Combine(folder, key.FileName + ".down");

    internal static DeathCheckpoint? Load(string folder, CharacterKey key)
    {
        var path = PathFor(folder, key);
        if (!File.Exists(path)) return null;
        using var input = File.OpenRead(path);
        if (input.Length > 2048) throw new InvalidDataException("Downed checkpoint too large");
        var record = JsonSerializer.Deserialize<DeathCheckpoint>(input);
        if (record?.Key != key) throw new InvalidDataException("Wrong downed checkpoint");
        return record;
    }

    internal void Save(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = PathFor(folder, Key);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(tmp, path, true);
        }
        finally { File.Delete(tmp); }
    }
}

internal static partial class LobbySession
{
    internal static string DeathFolder => CharacterFolder;
    internal static CharacterKey? DeathKey(Hero hero)
    {
        int seed = hero._level.game.data.gameSeed;
        if (_role == NetRole.Client) return ResolveCharacterKey(seed);
        if (_role != NetRole.Host || !Guid.TryParse(MUser.GetCurrentCoopId(), out var world) ||
            world == Guid.Empty) return null;
        return new(world, ResolveSaveSlotNumber(null), seed);
    }
}

public partial class ModEntry
{
    private bool _restoreDownOnLaunch;
    private CharacterKey? _downKey;
    internal static void ArmDeathResume(bool loading)
    {
        if (Instance is not { } mod) return;
        mod._restoreDownOnLaunch = loading;
        mod._downKey = null;
    }

    private void StoreDeath(Hero hero)
    {
        try
        {
            if (LobbySession.DeathKey(hero) is not { } key) return;
            new DeathCheckpoint(key, GetCurrentLevelId(), hero._level.map.seed,
                _revival.NeedsBody, _localDownedX, _localDownedY).Save(LobbySession.DeathFolder);
            _downKey = key;
            LobbySession.SaveCharacter(hero, force: true, includeDowned: true);
        }
        catch (Exception ex) { Logger.Warning(ex, "[Revival] Could not checkpoint death"); }
    }

    private void ForgetDeath()
    {
        _restoreDownOnLaunch = false;
        if (_downKey is not { } key) return;
        try
        {
            File.Delete(DeathCheckpoint.PathFor(LobbySession.DeathFolder, key));
            _downKey = null;
        }
        catch (Exception ex) { Logger.Warning(ex, "[Revival] Could not clear death checkpoint"); }
    }

    private void ResumeDeath(Hero hero)
    {
        if (!_restoreDownOnLaunch || _localFakeDead || _net?.IsAlive != true || hero._level?.map == null) return;
        try
        {
            if (LobbySession.DeathKey(hero) is not { } key) return;
            _restoreDownOnLaunch = false;
            var saved = DeathCheckpoint.Load(LobbySession.DeathFolder, key);
            if (saved == null) return;
            _downKey = key;
            _joinSpawnArmed = false;
            var level = GetCurrentLevelId();
            var map = hero._level.map;
            var id = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!saved.CanUseBody(key, level, map.seed, map.wid, map.hei))
                AwaitReplacementBody(id, level);
            else
            {
                _revival.Down(id);
                _localFakeDeadStartedTicks = id;
                _localDownedLevelId = level;
                _localDownedX = _localHeldX = _localDownedAnchorX = saved.X;
                _localDownedY = _localHeldY = _localDownedAnchorY = saved.Y;
                _hasLocalDownedAnchor = true;
                SnapHeroToDownedPosition(hero, saved.X, saved.Y, true);
            }
            hero.life = 1;
            hero._targetable = false;
            Logger.Information("[Revival] Resumed downed player in {Level}, needsBody={NeedsBody}", level, _revival.NeedsBody);
        }
        catch (Exception ex) { Logger.Warning(ex, "[Revival] Could not read death checkpoint"); }
    }
}
