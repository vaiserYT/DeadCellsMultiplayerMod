using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.zdoor;
using dc.pr;

namespace DeadCellsMultiplayerMod.Interaction;

/// <summary>
/// Level fixtures whose state belongs to whichever player touched them, and was never shared.
/// </summary>
/// <remarks>
/// Sub-room doors (ZDoor and its conditional/runic variants) unlock or open on a single player's
/// action or stats, and secret walls break under a single player's weapon. Each game kept its own
/// answer, so one player could walk through a door or a hole that stayed shut for the other. Both
/// changes are one-way - a door that came unlocked stays unlocked, a broken wall stays broken -
/// so they are shared as a union: whoever achieves it first, everyone gets it.
///
/// Door locks are observed by polling rather than hooking because several unrelated vanilla paths
/// change them; walls have exactly one way to break, so that one is hooked.
/// </remarks>
public partial class InteractionSync
{
    private const string FixtureKindZDoor = "zdoor";
    private const string FixtureKindWall = "wall";
    private const int FixturePollIntervalMs = 250;

    private readonly List<ZDoor> _fixtureZDoors = new();
    private readonly List<BreakableWall> _fixtureWalls = new();
    private readonly Dictionary<ZDoor, (bool Locked, bool Open)> _zDoorObservedState = new(ReferenceEqualityComparer.Instance);
    // A secret lever disappears during the opening cinematic. Keep its grid
    // address and the actual linked portal until we leave this level.
    private readonly Dictionary<(int X, int Y), Portal> _riftEntrances = new();
    private readonly HashSet<(int X, int Y)> _openedRifts = new();
    private Level? _fixtureCacheLevel;
    private int _fixtureCacheEntityCount = -1;
    private long _lastFixturePollTickMs;
    private bool _applyingRemoteFixtureEvents;

    private void ClearFixtureStateForLevel()
    {
        _fixtureZDoors.Clear();
        _fixtureWalls.Clear();
        _zDoorObservedState.Clear();
        _riftEntrances.Clear();
        _openedRifts.Clear();
        _fixtureCacheLevel = null;
        _fixtureCacheEntityCount = -1;
        _lastFixturePollTickMs = 0;
    }

    private void EnsureFixtureCache(Level level)
    {
        var entities = level.entities;
        var count = entities?.length ?? 0;
        if (ReferenceEquals(_fixtureCacheLevel, level) && count == _fixtureCacheEntityCount)
            return;

        _fixtureCacheLevel = level;
        _fixtureCacheEntityCount = count;
        _fixtureZDoors.Clear();
        _fixtureWalls.Clear();
        if (entities == null)
            return;

        for (var i = 0; i < entities.length; i++)
        {
            switch (entities.getDyn(i))
            {
                case SecretLever lever when lever.portal is { } portal:
                    _riftEntrances[(lever.cx, lever.cy)] = portal;
                    break;
                case ZDoor zDoor:
                    _fixtureZDoors.Add(zDoor);
                    break;
                case BreakableWall wall:
                    _fixtureWalls.Add(wall);
                    break;
            }
        }
    }

    /// <summary>
    /// Fixture events are addressed by grid cell, and a sub-room reuses its parent level's id, so
    /// the level id alone would let a cell in the main level match the same cell in a sub-room.
    /// The key therefore carries the branch token that tells the two apart.
    /// </summary>
    private static string GetFixtureLevelKey()
    {
        if (ModEntry.TryGetLocalLevelContext(out var levelId, out var branchToken))
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{levelId}#{branchToken}");

        return GetCurrentInteractionLevelId();
    }

    private static (bool Locked, bool Open) ReadZDoorState(ZDoor door)
    {
        var locked = SafeRead(() => door.lockZDoor, false);
        var open = door switch
        {
            ConditionalZDoor conditional => SafeRead(() => conditional.isOpen, false),
            RunicZDoor runic => SafeRead(() => runic.isOpen, false),
            _ => false
        };
        return (locked, open);
    }

    private void PollLocalFixtures(Level? level, NetNode net)
    {
        if (level == null || _applyingRemoteFixtureEvents || !IsNetReadyForSend(net))
            return;

        var now = System.Environment.TickCount64;
        if (now - _lastFixturePollTickMs < FixturePollIntervalMs)
            return;
        _lastFixturePollTickMs = now;

        try
        {
            RequestWorldChanges(level, net);
            EnsureFixtureCache(level);
            string? levelKey = null;
            foreach (var (cell, portal) in _riftEntrances)
            {
                if (_openedRifts.Contains(cell) || portal.destroyed || !portal.lightVisible) continue;
                levelKey ??= GetFixtureLevelKey();
                if (string.IsNullOrEmpty(levelKey)) continue;
                RecordWorldChange(FixtureKindButton, cell.X, cell.Y, "secret", levelKey);
                net.SendInterFixture(FixtureKindButton, cell.X, cell.Y, "secret", levelKey);
                _openedRifts.Add(cell);
                _log.Information("[InteractionSync] Rift opened at lever {X},{Y} in {Level}", cell.X, cell.Y, levelKey);
            }
            for (var i = 0; i < _fixtureZDoors.Count; i++)
            {
                var door = _fixtureZDoors[i];
                if (door == null || SafeRead(() => door.destroyed, true))
                    continue;

                var state = ReadZDoorState(door);
                if (!_zDoorObservedState.TryGetValue(door, out var previous))
                {
                    // Baseline: whatever the level was built with is not a local action.
                    _zDoorObservedState[door] = state;
                    continue;
                }

                _zDoorObservedState[door] = state;
                var cameUnlocked = previous.Locked && !state.Locked;
                var cameOpen = !previous.Open && state.Open;
                if (!cameUnlocked && !cameOpen)
                    continue;

                levelKey ??= GetFixtureLevelKey();
                var action = cameOpen ? "open" : "unlock";
                RecordWorldChange(FixtureKindZDoor, door.cx, door.cy, action, levelKey);
                net.SendInterFixture(FixtureKindZDoor, door.cx, door.cy, action, levelKey);
            }
        }
        catch (Exception ex)
        {
            DeadCellsMultiplayerMod.Tools.HookGuard.Report("InteractionSync.PollLocalFixtures", ex);
        }
    }

