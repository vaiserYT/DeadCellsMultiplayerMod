using dc;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace DeadCellsMultiplayerMod.Interaction;

public partial class InteractionSync
{
    private void Hook_Door_init(Hook_Door.orig_init orig, Door self)
    {
        orig(self);
        if (self == null)
            return;

        _doorStableAnchors[self] = ComputeDoorStableAnchor(self);
        var net = LobbySession.NetRef;
        if (net != null && net.IsAlive)
        {
            _doorHadAutoClose[self] = SafeRead(() => self.autoClose, false);
            self.autoClose = false;
        }
    }

    /// <summary>Which way each door last swung open (-1 or 1), so a replayed open matches.</summary>
    private readonly Dictionary<Door, int> _doorLastOpenDir = new();

    /// <summary>Last lock state seen per door, for detecting a local unlock on a client.</summary>
    private readonly Dictionary<Door, bool> _doorLockedState = new();

    private long _lastDoorUnlockPollTickMs;

    private const int DoorUnlockPollIntervalMs = 150;

    // Door.open is (openDir, durationMs, finalRatio). The first argument was long treated as a
    // duration, so every replayed open passed 300 or 180 as the swing DIRECTION.
    private void Hook_Door_open(Hook_Door.orig_open orig, Door self, int openDir, int? durationMs, double? finalRatio)
    {
        orig(self, openDir, durationMs, finalRatio);
        try
        {
            var dir = openDir < 0 ? -1 : 1;
            _openedDoors.Add(self);
            _doorLastOpenDir[self] = dir;
            TrySendDoorEvent(self, PermanentOpening(self) ?? (dir < 0 ? "open:-1" : "open:1"));
        }
        catch (Exception ex)
        {
            DeadCellsMultiplayerMod.Tools.HookGuard.Report("Door.open", ex);
        }
    }

    private void Hook_Door_close(Hook_Door.orig_close orig, Door self, Ref<int> delayMs)
    {
        orig(self, delayMs);
        try
        {
            _openedDoors.Remove(self);
            TrySendDoorEvent(self, "close");
        }
        catch (Exception ex)
        {
            DeadCellsMultiplayerMod.Tools.HookGuard.Report("Door.close", ex);
        }
    }

    private void Hook_Door_onDamage(Hook_Door.orig_onDamage orig, Door self, AttackData a)
    {
        orig(self, a);
        try
        {
            TrySendDoorEvent(self, "damage");
        }
        catch (Exception ex)
        {
            DeadCellsMultiplayerMod.Tools.HookGuard.Report("Door.onDamage", ex);
        }
    }

    private void Hook_Door_onDie(Hook_Door.orig_onDie orig, Door self)
    {
        orig(self);
        try
        {
            _openedDoors.Remove(self);
            TrySendDoorEvent(self, "die");
        }
        catch (Exception ex)
        {
            DeadCellsMultiplayerMod.Tools.HookGuard.Report("Door.onDie", ex);
        }
    }

    /// <summary>Splits "open:-1" / "state_open:1" into the action name and its swing direction.</summary>
    // A key button kicks the door via set_closed(false), bypassing Door.open.
    // The unlock flag alone cannot reproduce that change on the other machine.
    private static string? PurchaseAction(Door door) => door switch
    {
        dc.en.inter.door.LockedDoor => "key_open",
        dc.en.inter.door.MoneyDoor => "paid_open",
        _ => null
    };

    private static DoorReceipt ReceiptFor(Door door) => new(GetFixtureLevelKey(), door._level.map.seed,
        door.cx, door.cy, door.GetType().Name,
        door is dc.en.inter.door.LockedDoor key ? key.keyKind?.ToString() ?? string.Empty : string.Empty);

    private void OnDoorPaid(Door door, Hero hero)
    {
        try
        {
            if (_applyingRemoteDoorEvents || LobbySession.NetRef is not { IsHost: false } ||
                door.destroyed || PermanentOpening(door) is not { } opened) return;
            // The native button has finished both the kick and inventory removal.
            LobbySession.RecordDoorPayment(hero, ReceiptFor(door));
            TrySendDoorEvent(door, opened);
            _lastDoorStateSentTickMs[door] = Environment.TickCount64;
        }
        catch (Exception ex) { _log.Warning(ex, "[InteractionSync] Cannot checkpoint door opening"); }
    }

    private void RestorePaidDoor(Door door)
    {
        if (door.destroyed || !door._closed || IsDoorBroken(door)) return;
        // Older saves could have the plain key door unlocked with no way to
        // activate its button again. Never infer payment from an unlocked MoneyDoor.
        bool orphan = door.GetType() == typeof(dc.en.inter.door.LockedDoor) && !door.locked;
        if (!orphan && !(LobbySession.HasDoorReceipts && LobbySession.PaidFor(ReceiptFor(door)))) return;
        SetDoorLocked(door, false);
        door.set_closed(false);
        door.openFactor = 1;
        _log.Information("[InteractionSync] Recovered paid door at {X},{Y}", door.cx, door.cy);
    }

    private string? PermanentOpening(Door door) =>
        PurchaseAction(door) is { } action && !door._closed && !IsDoorBroken(door)
            ? action + (ResolveDoorOpenDir(door, 0) < 0 ? ":-1" : ":1") : null;

    private static string SplitDoorAction(string action, out int dir)
    {
        dir = 0;
        if (string.IsNullOrEmpty(action))
            return string.Empty;

        var separator = action.IndexOf(':');
        if (separator < 0)
            return action;

        if (int.TryParse(
                action.AsSpan(separator + 1),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed))
        {
            dir = parsed < 0 ? -1 : (parsed > 0 ? 1 : 0);
        }

        return action[..separator];
    }

    private int ResolveDoorOpenDir(Door door, int requestedDir)
    {
        if (requestedDir != 0)
            return requestedDir;
        return _doorLastOpenDir.TryGetValue(door, out var known) && known != 0 ? known : 1;
    }

    private void SetDoorLocked(Door door, bool locked)
    {
        try
        {
            if (door.locked != locked)
                door.locked = locked;
        }
        catch
        {
        }

        // Remember what was just applied so the local-unlock poll does not report it back.
        _doorLockedState[door] = locked;
    }

    /// <summary>
    /// Client: notice a door this player just unlocked and tell the host.
    /// </summary>
    /// <remarks>
    /// A key belongs to one player's inventory, so only that player's game can unlock the door -
    /// and the unlock itself was never sent. The door then opened locally, the open was rejected
    /// on the other machine because the door was still locked there, and the player without the
    /// key was shut out for good. Lock state is polled rather than hooked because several
    /// unrelated vanilla paths clear it (keys, cards, scripted doors). Boss doors are excluded:
    /// their lock is the fight's seal, and the host's own fight decides when it lifts.
    /// </remarks>
    private void PollLocalDoorUnlocks(Level? level, NetNode net)
    {
        if (level == null || net.IsHost || _applyingRemoteDoorEvents)
            return;

        var now = System.Environment.TickCount64;
        if (now - _lastDoorUnlockPollTickMs < DoorUnlockPollIntervalMs)
            return;
        _lastDoorUnlockPollTickMs = now;

        var doors = GetInteractionCache(level).Doors;
        for (var i = 0; i < doors.Count; i++)
        {
            var door = doors[i];
            if (door == null)
                continue;

            if (PurchaseAction(door) != null)
            {
                RestorePaidDoor(door);
                if (PermanentOpening(door) is { } opened &&
                    (!_lastDoorStateSentTickMs.TryGetValue(door, out var sent) || now - sent >= DoorStateHeartbeatMs))
                {
                    TrySendDoorEvent(door, opened);
                    _lastDoorStateSentTickMs[door] = now;
                }
                continue;
            }

            var locked = SafeRead(() => door.locked, false);
            if (!_doorLockedState.TryGetValue(door, out var wasLocked))
            {
                _doorLockedState[door] = locked;
                continue;
            }

            _doorLockedState[door] = locked;
            if (wasLocked && !locked && door is not dc.en.inter.door.BossDoor)
                TrySendDoorEvent(door, "unlock");
        }
    }