    private void Hook_BreakableWall_onDie(Hook_BreakableWall.orig_onDie orig, BreakableWall self)
    {
        orig(self);

        if (_applyingRemoteFixtureEvents)
            return;

        try
        {
            var net = LobbySession.NetRef;
            if (self == null || !IsNetReadyForSend(net))
                return;

            // Only the level the local hero is in is shared; a wall falling apart elsewhere (level
            // teardown, a stale sub-room) is not a player action.
            if (!ReferenceEquals(self._level, ModEntry.me?._level))
                return;

            var levelKey = GetFixtureLevelKey();
            RecordWorldChange(FixtureKindWall, self.cx, self.cy, "break", levelKey);
            net!.SendInterFixture(FixtureKindWall, self.cx, self.cy, "break", levelKey);
        }
        catch (Exception ex)
        {
            DeadCellsMultiplayerMod.Tools.HookGuard.Report("BreakableWall.onDie", ex);
        }
    }

    private void ApplyRemoteFixtureEvents(List<InterFixtureEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        var localId = LobbySession.NetRef?.id ?? 0;
        var levelKey = GetFixtureLevelKey();
        _applyingRemoteFixtureEvents = true;
        try
        {
            EnsureFixtureCache(level);
            foreach (var ev in events)
            {
                if (ev.UserId == localId)
                    continue;
                if (ev.Kind == FixtureKindSync)
                {
                    AnswerWorldChangeRequest(ev.LevelId);
                    continue;
                }

                // Remembered whatever level it is for: this player may get there later, or may be
                // the only one left who can tell the next arrival.
                RecordWorldChange(ev.Kind, ev.Cx, ev.Cy, ev.Action, ev.LevelId);
                if (!string.Equals(ev.LevelId, levelKey, StringComparison.Ordinal))
                    continue;

                try
                {
                    switch (ev.Kind)
                    {
                        case FixtureKindZDoor:
                            ApplyRemoteZDoorEvent(ev);
                            break;
                        case FixtureKindWall:
                            ApplyRemoteWallEvent(ev);
                            break;
                        case FixtureKindTrap:
                            ApplyRemoteTrapEvent(level, ev);
                            break;
                        case FixtureKindButton:
                            ApplyRemoteButtonEvent(level, ev);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _log.Warning(
                        ex,
                        "[InteractionSync] Apply fixture event failed kind={Kind} cell={Cx}:{Cy} action={Action}",
                        ev.Kind,
                        ev.Cx,
                        ev.Cy,
                        ev.Action);
                }
            }
        }
        finally
        {
            _applyingRemoteFixtureEvents = false;
        }
    }

    private void ApplyRemoteZDoorEvent(InterFixtureEvent ev)
    {
        ZDoor? door = null;
        for (var i = 0; i < _fixtureZDoors.Count; i++)
        {
            var candidate = _fixtureZDoors[i];
            if (candidate != null &&
                !SafeRead(() => candidate.destroyed, true) &&
                candidate.cx == ev.Cx &&
                candidate.cy == ev.Cy)
            {
                door = candidate;
                break;
            }
        }

        if (door == null)
            return;

        if (SafeRead(() => door.lockZDoor, false))
            door.lockZDoor = false;

        if (ev.Action == "open")
        {
            switch (door)
            {
                case ConditionalZDoor conditional when !SafeRead(() => conditional.isOpen, true):
                    conditional.open();
                    break;
                case RunicZDoor runic when !SafeRead(() => runic.isOpen, true):
                    runic.open();
                    break;
            }
        }

        // Record the applied state so the poll does not send it straight back.
        _zDoorObservedState[door] = ReadZDoorState(door);
    }

    private void ApplyRemoteWallEvent(InterFixtureEvent ev)
    {
        if (ev.Action != "break")
            return;

        for (var i = 0; i < _fixtureWalls.Count; i++)
        {
            var wall = _fixtureWalls[i];
            if (wall == null || wall.cx != ev.Cx || wall.cy != ev.Cy)
                continue;
            if (SafeRead(() => wall.destroyed, true) || SafeRead(() => wall.broken, true))
                return;

            wall.life = 0;
            wall.onDie();
            return;
        }
    }
}