    /// <summary>
    /// The gates of the rooms between biomes answer to one player: the Collector lets a player
    /// through who has spent their cells, the mutation keeper one who has picked a mutation. Each
    /// game already decides that for its own hero, so sharing the gate could only shut it in
    /// front of a player who had done their part.
    /// </summary>
    private static bool IsPerPlayerGate(Door door) => door is dc.en.inter.door.TriggeredDoor gate && IsTransitionRoom(gate);

    private static bool IsTransitionRoom(Entity entity) =>
        SafeRead(() => entity._level.map.id.ToString(), string.Empty).StartsWith("T_", StringComparison.Ordinal);

    private void TrySendDoorEvent(Door self, string action)
    {
        if (_applyingRemoteDoorEvents) return;
        if (IsPerPlayerGate(self))
        {
            if (ModEntry.IsLocalPlayerDowned() || self is dc.en.inter.door.BossDoor ||
                (action != "die" && !action.StartsWith("open:", StringComparison.Ordinal))) return;
            action = "passage_open";
        }
        var net = LobbySession.NetRef;
        if (!IsNetReadyForSend(net))
            return;
        try
        {
            var (x, y) = GetDoorStableAnchor(self);
            var broken = action == "die" || SafeRead(() => self.broken, false);
            net!.SendInterDoor(net.id, x, y, action, broken, GetCurrentInteractionLevelId());
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Door send failed");
        }
    }

    private (double X, double Y) GetDoorStableAnchor(Door door)
    {
        if (door == null)
            return (0, 0);

        if (_doorStableAnchors.TryGetValue(door, out var anchor))
            return anchor;

        anchor = ComputeDoorStableAnchor(door);
        _doorStableAnchors[door] = anchor;
        return anchor;
    }

    private static bool IsAnyPlayerNearby(Level level, double doorX, double doorY)
    {
        var hero = ModEntry.me;
        if (hero != null && ReferenceEquals(hero._level, level))
        {
            if (IsEntityAliveForProximity(hero))
            {
                var (hx, hy) = GetEntityPixelPos(hero);
                var dx = hx - doorX;
                var dy = hy - doorY;
                if (dx * dx + dy * dy <= DoorProximityRadiusSq)
                    return true;
            }
        }

        for (var i = 0; i < ModEntry.clients.Length; i++)
        {
            var client = ModEntry.clients[i];
            if (client == null)
                continue;
            if (!ReferenceEquals(client._level, level))
                continue;
            if (!IsEntityAliveForProximity(client))
                continue;

            var (cx, cy) = GetEntityPixelPos(client);
            var dx = cx - doorX;
            var dy = cy - doorY;
            if (dx * dx + dy * dy <= DoorProximityRadiusSq)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Inline try/catch replacement for SafeRead(lambda) pairs: this runs per door per frame and
    /// each capturing lambda allocated a closure + delegate.
    /// </summary>
    private static bool IsEntityAliveForProximity(Entity entity)
    {
        try
        {
            return !entity.destroyed && entity.life > 0;
        }
        catch
        {
            return false;
        }
    }

    private void ApplyDoorDie(Door door)
    {
        _openedDoors.Remove(door);
        if (!IsDoorBroken(door))
        {
            door.life = 0;
            door.onDie();
        }
    }

    /// <summary>Inline replacement for per-frame SafeRead(lambda) closure allocations.</summary>
    private static bool IsDoorBroken(Door door)
    {
        try
        {
            return door.broken;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDoorGone(Door door)
    {
        try
        {
            return door.destroyed || door.broken;
        }
        catch
        {
            return true;
        }
    }

    // A living partner may break the Collector gate before a downed
    // peer finishes loading. Repeat only positive passage events, from
    // either role. Never share a mutation choice or a gate closing.
    private long _nextPassageGateBroadcast;
    private void BroadcastPassageGates(NetNode net)
    {
        var now = Environment.TickCount64;
        if (now < _nextPassageGateBroadcast || ModEntry.IsLocalPlayerDowned()) return;
        _nextPassageGateBroadcast = now + DoorStateHeartbeatMs;
        if (ModEntry.me?._level is not { } level || !IsTransitionRoom(ModEntry.me)) return;
        foreach (var door in GetInteractionCache(level).Doors)
        {
            if (door is not dc.en.inter.door.TriggeredDoor || door is dc.en.inter.door.BossDoor ||
                door.destroyed || (door._closed && !IsDoorBroken(door))) continue;
            var (x, y) = GetDoorStableAnchor(door);
            net.SendInterDoor(net.id, x, y, "passage_open", false, GetCurrentInteractionLevelId());
        }
    }

    private void BroadcastAuthoritativeDoorStates(NetNode net)
    {
        var level = ModEntry.me?._level;
        if (level == null || !net.IsHost || !IsNetReadyForSend(net))
            return;

        var now = System.Environment.TickCount64;

        // Limit native door reads while keeping the periodic state heartbeat.
        if (now - _lastDoorPollTickMs < DoorStatePollIntervalMs)
            return;
        _lastDoorPollTickMs = now;

        var cache = GetInteractionCache(level);

        for (var i = 0; i < cache.Doors.Count; i++)
        {
            var door = cache.Doors[i];
            if (door == null)
                continue;

            if (IsPerPlayerGate(door))
                continue;

            if (door is dc.en.inter.door.LockedDoor) RestorePaidDoor(door);
            var state = GetAuthoritativeDoorState(door);
            var changed = !_lastAuthoritativeDoorState.TryGetValue(door, out var previous) ||
                          !string.Equals(previous, state, StringComparison.Ordinal);
            // Closed doors (locked or not) are the resting state and need no repeat; an open or
            // broken door is re-asserted so a peer that missed the change still converges.
            var activeHeartbeat = !state.StartsWith("state_closed", StringComparison.Ordinal) &&
                                  (!_lastDoorStateSentTickMs.TryGetValue(door, out var lastSent) ||
                                   now - lastSent >= DoorStateHeartbeatMs);
            if (!changed && !activeHeartbeat)
                continue;

            _lastAuthoritativeDoorState[door] = state;
            _lastDoorStateSentTickMs[door] = now;
            var (x, y) = GetDoorStableAnchor(door);
            net.SendInterDoor(net.id, x, y, state, state == "state_broken", GetCurrentInteractionLevelId());
        }
    }

    private const int DoorStatePollIntervalMs = 100;
    private long _lastDoorPollTickMs;

    /// <summary>
    /// The host's door state as the client should mirror it, including whether it is locked.
    /// </summary>
    /// <remarks>
    /// Read from the door's real members. The previous version probed for "opened"/"ratio" style
    /// names that do not exist on this game's Door, so it always fell through to the open-hook
    /// cache, and it reported a locked door simply as closed - which told the client nothing
    /// when a key door or a boss-arena seal came UNLOCKED.
    /// </remarks>
    private string GetAuthoritativeDoorState(Door door)
    {
        if (IsDoorBroken(door))
            return "state_broken";

        if (PermanentOpening(door) is { } opened) return opened;
        var triggered = door is dc.en.inter.door.TriggeredDoor && door is not dc.en.inter.door.BossDoor;
        var locked = SafeRead(() => door.locked, false);
        var closed = SafeRead(() => door._closed, true);
        return PortableCore.InteractionState.DoorState(locked, closed, triggered,
            closed || (locked && !triggered) ? 0 : ResolveDoorOpenDir(door, 0));
    }

    /// <summary>
    /// Whether a client copies the lock the host reports for this door.
    /// </summary>
    /// <remarks>
    /// Ordinary doors: always. A boss arena door is different - each game seals its own arena when
    /// its own copy of the fight starts, so the host's seal is never copied (a player still outside
    /// when the host's fight began would be shut out for good), and the local seal is never lifted
    /// while the boss is alive. Only the seal lifting after the fight is copied, so a won fight
    /// opens for everyone.
    /// </remarks>
    private static bool MayMirrorHostDoorLock(Door door, bool hostLocked)
    {
        if (door is not dc.en.inter.door.BossDoor)
            return true;

        return !hostLocked &&
               !DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.HasLivingTrackedBoss();
    }

    private bool ShouldRejectRemoteDoorOpen(Door door)
    {
        // Script-sealed doors (boss arena locks) must never be reopened by replayed remote
        // events or heartbeats; the local fight script owns them until the encounter ends.
        if (TryReadBooleanMember(door, LockedMemberNames))
            return true;

        return DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.HasLivingTrackedBoss();
    }

    // Per-frame host hot path: BroadcastAuthoritativeDoorStates re-reads every door's native
    // state (broken/locked/opened/ratio) once per frame. Raw Type.GetProperty/GetField would
    // re-run a full metadata scan per door per frame. Member names are fixed literals and the
    // resolved PropertyInfo/FieldInfo are stable for the runtime type, so cache resolution per
    // (Type, name). Not-found names are cached too so missing members are probed only once.
    // Main-thread only (IOnHeroUpdate.OnHeroUpdate).
    private readonly struct DoorMemberResolution
    {
        public readonly PropertyInfo? Property;
        public readonly FieldInfo? Field;

        public DoorMemberResolution(PropertyInfo? property, FieldInfo? field)
        {
            Property = property;
            Field = field;
        }
    }

    private static readonly Dictionary<(System.Type Type, string Name), DoorMemberResolution> s_doorMemberResolutions = new();

    // Fixed literal probe lists for GetAuthoritativeDoorState/ShouldRejectRemoteDoorOpen.
    // Passed to params helpers as pre-built arrays so the per-frame door broadcast does not
    // allocate a fresh params String[] per door per frame.
    private static readonly string[] LockedMemberNames = { "locked", "isLocked" };

    private static DoorMemberResolution ResolveDoorMember(System.Type type, string name)
    {
        var key = (type, name);
        if (s_doorMemberResolutions.TryGetValue(key, out var cached))
            return cached;

        PropertyInfo? property = null;
        FieldInfo? field = null;
        try
        {
            property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (property?.CanRead != true)
                property = null;
            field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }
        catch
        {
            // Ignore optional/generated members that cannot be resolved in this game build.
        }

        var resolution = new DoorMemberResolution(property, field);
        s_doorMemberResolutions[key] = resolution;
        return resolution;
    }

    private void ApplyRemoteDoorEvents(List<InterDoorEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        _applyingRemoteDoorEvents = true;
        try
        {
            var net = LobbySession.NetRef;
            var localId = net?.id ?? 0;
            var localIsHost = net?.IsHost == true;
            foreach (var ev in events)
            {
                if (ev.UserId == localId)
                    continue;
                if (!IsInteractionEventForCurrentLevel(ev.LevelId))
                    continue;

                var door = FindDoorByPos(level, ev.X, ev.Y);
                if (door == null) continue;
                if (IsPerPlayerGate(door))
                {
                    if (ev.Action == "passage_open" && door is not dc.en.inter.door.BossDoor &&
                        ModEntry.CanFollowThroughGate(door.cx, ev.UserId) && !IsDoorBroken(door) && door._closed)
                        door.open(1, 180, null);
                    continue;
                }

                // "state_*" is the host describing its own door. A client mirrors it outright,
                // lock included; anything else is a peer's one-off action and stays subject to the
                // local door's own rules.
                var fromHost = !localIsHost && ev.UserId == HostUserId;
                var action = SplitDoorAction(ev.Action, out var requestedDir);
                var broken = SafeRead(() => door.broken, false);

                try
                {
                    // Never replay payment, consume another key or let a stale closed
                    // snapshot seal an already paid passage. Script gates use their own rules.
                    if (PurchaseAction(door) is { } purchase && action is not ("die" or "damage" or "state_broken"))
                    {
                        if (action == purchase && !broken && door._closed)
                        {
                            // Ordinary doors tolerate nearby matches. A spent key must never
                            // open the next lock if the intended door has not spawned here.
                            var anchor = GetDoorStableAnchor(door);
                            if (!PortableCore.InteractionState.SameDoorAnchor(anchor.X, anchor.Y, ev.X, ev.Y, TileSizePx))
                                continue;
                            SetDoorLocked(door, false);
                            door.open(ResolveDoorOpenDir(door, requestedDir), 180, null);
                        }
                        continue;
                    }
                    switch (action)
                    {
                        case "open":
                            if (ShouldRejectRemoteDoorOpen(door))
                                break;
                            door.open(ResolveDoorOpenDir(door, requestedDir), 300, null);
                            break;
                        case "close":
                            if (broken)
                                break;
                            _openedDoors.Remove(door);
                            try
                            {
                                int delayMs = DoorCloseDelayMs;
                                door.close(Ref<int>.From(ref delayMs));
                            }
                            catch (Exception ex)
                            {
                                _log.Warning(ex, "[InteractionSync] close failed (door may be broken)");
                            }
                            break;
                        case "unlock":
                            // A peer used its key. The seal on a boss arena is not a key lock and
                            // is never lifted this way.
                            if (!broken && door is not dc.en.inter.door.BossDoor)
                                SetDoorLocked(door, false);
                            break;
                        case "damage":
                            if (ev.Broken)
                                ApplyDoorDie(door);
                            break;
                        case "die":
                        case "state_broken":
                            ApplyDoorDie(door);
                            break;
                        case "state_open_locked":
                            // Only the host can assert a raised plate gate. Leave
                            // its native manual lock and auto-close flags intact.
                            if (!fromHost || broken || door is not dc.en.inter.door.TriggeredDoor ||
                                door is dc.en.inter.door.BossDoor) break;
                            if (SafeRead(() => door._closed, true))
                                door.open(ResolveDoorOpenDir(door, requestedDir), 180, null);
                            break;
                        case "state_open":
                            if (broken)
                                break;
                            if (fromHost && MayMirrorHostDoorLock(door, false))
                                SetDoorLocked(door, false);
                            else if (ShouldRejectRemoteDoorOpen(door))
                                break;

                            // Only swing a door that is actually shut; re-opening an open door on
                            // every heartbeat replayed its animation and sound every two seconds.
                            if (SafeRead(() => door._closed, true))
                                door.open(ResolveDoorOpenDir(door, requestedDir), 180, null);
                            _openedDoors.Add(door);
                            break;
                        case "state_closed":
                        case "state_closed_locked":
                            if (broken)
                                break;
                            var hostLocked = action == "state_closed_locked";
                            if (fromHost && MayMirrorHostDoorLock(door, hostLocked))
                                SetDoorLocked(door, hostLocked);

                            _openedDoors.Remove(door);
                            if (!SafeRead(() => door._closed, false))
                            {
                                int stateDelayMs = 0;
                                door.close(Ref<int>.From(ref stateDelayMs));
                            }
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply door event failed x={X} y={Y} action={Action}", ev.X, ev.Y, ev.Action);
                }
            }
        }
        finally
        {
            _applyingRemoteDoorEvents = false;
        }
    }

    private Door? FindDoorByPos(Level level, double x, double y)
    {
        var byAnchor = FindDoorByStableAnchor(level, x, y);
        if (byAnchor != null)
            return byAnchor;

        // Doors can be attached or proxy-wrapped after the early level cache is created. Refresh
        // once on a miss so elevator cache changes cannot leave button doors permanently invisible
        // to the interaction synchronizer.
        RebuildInteractionCache(level);
        byAnchor = FindDoorByStableAnchor(level, x, y);
        if (byAnchor != null)
            return byAnchor;

        var byPos = FindInteractByPos<Door>(level, x, y, DoorPosTolerance);
        if (byPos != null)
            return byPos;
        return FindNearestDoor(level, x, y);
    }

    private Door? FindDoorByStableAnchor(Level level, double x, double y)
    {
        var candidates = GetInteractionCandidates<Door>(level);
        if (candidates == null || candidates.Count == 0)
            return null;

        Door? nearest = null;
        var nearestSq = DoorPosTolerance * DoorPosTolerance * 4.0;
        for (var i = 0; i < candidates.Count; i++)
        {
            var door = candidates[i];
            if (door == null)
                continue;

            try
            {
                if (!ReferenceEquals(door._level, level) || SafeRead(() => door.destroyed, true))
                    continue;
                var anchor = GetDoorStableAnchor(door);
                var dx = anchor.X - x;
                var dy = anchor.Y - y;
                var distanceSq = dx * dx + dy * dy;
                if (distanceSq < nearestSq)
                {
                    nearestSq = distanceSq;
                    nearest = door;
                }
            }
            catch
            {
                // Keep searching other doors.
            }
        }

        return nearest;
    }

    private static Door? FindNearestDoor(Level level, double x, double y) =>
        FindNearestByPos<Door>(level, x, y, DoorPosTolerance * DoorPosTolerance * 4);




    private void CheckAndCloseDoorsWhenNoOneNearby()
    {
        var level = ModEntry.me?._level;
        if (level == null)
            return;

        _scratchDoorsToRemove.Clear();
        _scratchDoorsToClose.Clear();
        foreach (var door in _openedDoors)
        {
            try
            {
                if (door == null || IsDoorGone(door))
                {
                    _scratchDoorsToRemove.Add(door!);
                    continue;
                }
                if (PurchaseAction(door) != null || !_doorHadAutoClose.TryGetValue(door, out var hadAutoClose) || !hadAutoClose)
                    continue;
                if (!ReferenceEquals(door._level, level))
                    continue;

                var (doorX, doorY) = GetDoorStableAnchor(door);
                if (IsAnyPlayerNearby(level, doorX, doorY))
                    continue;
                if (IsDoorBroken(door))
                    continue;

                _scratchDoorsToClose.Add(door);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[InteractionSync] Door auto-close check failed");
            }
        }

        if (_scratchDoorsToClose.Count > 0)
        {
            for (var i = 0; i < _scratchDoorsToClose.Count; i++)
            {
                var door = _scratchDoorsToClose[i];
                _openedDoors.Remove(door);
                try
                {
                    int delayMs = DoorCloseDelayMs;
                    door.close(Ref<int>.From(ref delayMs));
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] closeFast failed (door may be broken)");
                }
            }
        }

        if (_scratchDoorsToRemove.Count > 0)
        {
            for (var i = 0; i < _scratchDoorsToRemove.Count; i++)
                _openedDoors.Remove(_scratchDoorsToRemove[i]);
        }
    }

    private static (double X, double Y) ComputeDoorStableAnchor(Door door)
    {
        if (door == null)
            return (0, 0);

        // Door sprites can shift, tween, disappear, or be replaced during opening. The logical
        // entity coordinates remain fixed at the doorway and are therefore safe to use as the
        // cross-machine identity for button-controlled and pressure-plate doors.
        try
        {
            var x = (door.cx + door.xr) * TileSizePx;
            var y = (door.cy + door.yr) * TileSizePx;
            if (IsFinitePosition(x, y))
                return (x, y);
        }
        catch
        {
            // Fall back to the render anchor for unusual scripted door variants.
        }

        return GetEntityPixelPos(door);
    }
    private static bool TryReadBooleanMember(object instance, params string[] names)
    {
        if (instance == null)
            return false;

        var type = instance.GetType();
        foreach (var name in names)
        {
            try
            {
                var member = ResolveDoorMember(type, name);
                if (member.Property?.GetValue(instance) is bool propertyValue)
                    return propertyValue;

                if (member.Field?.GetValue(instance) is bool fieldValue)
                    return fieldValue;
            }
            catch
            {
                // Ignore optional/generated members that cannot be read in this game build.
            }
        }

        return false;
    }
}
